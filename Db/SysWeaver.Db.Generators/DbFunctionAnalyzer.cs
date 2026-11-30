using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace SysWeaver.Db.Generators
{
    /// <summary>
    /// The [DbFunction] diagnostics (_docs/10_Functions.md):
    /// - per method: everything <see cref="DbFunctionLowering"/> finds (the same code the generator lowers with),
    /// - SWDB1008 recursion at the end of the compilation (direct or through other [DbFunction]s of the compilation),
    /// - call sites in query expressions (lambdas converted to Expression&lt;T&gt;): SWDB1012 (a nullable value to a non nullable parameter),
    ///   SWDB1013 (info: the result used in a Where / Having).
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class DbFunctionAnalyzer : DiagnosticAnalyzer
    {
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => DbDiagnostics.All;

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(Start);
        }

        static void Start(CompilationStartAnalysisContext cs)
        {
            var k = new DbKnownSymbols(cs.Compilation);
            if (k.FunctionAttribute == null)
                return;
            var graph = new ConcurrentDictionary<IMethodSymbol, List<KeyValuePair<IMethodSymbol, Location>>>(SymbolEqualityComparer.Default);
            cs.RegisterSyntaxNodeAction(c => AnalyzeMethod(c, k, graph), SyntaxKind.MethodDeclaration);
            cs.RegisterOperationAction(c => AnalyzeCall(c, k), OperationKind.Invocation);
            cs.RegisterCompilationEndAction(c => ReportRecursion(c, graph));
        }

        static void AnalyzeMethod(SyntaxNodeAnalysisContext c, DbKnownSymbols k, ConcurrentDictionary<IMethodSymbol, List<KeyValuePair<IMethodSymbol, Location>>> graph)
        {
            var syntax = (MethodDeclarationSyntax)c.Node;
            if (syntax.AttributeLists.Count == 0)
                return;
            if (!(c.SemanticModel.GetDeclaredSymbol(syntax, c.CancellationToken) is IMethodSymbol m) || k.GetFunctionAttribute(m) == null)
                return;
            var l = DbFunctionLowering.Run(m, syntax, c.SemanticModel, k, c.CancellationToken);
            foreach (var d in l.Diagnostics)
                c.ReportDiagnostic(d);
            var calls = new List<KeyValuePair<IMethodSymbol, Location>>();
            foreach (var call in l.Calls)
                foreach (var loc in call.Key.Locations)
                    if (loc.IsInSource)
                    {
                        calls.Add(new KeyValuePair<IMethodSymbol, Location>(call.Key.OriginalDefinition, call.Value));
                        break;
                    }
            graph[m.OriginalDefinition] = calls;
        }

        static void ReportRecursion(CompilationAnalysisContext c, ConcurrentDictionary<IMethodSymbol, List<KeyValuePair<IMethodSymbol, Location>>> graph)
        {
            var reported = new HashSet<Location>();
            foreach (var kv in graph)
            {
                foreach (var call in kv.Value)
                {
                    if (!Reaches(graph, call.Key, kv.Key))
                        continue;
                    if (reported.Add(call.Value))
                        c.ReportDiagnostic(Diagnostic.Create(DbDiagnostics.Recursion, call.Value, kv.Key.Name, call.Key.Name));
                }
            }
        }

        static bool Reaches(ConcurrentDictionary<IMethodSymbol, List<KeyValuePair<IMethodSymbol, Location>>> graph, IMethodSymbol from, IMethodSymbol to)
        {
            var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var stack = new Stack<IMethodSymbol>();
            stack.Push(from);
            while (stack.Count > 0)
            {
                var m = stack.Pop();
                if (SymbolEqualityComparer.Default.Equals(m, to))
                    return true;
                if (!seen.Add(m) || !graph.TryGetValue(m, out var calls))
                    continue;
                foreach (var call in calls)
                    stack.Push(call.Key);
            }
            return false;
        }

        static void AnalyzeCall(OperationAnalysisContext c, DbKnownSymbols k)
        {
            var inv = (IInvocationOperation)c.Operation;
            var target = inv.TargetMethod;
            if (k.GetFunctionAttribute(target) == null || k.Expression1 == null)
                return;
            var model = inv.SemanticModel;
            if (model == null)
                return;
            var lambda = inv.Syntax.FirstAncestorOrSelf<LambdaExpressionSyntax>();
            if (lambda == null || !DbKnownSymbols.Is(model.GetTypeInfo(lambda, c.CancellationToken).ConvertedType, k.Expression1))
                return;
            foreach (var a in inv.Arguments)
            {
                var p = a.Parameter;
                if (p == null || a.ArgumentKind != ArgumentKind.Explicit || !p.Type.IsReferenceType || p.NullableAnnotation != NullableAnnotation.NotAnnotated)
                    continue;
                var syntax = a.Syntax is ArgumentSyntax arg ? arg.Expression : a.Syntax as ExpressionSyntax;
                if (syntax == null)
                    continue;
                if (model.GetTypeInfo(syntax, c.CancellationToken).Nullability.FlowState == NullableFlowState.MaybeNull)
                    c.ReportDiagnostic(Diagnostic.Create(DbDiagnostics.NullableArgument, syntax.GetLocation(), syntax.ToString(), p.Name, target.Name));
            }
            if (lambda.Parent is ArgumentSyntax la && la.Parent?.Parent is InvocationExpressionSyntax outer
                && model.GetSymbolInfo(outer, c.CancellationToken).Symbol is IMethodSymbol om && (om.Name == "Where" || om.Name == "Having"))
                c.ReportDiagnostic(Diagnostic.Create(DbDiagnostics.ResultInWhere, inv.Syntax.GetLocation(), target.Name));
        }
    }
}
