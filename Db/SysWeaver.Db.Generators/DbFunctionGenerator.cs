using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SysWeaver.Db.Generators
{
    /// <summary>
    /// Emits the expansion of every [DbFunction] method next to it (_docs/10_Functions.md):
    /// <code>
    /// [global::SysWeaver.Db.DbExpansion(nameof(M), typeof(..), ..)]
    /// internal static global::System.Linq.Expressions.LambdaExpression __M_0() =>
    ///     (global::System.Linq.Expressions.Expression&lt;global::System.Func&lt;..&gt;&gt;)((a, b) => lowered body);
    /// </code>
    /// Extern mappings get <c>[DbExpansion(.., Deterministic = false)] internal static LambdaExpression? __M_0() => null;</c>.
    /// Methods with errors (reported by <see cref="DbFunctionAnalyzer"/>) get nothing.
    /// </summary>
    [Generator(LanguageNames.CSharp)]
    public sealed class DbFunctionGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var methods = context.SyntaxProvider.ForAttributeWithMetadataName(DbKnownSymbols.FunctionAttributeName,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, ct) => Transform(ctx, ct))
                .Where(static m => m != null);
            context.RegisterSourceOutput(methods.Collect(), static (spc, all) => Emit(spc, all));
        }

        /// <summary>
        /// The equatable model of one method (no symbols)
        /// </summary>
        sealed record FunctionModel(
            String Key,
            String FileKey,
            String Namespace,
            EquatableArray<String> ContainingTypes,
            String Name,
            int Index,
            EquatableArray<String> TypeOfs,
            String FuncType,
            String LambdaParameters,
            String Body,
            bool IsExtern,
            bool Nondeterministic,
            EquatableArray<String> Callees);

        static FunctionModel Transform(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
        {
            if (!(ctx.TargetSymbol is IMethodSymbol m) || !(ctx.TargetNode is MethodDeclarationSyntax syntax))
                return null;
            DbFunctionLowering l;
            try
            {
                l = DbFunctionLowering.Run(m, syntax, ctx.SemanticModel, new DbKnownSymbols(ctx.SemanticModel.Compilation), ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return null;
            }
            if (l.HasErrors || l.Broken)
                return null;
            var types = new List<String>();
            var t = m.ContainingType;
            for (var c = t; c != null; c = c.ContainingType)
                types.Insert(0, Declaration(c));
            var index = 0;
            foreach (var member in t.GetMembers(m.Name))
            {
                if (SymbolEqualityComparer.Default.Equals(member, m))
                    break;
                if (member is IMethodSymbol)
                    ++index;
            }
            var typeOfs = m.Parameters.Select(p => String.Concat("typeof(", p.Type.ToDisplayString(DbFunctionLowering.TypeOfFormat), ")")).ToList();
            var func = new StringBuilder("global::System.Func<");
            foreach (var p in m.Parameters)
                func.Append(p.Type.ToDisplayString(DbFunctionLowering.TypeFormat)).Append(", ");
            func.Append(m.ReturnType.ToDisplayString(DbFunctionLowering.TypeFormat)).Append('>');
            var lambdaParameters = String.Concat("(", String.Join(", ", m.Parameters.Select(p => Escape(p.Name))), ")");
            var callees = l.Calls
                .Where(x => x.Key.Locations.Any(loc => loc.IsInSource))
                .Select(x => x.Key.OriginalDefinition.GetDocumentationCommentId())
                .Where(x => x != null)
                .Distinct()
                .ToList();
            return new FunctionModel(
                m.GetDocumentationCommentId() ?? m.ToDisplayString(),
                t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted)),
                m.ContainingNamespace == null || m.ContainingNamespace.IsGlobalNamespace ? null : m.ContainingNamespace.ToDisplayString(),
                new EquatableArray<String>(types),
                Escape(m.Name),
                index,
                new EquatableArray<String>(typeOfs),
                func.ToString(),
                lambdaParameters,
                l.Body,
                l.IsExtern,
                l.Nondeterministic,
                new EquatableArray<String>(callees));
        }

        static String Escape(String n)
        {
            var k = SyntaxFacts.GetKeywordKind(n);
            return k != SyntaxKind.None && SyntaxFacts.IsReservedKeyword(k) ? "@" + n : n;
        }

        static String Declaration(INamedTypeSymbol t)
        {
            String kind;
            if (t.IsRecord)
                kind = t.TypeKind == TypeKind.Struct ? "record struct" : "record";
            else
            {
                switch (t.TypeKind)
                {
                    case TypeKind.Struct: kind = "struct"; break;
                    case TypeKind.Interface: kind = "interface"; break;
                    default: kind = "class"; break;
                }
            }
            return String.Concat("partial ", kind, " ", Escape(t.Name));
        }

        static void Emit(SourceProductionContext spc, ImmutableArray<FunctionModel> all)
        {
            if (all.IsDefaultOrEmpty)
                return;
            // Nondeterminism is transitive over the [DbFunction]s of this compilation
            var byKey = new Dictionary<String, FunctionModel>(StringComparer.Ordinal);
            foreach (var m in all)
                byKey[m.Key] = m;
            var nondet = new HashSet<String>(all.Where(m => m.Nondeterministic).Select(m => m.Key), StringComparer.Ordinal);
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var m in all)
                    if (!nondet.Contains(m.Key) && m.Callees.Any(c => nondet.Contains(c)) && nondet.Add(m.Key))
                        changed = true;
            }
            foreach (var group in all.GroupBy(m => m.FileKey).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                spc.CancellationToken.ThrowIfCancellationRequested();
                var first = group.First();
                var sb = new StringBuilder();
                sb.Append("// <auto-generated/>\n");
                sb.Append("// SysWeaver.Db [DbFunction] expansions, see _docs/10_Functions.md\n");
                sb.Append("#nullable enable annotations\n\n");
                var indent = "";
                if (first.Namespace != null)
                {
                    sb.Append("namespace ").Append(first.Namespace).Append('\n').Append("{\n");
                    indent = "    ";
                }
                foreach (var t in first.ContainingTypes)
                {
                    sb.Append(indent).Append(t).Append('\n').Append(indent).Append("{\n");
                    indent += "    ";
                }
                var firstMember = true;
                foreach (var m in group.OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Index))
                {
                    if (!firstMember)
                        sb.Append('\n');
                    firstMember = false;
                    EmitMember(sb, indent, m, !nondet.Contains(m.Key));
                }
                for (int i = first.ContainingTypes.Count - 1; i >= 0; --i)
                {
                    indent = indent.Substring(4);
                    sb.Append(indent).Append("}\n");
                }
                if (first.Namespace != null)
                    sb.Append("}\n");
                spc.AddSource(String.Concat(HintName(group.Key), ".DbFunctions.g.cs"), sb.ToString());
            }
        }

        static String HintName(String key)
        {
            var sb = new StringBuilder(key.Length);
            foreach (var c in key)
                sb.Append(Char.IsLetterOrDigit(c) || c == '.' || c == '_' ? c : '_');
            return sb.ToString();
        }

        static void EmitMember(StringBuilder sb, String indent, FunctionModel m, bool deterministic)
        {
            sb.Append(indent).Append("[global::SysWeaver.Db.DbExpansion(nameof(").Append(m.Name).Append(')');
            foreach (var t in m.TypeOfs)
                sb.Append(", ").Append(t);
            if (!deterministic)
                sb.Append(", Deterministic = false");
            sb.Append(")]\n");
            var member = String.Concat("__", m.Name.TrimStart('@'), "_", m.Index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (m.IsExtern)
            {
                // Extern mapping: no lambda, the translator renders the server function (the marker member carries the flag)
                sb.Append(indent).Append("internal static global::System.Linq.Expressions.LambdaExpression? ").Append(member).Append("() => null;\n");
                return;
            }
            var i1 = indent + "    ";
            var i2 = i1 + "    ";
            sb.Append(indent).Append("internal static global::System.Linq.Expressions.LambdaExpression ").Append(member).Append("() =>\n");
            sb.Append(i1).Append("(global::System.Linq.Expressions.Expression<").Append(m.FuncType).Append(">)(").Append(m.LambdaParameters).Append(" =>\n");
            sb.Append(i2).Append(m.Body.Replace("\n", "\n" + i2)).Append(");\n");
        }
    }
}
