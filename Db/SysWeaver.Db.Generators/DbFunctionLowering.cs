using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SysWeaver.Db.Generators
{
    /// <summary>
    /// Validates a [DbFunction] method and lowers its body into ONE C# expression (the body of the emitted lambda), fully qualified.
    /// Shared by the generator (uses Body) and the analyzer (reports Diagnostics), so both always agree on what is allowed.
    /// Lowering (see _docs/10_Functions.md):
    /// - locals (assigned once) become global::SysWeaver.Db.Sql.Let(value, (T name) => rest),
    /// - if / else / early return and switch statements become nested ?: (the statements after an if that falls through are written into
    ///   both branches),
    /// - switch expressions and is patterns (constant, relational, not / and / or, null) become ?: / comparisons,
    /// - a?.M() becomes (a == null ? (T)null : (T)M(a)),
    /// - interpolated strings with String holes become global::System.String.Concat(..),
    /// - calls become positional with the default values filled in, generic methods get explicit type arguments,
    /// - every return value is converted to the declared return type explicitly (so ?: arms always have that type).
    /// </summary>
    sealed class DbFunctionLowering
    {
        /// <summary>
        /// Fully qualified, with nullable reference annotations (lambda parameters, Func type arguments, casts)
        /// </summary>
        public static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
            .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        /// <summary>
        /// Fully qualified, without nullable reference annotations (typeof)
        /// </summary>
        public static readonly SymbolDisplayFormat TypeOfFormat = SymbolDisplayFormat.FullyQualifiedFormat;

        const String SqlType = "global::SysWeaver.Db.Sql";
        const int MaxBodyLength = 200000;

        #region Results

        /// <summary>
        /// The diagnostics (deduplicated; recursion SWDB1008 is reported by the analyzer from Calls)
        /// </summary>
        public readonly List<Diagnostic> Diagnostics = new List<Diagnostic>();

        /// <summary>
        /// At least one error diagnostic
        /// </summary>
        public bool HasErrors;

        /// <summary>
        /// The body has compiler errors (unresolved symbols): the compiler reports them, nothing is emitted
        /// </summary>
        public bool Broken;

        /// <summary>
        /// [DbFunction("name")]
        /// </summary>
        public bool IsExtern;

        /// <summary>
        /// The body calls a nondeterministic function directly (Sql.UtcNow / Sql.Now, an extern mapping, a nondeterministic [DbFunction] of
        /// another assembly). Calls to [DbFunction]s of the same compilation are in Calls (the generator computes the closure).
        /// </summary>
        public bool Nondeterministic;

        /// <summary>
        /// The [DbFunction]s called by the body, with the call location
        /// </summary>
        public readonly List<KeyValuePair<IMethodSymbol, Location>> Calls = new List<KeyValuePair<IMethodSymbol, Location>>();

        /// <summary>
        /// The lowered body (the lambda body), lines separated by \n, null for extern mappings
        /// </summary>
        public String Body;

        /// <summary>
        /// Approximate node count of the fully substituted expansion
        /// </summary>
        public int ExpandedSize;

        /// <summary>
        /// Node count of the written body
        /// </summary>
        public int BodySize;

        #endregion//Results

        readonly SemanticModel Model;
        readonly DbKnownSymbols K;
        readonly IMethodSymbol Method;
        readonly MethodDeclarationSyntax Syntax;
        readonly CancellationToken Ct;
        readonly HashSet<String> Reported = new HashSet<String>();
        readonly Dictionary<ILocalSymbol, int> LetSizes = new Dictionary<ILocalSymbol, int>(SymbolEqualityComparer.Default);
        int Size;
        String Receiver;

        DbFunctionLowering(IMethodSymbol method, MethodDeclarationSyntax syntax, SemanticModel model, DbKnownSymbols k, CancellationToken ct)
        {
            Method = method;
            Syntax = syntax;
            Model = model;
            K = k;
            Ct = ct;
        }

        /// <summary>
        /// Validate and lower a [DbFunction] method
        /// </summary>
        public static DbFunctionLowering Run(IMethodSymbol method, MethodDeclarationSyntax syntax, SemanticModel model, DbKnownSymbols k, CancellationToken ct)
        {
            var l = new DbFunctionLowering(method, syntax, model, k, ct);
            l.Execute();
            return l;
        }

        void Execute()
        {
            CheckDeclaration();
            IsExtern = DbKnownSymbols.IsExtern(K.GetFunctionAttribute(Method));
            if (IsExtern)
            {
                Nondeterministic = true;
                CheckExternBody();
                return;
            }
            if (Method.ReturnsVoid)
            {
                Report(DbDiagnostics.ControlFlow, Syntax.Identifier.GetLocation(), String.Concat("[DbFunction] '", Method.Name, "' must return a value"));
                return;
            }
            SyntaxNode bodyNode = (SyntaxNode)Syntax.ExpressionBody ?? Syntax.Body;
            if (bodyNode == null)
            {
                Report(DbDiagnostics.Statement, Syntax.Identifier.GetLocation(), "A method without a body", "");
                return;
            }
            BodySize = Math.Max(1, bodyNode.DescendantNodes().OfType<ExpressionSyntax>().Count());
            if (Syntax.ExpressionBody != null)
                Body = ReturnValue(Syntax.ExpressionBody.Expression);
            else
                Body = Lower(new Cont(Syntax.Body.Statements, 0, null, null), 0);
            ExpandedSize = Size;
            if (Body != null && Body.Length > MaxBodyLength)
            {
                Report(DbDiagnostics.ControlFlow, Syntax.Identifier.GetLocation(), String.Concat("The control flow of '", Method.Name, "' is too complex to become ?: (too many paths): simplify it"));
                Body = null;
            }
            if (ExpandedSize > 200 && ExpandedSize > 4 * BodySize)
                Report(DbDiagnostics.Growth, Syntax.Identifier.GetLocation(), Method.Name, ExpandedSize.ToString(CultureInfo.InvariantCulture), BodySize.ToString(CultureInfo.InvariantCulture));
            if (HasErrors || Broken)
                Body = null;
        }

        #region Diagnostics

        void Report(DiagnosticDescriptor d, Location loc, params Object[] args)
        {
            if (d.DefaultSeverity == DiagnosticSeverity.Error)
                HasErrors = true;
            var key = String.Concat(d.Id, "|", loc?.SourceSpan.Start.ToString(CultureInfo.InvariantCulture), "|", loc?.SourceSpan.Length.ToString(CultureInfo.InvariantCulture));
            if (!Reported.Add(key))
                return;
            Diagnostics.Add(Diagnostic.Create(d, loc, args));
        }

        void Fail(SyntaxNode node, DiagnosticDescriptor d, params Object[] args) => Report(d, node.GetLocation(), args);

        static String Describe(SyntaxNode node)
        {
            var kind = node.Kind().ToString();
            if (kind.EndsWith("Statement", StringComparison.Ordinal))
                return String.Concat("A '", node.GetFirstToken().Text, "' statement");
            if (kind.EndsWith("Expression", StringComparison.Ordinal))
                kind = kind.Substring(0, kind.Length - 10);
            var sb = new StringBuilder("A");
            if (kind.Length > 0 && "AEIOU".IndexOf(kind[0]) >= 0)
                sb.Append('n');
            sb.Append(' ');
            for (int i = 0; i < kind.Length; ++i)
            {
                var c = kind[i];
                if (i > 0 && Char.IsUpper(c))
                    sb.Append(' ');
                sb.Append(Char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        #endregion//Diagnostics

        #region Declaration

        void CheckDeclaration()
        {
            var loc = Syntax.Identifier.GetLocation();
            if (!Method.IsStatic || Method.MethodKind != MethodKind.Ordinary)
                Report(DbDiagnostics.NotStaticPartial, loc, Method.Name, "the method isn't static");
            else if (Method.DeclaredAccessibility != Accessibility.Public && Method.DeclaredAccessibility != Accessibility.Internal)
                Report(DbDiagnostics.NotStaticPartial, loc, Method.Name, "the method isn't public or internal");
            var t = Method.ContainingType;
            if (t == null || t.TypeKind != TypeKind.Class || !t.IsStatic)
                Report(DbDiagnostics.NotStaticPartial, loc, Method.Name, String.Concat("'", t?.Name, "' isn't a static class"));
            var generic = Method.IsGenericMethod;
            for (var c = t; c != null; c = c.ContainingType)
            {
                if (c.IsGenericType)
                    generic = true;
                if (!IsPartial(c))
                    Report(DbDiagnostics.NotStaticPartial, loc, Method.Name, String.Concat("'", c.Name, "' isn't partial"));
            }
            if (generic)
                Report(DbDiagnostics.Generic, loc, Method.Name);
            if (Method.Parameters.Length > 16)
                Report(DbDiagnostics.TooManyParameters, loc, Method.Name, Method.Parameters.Length.ToString(CultureInfo.InvariantCulture));
            foreach (var p in Method.Parameters)
                if (p.RefKind != RefKind.None || p.IsParams)
                    Report(DbDiagnostics.Parameter, p.Locations.FirstOrDefault() ?? loc, p.Name);
        }

        static bool IsPartial(INamedTypeSymbol t)
        {
            foreach (var r in t.DeclaringSyntaxReferences)
                if (r.GetSyntax() is TypeDeclarationSyntax d)
                    foreach (var m in d.Modifiers)
                        if (m.IsKind(SyntaxKind.PartialKeyword))
                            return true;
            return false;
        }

        void CheckExternBody()
        {
            ExpressionSyntax thrown = null;
            if (Syntax.ExpressionBody?.Expression is ThrowExpressionSyntax te)
                thrown = te.Expression;
            else if (Syntax.Body != null && Syntax.Body.Statements.Count == 1 && Syntax.Body.Statements[0] is ThrowStatementSyntax ts)
                thrown = ts.Expression;
            var ok = false;
            if (thrown is InvocationExpressionSyntax inv && inv.ArgumentList.Arguments.Count == 0)
            {
                if (Model.GetSymbolInfo(inv, Ct).Symbol is IMethodSymbol m)
                    ok = m.Name == "ServerOnly" && (K.FunctionException != null ? DbKnownSymbols.Is(m.ContainingType, K.FunctionException) : m.ContainingType?.Name == "DbFunctionException");
                else
                    ok = inv.Expression is MemberAccessExpressionSyntax ma && ma.Name.Identifier.ValueText == "ServerOnly";
            }
            if (!ok)
                Report(DbDiagnostics.ExternBody, Syntax.Identifier.GetLocation(), Method.Name);
        }

        #endregion//Declaration

        #region Statements

        /// <summary>
        /// A continuation: the statements left in a list, then Next; Break is where a break statement continues (after a switch)
        /// </summary>
        sealed class Cont
        {
            public Cont(IReadOnlyList<StatementSyntax> statements, int index, Cont next, Cont brk)
            {
                Statements = statements;
                Index = index;
                Next = next;
                Break = brk;
            }
            public readonly IReadOnlyList<StatementSyntax> Statements;
            public readonly int Index;
            public readonly Cont Next;
            public readonly Cont Break;
        }

        static String Indent(int indent) => new String(' ', indent);

        String Lower(Cont c, int indent)
        {
            Ct.ThrowIfCancellationRequested();
            while (c != null)
            {
                if (c.Index >= c.Statements.Count)
                {
                    c = c.Next;
                    continue;
                }
                var s = c.Statements[c.Index];
                var rest = new Cont(c.Statements, c.Index + 1, c.Next, c.Break);
                switch (s)
                {
                    case BlockSyntax b:
                        c = new Cont(b.Statements, 0, rest, c.Break);
                        continue;
                    case EmptyStatementSyntax _:
                        c = rest;
                        continue;
                    case LocalDeclarationStatementSyntax ld:
                        return LowerLocals(ld, rest, indent);
                    case ReturnStatementSyntax r:
                        if (r.Expression == null)
                        {
                            Fail(r, DbDiagnostics.ControlFlow, "A return without a value");
                            return "default";
                        }
                        return ReturnValue(r.Expression);
                    case IfStatementSyntax ifs:
                        {
                            var cond = E(ifs.Condition);
                            var then = Lower(new Cont(new[] { ifs.Statement }, 0, rest, c.Break), indent + 4);
                            var other = ifs.Else != null
                                ? Lower(new Cont(new[] { ifs.Else.Statement }, 0, rest, c.Break), indent + 4)
                                : Lower(rest, indent + 4);
                            return Conditional(cond, then, other, indent);
                        }
                    case SwitchStatementSyntax sw:
                        return LowerSwitch(sw, rest, indent);
                    case BreakStatementSyntax br:
                        if (c.Break == null)
                        {
                            Fail(br, DbDiagnostics.Statement, "A 'break' statement", ": only a break that ends a switch section can be translated");
                            return "default";
                        }
                        c = c.Break;
                        continue;
                    case ExpressionStatementSyntax es:
                        if (IsAssignment(es.Expression))
                            Fail(es, DbDiagnostics.Assignment, Describe(es.Expression));
                        else
                            Fail(es, DbDiagnostics.Statement, "An expression statement", ": a function body only declares locals and returns a value");
                        c = rest;
                        continue;
                    case ForStatementSyntax _:
                    case ForEachStatementSyntax _:
                    case ForEachVariableStatementSyntax _:
                    case WhileStatementSyntax _:
                    case DoStatementSyntax _:
                        Fail(s, DbDiagnostics.Statement, Describe(s), ": loops can't become an expression (use Sql.* functions or several [DbFunction]s)");
                        return "default";
                    case LocalFunctionStatementSyntax lf:
                        Fail(lf, DbDiagnostics.Statement, "A local function", ": write another [DbFunction] instead");
                        c = rest;
                        continue;
                    default:
                        Fail(s, DbDiagnostics.Statement, Describe(s), "");
                        return "default";
                }
            }
            Report(DbDiagnostics.ControlFlow, Syntax.Identifier.GetLocation(), String.Concat("A code path of '", Method.Name, "' doesn't return a value"));
            return "default";
        }

        static bool IsAssignment(ExpressionSyntax e)
            => e is AssignmentExpressionSyntax
            || e.IsKind(SyntaxKind.PreIncrementExpression) || e.IsKind(SyntaxKind.PreDecrementExpression)
            || e.IsKind(SyntaxKind.PostIncrementExpression) || e.IsKind(SyntaxKind.PostDecrementExpression);

        static String Conditional(String cond, String then, String other, int indent)
        {
            var i = Indent(indent + 4);
            return String.Concat(cond, "\n", i, "? ", then, "\n", i, ": ", other);
        }

        String LowerLocals(LocalDeclarationStatementSyntax ld, Cont rest, int indent)
        {
            if (ld.IsConst)
                return Lower(rest, indent);
            if (ld.UsingKeyword.IsKind(SyntaxKind.UsingKeyword) || ld.Declaration.Type is RefTypeSyntax)
            {
                Fail(ld, DbDiagnostics.Statement, ld.UsingKeyword.IsKind(SyntaxKind.UsingKeyword) ? "A 'using' declaration" : "A ref local", "");
                return "default";
            }
            var vars = ld.Declaration.Variables;
            var heads = new List<String>(vars.Count);
            foreach (var v in vars)
            {
                var local = Model.GetDeclaredSymbol(v, Ct) as ILocalSymbol;
                if (local == null || local.Type == null || local.Type.TypeKind == TypeKind.Error)
                {
                    Broken = true;
                    continue;
                }
                if (v.Initializer == null)
                {
                    Fail(v, DbDiagnostics.Assignment, String.Concat("Local '", v.Identifier.ValueText, "' has no value"));
                    continue;
                }
                if (local.Type.IsAnonymousType || local.Type.IsTupleType)
                {
                    Fail(v, DbDiagnostics.Statement, "An anonymous or tuple local", "");
                    continue;
                }
                var s0 = Size;
                var value = E(v.Initializer.Value);
                LetSizes[local] = Math.Max(1, Size - s0);
                Size = s0;
                // var is always annotated for reference types: use the flow state of the value (String, not String?, for Sql.Lower(x))
                var lt = local.Type;
                if (lt.IsReferenceType && lt.NullableAnnotation == NullableAnnotation.Annotated && Model.GetTypeInfo(v.Initializer.Value, Ct).Nullability.FlowState == NullableFlowState.NotNull)
                    lt = lt.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
                heads.Add(String.Concat(SqlType, ".Let(", value, ", (", Ty(lt), " ", Name(local.Name), ") =>"));
            }
            var body = Lower(rest, indent);
            if (heads.Count == 0)
                return body;
            var sb = new StringBuilder();
            var i = Indent(indent);
            foreach (var h in heads)
                sb.Append(h).Append('\n').Append(i);
            sb.Append(body);
            sb.Append(')', heads.Count);
            return sb.ToString();
        }

        String LowerSwitch(SwitchStatementSyntax sw, Cont rest, int indent)
        {
            var subject = E(sw.Expression);
            var conds = new List<String>();
            var bodies = new List<String>();
            String deflt = null;
            foreach (var section in sw.Sections)
            {
                var parts = new List<String>();
                var isDefault = false;
                foreach (var label in section.Labels)
                {
                    switch (label)
                    {
                        case DefaultSwitchLabelSyntax _:
                            isDefault = true;
                            break;
                        case CaseSwitchLabelSyntax cl:
                            parts.Add(Pattern(subject, cl.Value, null));
                            break;
                        case CasePatternSwitchLabelSyntax pl:
                            {
                                var p = Pattern(subject, null, pl.Pattern);
                                if (pl.WhenClause != null)
                                    p = String.Concat("(", p, " && ", E(pl.WhenClause.Condition), ")");
                                parts.Add(p);
                                break;
                            }
                    }
                }
                var body = Lower(new Cont(section.Statements, 0, null, rest), indent + 4);
                if (isDefault)
                    deflt = body;
                else
                {
                    conds.Add(parts.Count == 1 ? parts[0] : String.Concat("(", String.Join(" || ", parts), ")"));
                    bodies.Add(body);
                }
            }
            var result = deflt ?? Lower(rest, indent + 4);
            for (int i = conds.Count - 1; i >= 0; --i)
                result = Conditional(conds[i], bodies[i], result, indent);
            return result;
        }

        /// <summary>
        /// A returned value, converted to the declared return type explicitly when its own type differs
        /// </summary>
        String ReturnValue(ExpressionSyntax e)
        {
            var text = E(e);
            var rt = Method.ReturnType;
            var info = Model.GetTypeInfo(e, Ct);
            if (info.Type != null && SymbolEqualityComparer.Default.Equals(info.Type, rt))
                return text;
            var cv = Model.GetConstantValue(e, Ct);
            if (cv.HasValue && info.Type != null && rt.SpecialType != SpecialType.None && rt.TypeKind != TypeKind.Enum)
            {
                var converted = ConvertConstant(cv.Value, rt);
                if (converted.Item1)
                    return ConstLiteral(converted.Item2, rt);
            }
            if (e is LiteralExpressionSyntax lit && (lit.IsKind(SyntaxKind.NullLiteralExpression) || lit.IsKind(SyntaxKind.DefaultLiteralExpression)))
                return String.Concat("default(", Ty(rt), ")");
            return String.Concat("(", Ty(rt), ")(", text, ")");
        }

        static Tuple<bool, Object> ConvertConstant(Object v, ITypeSymbol t)
        {
            if (v == null || !(v is IConvertible) || v is String || v is bool)
                return Tuple.Create(false, (Object)null);
            try
            {
                var inv = CultureInfo.InvariantCulture;
                switch (t.SpecialType)
                {
                    case SpecialType.System_Double: return Tuple.Create(true, (Object)System.Convert.ToDouble(v, inv));
                    case SpecialType.System_Single: return Tuple.Create(true, (Object)System.Convert.ToSingle(v, inv));
                    case SpecialType.System_Decimal: return Tuple.Create(true, (Object)System.Convert.ToDecimal(v, inv));
                    case SpecialType.System_Int64: return Tuple.Create(true, (Object)System.Convert.ToInt64(v, inv));
                    case SpecialType.System_Int32: return Tuple.Create(true, (Object)System.Convert.ToInt32(v, inv));
                }
            }
            catch (Exception)
            {
            }
            return Tuple.Create(false, (Object)null);
        }

        #endregion//Statements

        #region Expressions

        String Ty(ITypeSymbol t) => t.ToDisplayString(TypeFormat);

        static String Name(String n)
        {
            var k = SyntaxFacts.GetKeywordKind(n);
            return k != SyntaxKind.None && SyntaxFacts.IsReservedKeyword(k) ? "@" + n : n;
        }

        /// <summary>
        /// A C# literal of a constant value of type t
        /// </summary>
        public static String ConstLiteral(Object v, ITypeSymbol t)
        {
            if (t != null && t.TypeKind == TypeKind.Enum && t is INamedTypeSymbol en && en.EnumUnderlyingType != null)
                return String.Concat("((", t.ToDisplayString(TypeFormat), ")", ConstLiteral(v, en.EnumUnderlyingType), ")");
            if (v == null)
                return t == null ? "null" : String.Concat("default(", t.ToDisplayString(TypeFormat), ")");
            var inv = CultureInfo.InvariantCulture;
            switch (v)
            {
                case bool b: return b ? "true" : "false";
                case String s: return SymbolDisplay.FormatLiteral(s, true);
                case char ch: return SymbolDisplay.FormatLiteral(ch, true);
                case int i: return Neg(i.ToString(inv));
                case long l: return Neg(l.ToString(inv) + "L");
                case uint u: return u.ToString(inv) + "U";
                case ulong ul: return ul.ToString(inv) + "UL";
                case short sh: return String.Concat("((short)", Neg(sh.ToString(inv)), ")");
                case ushort us: return String.Concat("((ushort)", us.ToString(inv), ")");
                case byte by: return String.Concat("((byte)", by.ToString(inv), ")");
                case sbyte sb: return String.Concat("((sbyte)", Neg(sb.ToString(inv)), ")");
                case decimal m: return Neg(m.ToString(inv) + "M");
                case float f:
                    if (Single.IsNaN(f))
                        return "float.NaN";
                    if (Single.IsPositiveInfinity(f))
                        return "float.PositiveInfinity";
                    if (Single.IsNegativeInfinity(f))
                        return "float.NegativeInfinity";
                    return Neg(f.ToString("R", inv) + "F");
                case double d:
                    if (Double.IsNaN(d))
                        return "double.NaN";
                    if (Double.IsPositiveInfinity(d))
                        return "double.PositiveInfinity";
                    if (Double.IsNegativeInfinity(d))
                        return "double.NegativeInfinity";
                    return Neg(d.ToString("R", inv) + "D");
            }
            return v.ToString();
        }

        static String Neg(String s) => s.StartsWith("-", StringComparison.Ordinal) ? String.Concat("(", s, ")") : s;

        /// <summary>
        /// Print an expression, fully qualified, checking that it can be translated
        /// </summary>
        String E(ExpressionSyntax e)
        {
            Ct.ThrowIfCancellationRequested();
            ++Size;
            switch (e)
            {
                case ParenthesizedExpressionSyntax p:
                    return String.Concat("(", E(p.Expression), ")");
                case LiteralExpressionSyntax l:
                    return Literal(l);
                case InterpolatedStringExpressionSyntax i:
                    return Interpolated(i);
                case IdentifierNameSyntax id:
                    return Identifier(id);
                case GenericNameSyntax gn:
                    return Identifier(gn);
                case MemberAccessExpressionSyntax ma:
                    return MemberAccess(ma, ma.Name);
                case MemberBindingExpressionSyntax mb:
                    return MemberAccess(mb, mb.Name);
                case InvocationExpressionSyntax inv:
                    return Invocation(inv);
                case BinaryExpressionSyntax b:
                    return Binary(b);
                case PrefixUnaryExpressionSyntax pu:
                    return PrefixUnary(pu);
                case PostfixUnaryExpressionSyntax po:
                    if (po.IsKind(SyntaxKind.SuppressNullableWarningExpression))
                        return E(po.Operand);
                    Fail(po, DbDiagnostics.Assignment, Describe(po));
                    return "default";
                case ConditionalExpressionSyntax c:
                    return ConditionalExpression(c);
                case CastExpressionSyntax c:
                    {
                        var t = Model.GetTypeInfo(c.Type, Ct).Type;
                        if (t == null || t.TypeKind == TypeKind.Error)
                        {
                            Broken = true;
                            return "default";
                        }
                        return String.Concat("(", Ty(t), ")", E(c.Expression));
                    }
                case CheckedExpressionSyntax ch:
                    return String.Concat(ch.Keyword.Text, "(", E(ch.Expression), ")");
                case DefaultExpressionSyntax d:
                    {
                        var t = Model.GetTypeInfo(d, Ct).Type;
                        if (t == null || t.TypeKind == TypeKind.Error)
                        {
                            Broken = true;
                            return "default";
                        }
                        return String.Concat("default(", Ty(t), ")");
                    }
                case IsPatternExpressionSyntax ip:
                    return Pattern(E(ip.Expression), null, ip.Pattern);
                case SwitchExpressionSyntax sw:
                    return SwitchExpression(sw);
                case ConditionalAccessExpressionSyntax ca:
                    return ConditionalAccess(ca);
                case AssignmentExpressionSyntax a:
                    Fail(a, DbDiagnostics.Assignment, Describe(a));
                    return "default";
                case ThrowExpressionSyntax t:
                    Fail(t, DbDiagnostics.Statement, "A 'throw' expression", ": return a value (a nullable result for 'no value')");
                    return "default";
                case AnonymousFunctionExpressionSyntax af:
                    Fail(af, DbDiagnostics.Statement, "A lambda", ": write another [DbFunction] instead");
                    return "default";
                case ThisExpressionSyntax _:
                case BaseExpressionSyntax _:
                    Fail(e, DbDiagnostics.State, e.ToString());
                    return "default";
                case ElementAccessExpressionSyntax ea:
                    if (Model.GetTypeInfo(ea.Expression, Ct).Type?.SpecialType == SpecialType.System_String)
                        Fail(ea, DbDiagnostics.Member, "String indexer", "Sql.Substring(x, index, 1)");
                    else
                        Fail(ea, DbDiagnostics.Statement, Describe(ea), "");
                    return "default";
            }
            var cv = Model.GetConstantValue(e, Ct);
            if (cv.HasValue)
                return ConstLiteral(cv.Value, Model.GetTypeInfo(e, Ct).Type);
            Fail(e, DbDiagnostics.Statement, Describe(e), "");
            return "default";
        }

        String Literal(LiteralExpressionSyntax l)
        {
            if (l.IsKind(SyntaxKind.DefaultLiteralExpression))
            {
                var t = Model.GetTypeInfo(l, Ct).ConvertedType;
                if (t == null || t.TypeKind == TypeKind.Error)
                {
                    Broken = true;
                    return "default";
                }
                return String.Concat("default(", Ty(t), ")");
            }
            if (l.IsKind(SyntaxKind.Utf8StringLiteralExpression))
            {
                Fail(l, DbDiagnostics.Statement, "A UTF-8 string literal", "");
                return "default";
            }
            return l.Token.Text;
        }

        String Identifier(SimpleNameSyntax id)
        {
            var sym = Model.GetSymbolInfo(id, Ct).Symbol;
            switch (sym)
            {
                case IParameterSymbol p:
                    return Name(p.Name);
                case ILocalSymbol l:
                    if (l.IsConst)
                        return ConstLiteral(l.ConstantValue, l.Type);
                    if (LetSizes.TryGetValue(l, out var size))
                        Size += size - 1;
                    return Name(l.Name);
                case IFieldSymbol f:
                    return Field(f, id);
                case IPropertySymbol p:
                    return Property(p, id, null);
                case ITypeSymbol t:
                    return Ty(t);
                case IMethodSymbol _:
                    Fail(id, DbDiagnostics.Statement, "A method group (delegate)", "");
                    return "default";
                case null:
                    Broken = true;
                    return id.ToString();
            }
            Fail(id, DbDiagnostics.Statement, String.Concat("'", id.ToString(), "'"), "");
            return "default";
        }

        String Field(IFieldSymbol f, SyntaxNode node)
        {
            if (f.IsConst)
                return String.Concat(Ty(f.ContainingType), ".", Name(f.Name));
            if (f.ContainingType?.SpecialType == SpecialType.System_String && f.Name == "Empty")
                return "\"\"";
            Fail(node, DbDiagnostics.State, String.Concat(f.ContainingType?.Name, ".", f.Name));
            return "default";
        }

        String Property(IPropertySymbol p, SyntaxNode node, String receiver)
        {
            var ct = p.ContainingType;
            if (receiver != null && ct != null && ct.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && (p.Name == "HasValue" || p.Name == "Value"))
                return String.Concat(receiver, ".", p.Name);
            var who = String.Concat(ct?.Name, ".", p.Name);
            if (ct?.SpecialType == SpecialType.System_String)
            {
                Fail(node, DbDiagnostics.Member, who, Suggest(p.Name, true));
                return "default";
            }
            if (K.IsDateType(ct))
            {
                if (p.IsStatic && (p.Name == "Now" || p.Name == "Today"))
                    Fail(node, DbDiagnostics.Culture, who, "use Sql.UtcNow() (the server's UTC time)");
                else
                    Fail(node, DbDiagnostics.Member, who, Suggest(p.Name, false));
                return "default";
            }
            Fail(node, DbDiagnostics.State, who);
            return "default";
        }

        String MemberAccess(ExpressionSyntax e, SimpleNameSyntax name)
        {
            var sym = Model.GetSymbolInfo(e, Ct).Symbol;
            switch (sym)
            {
                case IFieldSymbol f:
                    if (!f.IsStatic)
                    {
                        Fail(e, DbDiagnostics.State, String.Concat(f.ContainingType?.Name, ".", f.Name));
                        return "default";
                    }
                    return Field(f, e);
                case IPropertySymbol p:
                    {
                        String receiver = null;
                        if (!p.IsStatic)
                            receiver = e is MemberAccessExpressionSyntax ma ? E(ma.Expression) : Receiver;
                        return Property(p, e, receiver);
                    }
                case ITypeSymbol t:
                    return Ty(t);
                case IMethodSymbol _:
                    Fail(e, DbDiagnostics.Statement, "A method group (delegate)", "");
                    return "default";
                case null:
                    Broken = true;
                    return e.ToString();
            }
            Fail(e, DbDiagnostics.Statement, String.Concat("'", e.ToString(), "'"), "");
            return "default";
        }

        static readonly Dictionary<String, String> StringSuggestions = new Dictionary<String, String>(StringComparer.Ordinal)
        {
            ["ToLower"] = "Sql.Lower(x)",
            ["ToLowerInvariant"] = "Sql.Lower(x)",
            ["ToUpper"] = "Sql.Upper(x)",
            ["ToUpperInvariant"] = "Sql.Upper(x)",
            ["Length"] = "Sql.CharLength(x)",
            ["IndexOf"] = "Sql.Position(x, find)",
            ["Contains"] = "Sql.Contains(x, find)",
            ["StartsWith"] = "Sql.StartsWith(x, find)",
            ["EndsWith"] = "Sql.EndsWith(x, find)",
            ["Substring"] = "Sql.Substring(x, start, length)",
            ["Trim"] = "Sql.TrimSpaces(x)",
            ["TrimStart"] = "Sql.TrimSpaces(x)",
            ["TrimEnd"] = "Sql.TrimSpaces(x)",
            ["Replace"] = "Sql.Replace(x, find, with)",
            ["PadLeft"] = "Sql.PadLeft(x, width, pad)",
            ["PadRight"] = "Sql.PadRight(x, width, pad)",
            ["Split"] = "Sql.SplitPart(x, separator, index)",
            ["IsNullOrEmpty"] = "(x ?? \"\") == \"\"",
            ["IsNullOrWhiteSpace"] = "Sql.TrimSpaces(x ?? \"\") == \"\"",
            ["Equals"] = "== (ordinal)",
            ["Compare"] = "== / != (ordinal)",
            ["CompareTo"] = "== / != (ordinal)",
            ["CompareOrdinal"] = "== / != (ordinal)",
            ["Concat"] = "+ or an interpolated string with String values",
            ["Join"] = "+ or Sql.Concat",
        };

        static readonly Dictionary<String, String> DateSuggestions = new Dictionary<String, String>(StringComparer.Ordinal)
        {
            ["Date"] = "Sql.Truncate(x, DbTimeUnit.Day)",
            ["AddDays"] = "Sql.AddDays(x, n)",
            ["AddHours"] = "Sql.AddHours(x, n)",
            ["AddMinutes"] = "Sql.AddSeconds(x, n * 60)",
            ["AddSeconds"] = "Sql.AddSeconds(x, n)",
            ["AddMonths"] = "Sql.AddMonths(x, n)",
            ["AddYears"] = "Sql.AddMonths(x, n * 12)",
            ["Year"] = "Sql.DatePart(x, DbDatePart.Year)",
            ["Month"] = "Sql.DatePart(x, DbDatePart.Month)",
            ["Day"] = "Sql.DatePart(x, DbDatePart.Day)",
            ["Hour"] = "Sql.DatePart(x, DbDatePart.Hour)",
            ["Minute"] = "Sql.DatePart(x, DbDatePart.Minute)",
            ["Second"] = "Sql.DatePart(x, DbDatePart.Second)",
            ["DayOfWeek"] = "Sql.DatePart(x, DbDatePart.IsoDayOfWeek)",
            ["DayOfYear"] = "Sql.DatePart(x, DbDatePart.DayOfYear)",
            ["UtcNow"] = "Sql.UtcNow()",
            ["Subtract"] = "Sql.DiffSeconds(from, to)",
            ["Ticks"] = "Sql.UnixSeconds(x)",
            ["op_Subtraction"] = "Sql.DiffSeconds(from, to) or Sql.AddSeconds(x, -n)",
            ["op_Addition"] = "Sql.AddSeconds(x, n) / Sql.AddDays(x, n)",
        };

        static String Suggest(String member, bool text)
        {
            var map = text ? StringSuggestions : DateSuggestions;
            return map.TryGetValue(member, out var s) ? s : "a Sql.* function (_docs/10_Functions.md)";
        }

        static readonly HashSet<String> MathAllowed = new HashSet<String>(StringComparer.Ordinal) { "Abs", "Min", "Max", "Floor", "Ceiling", "Sign", "Truncate", "Clamp" };

        static readonly HashSet<String> SqlTableAccess = new HashSet<String>(StringComparer.Ordinal) { "Count", "CountDistinct", "Sum", "Min", "Max", "Avg", "AnyValue", "Exists" };

        static readonly HashSet<String> SqlNotInBodies = new HashSet<String>(StringComparer.Ordinal) { "Raw", "Call", "New", "Regex", "Like", "Match", "MatchRank" };

        static readonly HashSet<String> SqlNondeterministic = new HashSet<String>(StringComparer.Ordinal) { "UtcNow", "Now" };

        String Invocation(InvocationExpressionSyntax inv)
        {
            if (inv.Expression is IdentifierNameSyntax nid && nid.Identifier.ValueText == "nameof")
            {
                var cv = Model.GetConstantValue(inv, Ct);
                if (cv.HasValue)
                    return ConstLiteral(cv.Value, Model.GetTypeInfo(inv, Ct).Type);
            }
            var op = Model.GetOperation(inv, Ct) as IInvocationOperation;
            if (op == null || op.TargetMethod == null)
            {
                Broken = true;
                return "default";
            }
            var m = op.TargetMethod;
            var ct = m.ContainingType;
            var who = String.Concat(ct?.Name, ".", m.Name);
            if (!CheckCall(inv, op, m, who))
                return "default";
            if (op.Instance != null && !(op.Instance is IConditionalAccessInstanceOperation))
            {
                Fail(inv, DbDiagnostics.Call, who, "");
                return "default";
            }
            var sb = new StringBuilder();
            sb.Append(Ty(ct)).Append('.').Append(Name(m.Name));
            if (m.IsGenericMethod)
            {
                sb.Append('<');
                for (int i = 0; i < m.TypeArguments.Length; ++i)
                {
                    if (i > 0)
                        sb.Append(", ");
                    sb.Append(Ty(m.TypeArguments[i]));
                }
                sb.Append('>');
            }
            sb.Append('(');
            var args = op.Arguments.OrderBy(a => a.Parameter?.Ordinal ?? 0).ToList();
            var first = true;
            foreach (var a in args)
            {
                foreach (var text in Argument(a))
                {
                    if (!first)
                        sb.Append(", ");
                    first = false;
                    sb.Append(text);
                }
            }
            sb.Append(')');
            return sb.ToString();
        }

        IEnumerable<String> Argument(IArgumentOperation a)
        {
            if (a.Parameter != null && a.Parameter.RefKind != RefKind.None && a.Parameter.RefKind != RefKind.In)
            {
                Fail(a.Syntax, DbDiagnostics.Statement, "A ref / out argument", "");
                return new[] { "default" };
            }
            switch (a.ArgumentKind)
            {
                case ArgumentKind.DefaultValue:
                    {
                        var p = a.Parameter;
                        var cv = a.Value.ConstantValue;
                        if (cv.HasValue)
                            return new[] { ConstLiteral(cv.Value, p.Type) };
                        if (p.HasExplicitDefaultValue)
                            return new[] { ConstLiteral(p.ExplicitDefaultValue, p.Type) };
                        return new[] { String.Concat("default(", Ty(p.Type), ")") };
                    }
                case ArgumentKind.ParamArray:
                    {
                        var list = new List<String>();
                        if (a.Value is IArrayCreationOperation ac && ac.Initializer != null)
                            foreach (var el in ac.Initializer.ElementValues)
                                list.Add(ArgumentValue(el));
                        else
                            list.Add(ArgumentValue(a.Value));
                        return list;
                    }
                default:
                    return new[] { ArgumentValue(a.Value) };
            }
        }

        String ArgumentValue(IOperation value)
        {
            var v = value;
            while (v is IConversionOperation conv && conv.IsImplicit)
                v = conv.Operand;
            if (v is IConditionalAccessInstanceOperation)
                return Receiver ?? "default";
            var syntax = value.Syntax;
            if (syntax is ArgumentSyntax arg)
                return E(arg.Expression);
            if (syntax is ExpressionSyntax ex)
                return E(ex);
            Broken = true;
            return "default";
        }

        /// <summary>
        /// Check that a call can be translated (and record [DbFunction] calls / nondeterminism)
        /// </summary>
        bool CheckCall(InvocationExpressionSyntax inv, IInvocationOperation op, IMethodSymbol m, String who)
        {
            var ct = m.ContainingType;
            if (ct == null)
            {
                Broken = true;
                return false;
            }
            if (K.Sql != null ? DbKnownSymbols.Is(ct, K.Sql) : ct.ToDisplayString() == "SysWeaver.Db.Sql")
            {
                if (SqlTableAccess.Contains(m.Name))
                {
                    Fail(inv, DbDiagnostics.Call, who, ": aggregates and sub queries need table access, compute the value at the call site and pass it as an argument");
                    return false;
                }
                if (SqlNotInBodies.Contains(m.Name))
                {
                    Fail(inv, DbDiagnostics.Call, who, ": not available in function bodies");
                    return false;
                }
                if (m.Name == "Now")
                {
                    Fail(inv, DbDiagnostics.Culture, who, "use Sql.UtcNow() (the server's UTC time)");
                    return false;
                }
                if (SqlNondeterministic.Contains(m.Name))
                    Nondeterministic = true;
                CheckSqlConstants(op, m);
                return true;
            }
            var attr = K.GetFunctionAttribute(m);
            if (attr != null)
            {
                Calls.Add(new KeyValuePair<IMethodSymbol, Location>(m, inv.GetLocation()));
                if (DbKnownSymbols.IsExtern(attr))
                    Nondeterministic = true;
                else if (!m.Locations.Any(x => x.IsInSource) && !IsDeterministicInMetadata(m))
                    Nondeterministic = true;
                return true;
            }
            if (K.Math != null && DbKnownSymbols.Is(ct, K.Math))
            {
                if (MathAllowed.Contains(m.Name))
                    return true;
                Fail(inv, DbDiagnostics.Call, who, m.Name == "Round"
                    ? ": use Sql.Round (half away from zero on every side)"
                    : ": only Math.Abs, Min, Max, Floor, Ceiling, Sign, Truncate and Clamp are translated (Sql.* has the others)");
                return false;
            }
            if (m.Name == "ToString" || m.Name == "Format" || m.Name == "Parse" || m.Name == "TryParse" || m.Name == "ParseExact" || m.Name == "TryParseExact")
            {
                Fail(inv, DbDiagnostics.Culture, who, m.Name == "ToString" || m.Name == "Format"
                    ? "use Sql.ToText / Sql.FormatFixed, or + and interpolated strings with String values"
                    : "use Sql.TryParseInt / Sql.TryParseLong");
                return false;
            }
            if (DbKnownSymbols.Is(ct, K.Random) || DbKnownSymbols.Is(ct, K.Guid) || DbKnownSymbols.Is(ct, K.Convert) || DbKnownSymbols.Is(ct, K.CultureInfo))
            {
                Fail(inv, DbDiagnostics.Culture, who, "compute the value in C# and pass it as an argument");
                return false;
            }
            if (ct.SpecialType == SpecialType.System_String)
            {
                if (m.Name == "Concat" && m.IsStatic && m.Parameters.Length >= 2 && m.Parameters.All(p => p.Type.SpecialType == SpecialType.System_String))
                    return true;
                if (m.Name == "Compare")
                {
                    Fail(inv, DbDiagnostics.Culture, who, "use == / != (ordinal)");
                    return false;
                }
                Fail(inv, DbDiagnostics.Member, who, Suggest(m.Name, true));
                return false;
            }
            if (K.IsDateType(ct))
            {
                Fail(inv, DbDiagnostics.Member, who, Suggest(m.Name, false));
                return false;
            }
            Fail(inv, DbDiagnostics.Call, who, ": only Sql.*, whitelisted Math and other [DbFunction]s can be called");
            return false;
        }

        /// <summary>
        /// SWDB1017: arguments of Sql.* functions that must be constants
        /// </summary>
        void CheckSqlConstants(IInvocationOperation op, IMethodSymbol m)
        {
            foreach (var a in op.Arguments)
            {
                var p = a.Parameter;
                if (p == null || a.ArgumentKind != ArgumentKind.Explicit)
                    continue;
                var tn = p.Type?.Name;
                var must = tn == "DbTimeUnit" || tn == "DbDatePart"
                    || (p.Ordinal == 1 && (m.Name == "Round" || m.Name == "FormatFixed" || m.Name == "JsonText"));
                if (!must)
                    continue;
                if (!a.Value.ConstantValue.HasValue)
                    Fail(a.Syntax, DbDiagnostics.Constant, String.Concat("Argument '", p.Name, "' of Sql.", m.Name));
            }
        }

        /// <summary>
        /// Read the Deterministic flag of the [DbExpansion] member of a [DbFunction] from another assembly (true when it isn't visible)
        /// </summary>
        bool IsDeterministicInMetadata(IMethodSymbol m)
        {
            if (K.ExpansionAttribute == null || m.ContainingType == null)
                return true;
            foreach (var member in m.ContainingType.GetMembers())
            {
                if (!(member is IMethodSymbol em))
                    continue;
                foreach (var a in em.GetAttributes())
                {
                    if (!SymbolEqualityComparer.Default.Equals(a.AttributeClass, K.ExpansionAttribute) || a.ConstructorArguments.Length < 1)
                        continue;
                    if (!(a.ConstructorArguments[0].Value is String name) || name != m.Name)
                        continue;
                    if (a.ConstructorArguments.Length > 1)
                    {
                        var types = a.ConstructorArguments[1];
                        if (types.Kind == TypedConstantKind.Array)
                        {
                            if (types.Values.Length != m.Parameters.Length)
                                continue;
                            var match = true;
                            for (int i = 0; i < types.Values.Length && match; ++i)
                                match = types.Values[i].Value is ITypeSymbol t && SymbolEqualityComparer.Default.Equals(t, m.Parameters[i].Type);
                            if (!match)
                                continue;
                        }
                    }
                    foreach (var na in a.NamedArguments)
                        if (na.Key == "Deterministic" && na.Value.Value is bool b)
                            return b;
                    return true;
                }
            }
            return true;
        }

        String Binary(BinaryExpressionSyntax b)
        {
            if (b.IsKind(SyntaxKind.IsExpression) || b.IsKind(SyntaxKind.AsExpression))
            {
                Fail(b, DbDiagnostics.Statement, String.Concat("'", b.OperatorToken.Text, "' with a type"), "");
                return "default";
            }
            if (Model.GetOperation(b, Ct) is IBinaryOperation op)
            {
                var lt = op.LeftOperand.Type;
                var rt = op.RightOperand.Type;
                if (op.OperatorKind == BinaryOperatorKind.Add && op.Type?.SpecialType == SpecialType.System_String)
                {
                    CheckTextOperand(op.LeftOperand);
                    CheckTextOperand(op.RightOperand);
                }
                else if ((op.OperatorKind == BinaryOperatorKind.Add || op.OperatorKind == BinaryOperatorKind.Subtract) && (K.IsDateType(Unwrap(op.LeftOperand).Type) || K.IsDateType(Unwrap(op.RightOperand).Type)))
                {
                    Fail(b, DbDiagnostics.Member, String.Concat("DateTime ", b.OperatorToken.Text), Suggest(op.OperatorKind == BinaryOperatorKind.Add ? "op_Addition" : "op_Subtraction", false));
                    return "default";
                }
                switch (op.OperatorKind)
                {
                    case BinaryOperatorKind.Divide:
                    case BinaryOperatorKind.Remainder:
                        if (!IsNonZeroConstant(op.RightOperand.ConstantValue))
                            Fail(b, DbDiagnostics.Divisor, b.ToString());
                        break;
                    case BinaryOperatorKind.Multiply:
                        if (op.Type?.SpecialType == SpecialType.System_Int32 && !op.LeftOperand.ConstantValue.HasValue && !op.RightOperand.ConstantValue.HasValue)
                            Fail(b, DbDiagnostics.IntMultiply, b.ToString());
                        break;
                    case BinaryOperatorKind.LeftShift:
                    case BinaryOperatorKind.RightShift:
                    case BinaryOperatorKind.UnsignedRightShift:
                        if (!op.RightOperand.ConstantValue.HasValue)
                            Fail(b.Right, DbDiagnostics.Constant, "The shift count");
                        break;
                }
            }
            return String.Concat(E(b.Left), " ", b.OperatorToken.Text, " ", E(b.Right));
        }

        static IOperation Unwrap(IOperation o)
        {
            while (o is IConversionOperation c && c.IsImplicit)
                o = c.Operand;
            return o;
        }

        void CheckTextOperand(IOperation o)
        {
            var u = Unwrap(o);
            if (u.ConstantValue.HasValue && u.ConstantValue.Value == null)
                return;
            var t = u.Type;
            if (t == null || t.SpecialType == SpecialType.System_String)
                return;
            Fail(u.Syntax, DbDiagnostics.TextHole, u.Syntax.ToString(), t.ToDisplayString());
        }

        static bool IsNonZeroConstant(Optional<Object> c)
        {
            if (!c.HasValue || c.Value == null)
                return false;
            switch (c.Value)
            {
                case int i: return i != 0;
                case long l: return l != 0;
                case uint u: return u != 0;
                case ulong ul: return ul != 0;
                case short s: return s != 0;
                case ushort us: return us != 0;
                case byte by: return by != 0;
                case sbyte sb: return sb != 0;
                case double d: return d != 0;
                case float f: return f != 0;
                case decimal m: return m != 0;
            }
            return false;
        }

        String PrefixUnary(PrefixUnaryExpressionSyntax pu)
        {
            switch (pu.Kind())
            {
                case SyntaxKind.LogicalNotExpression:
                case SyntaxKind.UnaryMinusExpression:
                case SyntaxKind.UnaryPlusExpression:
                case SyntaxKind.BitwiseNotExpression:
                    return String.Concat(pu.OperatorToken.Text, E(pu.Operand));
                case SyntaxKind.PreIncrementExpression:
                case SyntaxKind.PreDecrementExpression:
                    Fail(pu, DbDiagnostics.Assignment, Describe(pu));
                    return "default";
            }
            Fail(pu, DbDiagnostics.Statement, Describe(pu), "");
            return "default";
        }

        String ConditionalExpression(ConditionalExpressionSyntax c)
        {
            var cond = E(c.Condition);
            var a = E(c.WhenTrue);
            var b = E(c.WhenFalse);
            var info = Model.GetTypeInfo(c, Ct);
            if (info.Type == null && info.ConvertedType != null && info.ConvertedType.TypeKind != TypeKind.Error)
            {
                // Target typed (c ? 1 : null): give both arms the target type, a lambda body has no target
                var t = Ty(info.ConvertedType);
                a = String.Concat("(", t, ")(", a, ")");
                b = String.Concat("(", t, ")(", b, ")");
            }
            return String.Concat(cond, " ? ", a, " : ", b);
        }

        String SwitchExpression(SwitchExpressionSyntax sw)
        {
            var subject = E(sw.GoverningExpression);
            var info = Model.GetTypeInfo(sw, Ct);
            String cast = null;
            if (info.Type == null && info.ConvertedType != null && info.ConvertedType.TypeKind != TypeKind.Error)
                cast = Ty(info.ConvertedType);
            var arms = sw.Arms;
            if (arms.Count == 0)
            {
                Fail(sw, DbDiagnostics.ControlFlow, "A switch expression without arms");
                return "default";
            }
            var last = arms[arms.Count - 1];
            if (!(last.Pattern is DiscardPatternSyntax) || last.WhenClause != null)
            {
                Fail(sw, DbDiagnostics.ControlFlow, "A switch expression must end with a discard arm (_ => value): no match would throw in C#");
                return "default";
            }
            String Arm(SwitchExpressionArmSyntax arm)
            {
                var v = E(arm.Expression);
                return cast == null ? v : String.Concat("(", cast, ")(", v, ")");
            }
            var result = Arm(last);
            for (int i = arms.Count - 2; i >= 0; --i)
            {
                var arm = arms[i];
                var cond = Pattern(subject, null, arm.Pattern);
                if (arm.WhenClause != null)
                    cond = String.Concat("(", cond, " && ", E(arm.WhenClause.Condition), ")");
                result = String.Concat("(", cond, " ? ", Arm(arm), " : ", result, ")");
            }
            return result;
        }

        /// <summary>
        /// A pattern test of an (already printed) subject: either a constant (case label) or a pattern
        /// </summary>
        String Pattern(String subject, ExpressionSyntax constant, PatternSyntax pattern)
        {
            if (constant != null)
                return IsNull(constant) ? String.Concat("(", subject, " == null)") : String.Concat("(", subject, " == ", E(constant), ")");
            switch (pattern)
            {
                case ConstantPatternSyntax cp:
                    return Pattern(subject, cp.Expression, null);
                case RelationalPatternSyntax rp:
                    return String.Concat("(", subject, " ", rp.OperatorToken.Text, " ", E(rp.Expression), ")");
                case UnaryPatternSyntax up:
                    if (up.Pattern is ConstantPatternSyntax ncp && IsNull(ncp.Expression))
                        return String.Concat("(", subject, " != null)");
                    return String.Concat("!", Pattern(subject, null, up.Pattern));
                case BinaryPatternSyntax bp:
                    return String.Concat("(", Pattern(subject, null, bp.Left), bp.IsKind(SyntaxKind.AndPattern) ? " && " : " || ", Pattern(subject, null, bp.Right), ")");
                case ParenthesizedPatternSyntax pp:
                    return Pattern(subject, null, pp.Pattern);
                case DiscardPatternSyntax _:
                    return "true";
            }
            Fail(pattern, DbDiagnostics.Statement, Describe(pattern), ": only constant, relational, not / and / or and null patterns are translated");
            return "false";
        }

        static bool IsNull(ExpressionSyntax e)
        {
            while (e is ParenthesizedExpressionSyntax p)
                e = p.Expression;
            return e.IsKind(SyntaxKind.NullLiteralExpression);
        }

        String ConditionalAccess(ConditionalAccessExpressionSyntax ca)
        {
            var subject = E(ca.Expression);
            var st = Model.GetTypeInfo(ca.Expression, Ct).Type;
            var t = Model.GetTypeInfo(ca, Ct).Type;
            if (t == null || t.TypeKind == TypeKind.Error || st == null)
            {
                Broken = true;
                return "default";
            }
            var simple = ca.Expression is IdentifierNameSyntax;
            var receiver = st.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                ? String.Concat(simple ? subject : String.Concat("(", subject, ")"), ".Value")
                : subject;
            var saved = Receiver;
            Receiver = receiver;
            var whenNotNull = E(ca.WhenNotNull);
            Receiver = saved;
            var ty = Ty(t);
            return String.Concat("(", subject, " == null ? (", ty, ")null : (", ty, ")(", whenNotNull, "))");
        }

        String Interpolated(InterpolatedStringExpressionSyntax i)
        {
            var parts = new List<String>();
            foreach (var c in i.Contents)
            {
                switch (c)
                {
                    case InterpolatedStringTextSyntax t:
                        if (t.TextToken.ValueText.Length > 0)
                            parts.Add(SymbolDisplay.FormatLiteral(t.TextToken.ValueText, true));
                        break;
                    case InterpolationSyntax h:
                        {
                            if (h.AlignmentClause != null || h.FormatClause != null)
                                Fail(h, DbDiagnostics.Culture, h.ToString(), "format specifiers and alignment can't be translated, use Sql.FormatFixed / Sql.PadLeft");
                            var t = Model.GetTypeInfo(h.Expression, Ct).Type;
                            if (t != null && t.SpecialType != SpecialType.System_String)
                                Fail(h.Expression, DbDiagnostics.TextHole, h.Expression.ToString(), t.ToDisplayString());
                            var v = E(h.Expression);
                            parts.Add(parts.Count == 0 && i.Contents.Count == 1 ? String.Concat("(", v, " ?? \"\")") : v);
                            break;
                        }
                }
            }
            if (parts.Count == 0)
                return "\"\"";
            if (parts.Count == 1)
                return parts[0];
            return Concat(parts, 0);
        }

        /// <summary>
        /// String.Concat with 2 - 4 String arguments, nested for more (never the params array / span overloads: an expression tree can't hold a
        /// span and the translator wants the parts as arguments)
        /// </summary>
        static String Concat(List<String> parts, int start)
        {
            var n = parts.Count - start;
            if (n == 1)
                return parts[start];
            if (n <= 4)
                return String.Concat("global::System.String.Concat(", String.Join(", ", parts.Skip(start)), ")");
            return String.Concat("global::System.String.Concat(", parts[start], ", ", parts[start + 1], ", ", parts[start + 2], ", ", Concat(parts, start + 3), ")");
        }

        #endregion//Expressions
    }
}
