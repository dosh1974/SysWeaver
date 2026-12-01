using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace SysWeaver.Db.Generators
{
    /// <summary>
    /// Marks the use of members that a target database doesn't support (_docs/12_Support.md):
    /// SWDB1101 not available on an implemented database (warning), SWDB1102 not expected to be available on a database without a (tested)
    /// provider (info, speculative), SWDB1103 only partially supported (info), SWDB1104 unknown target name (warning).
    /// The knowledge is on the members: [DbSupport(targets, level, note)] (SysWeaver.Db and user code).
    /// Targets: the MSBuild property SwDbTargets ("MySql, MsSql": commas, an .editorconfig value ends at a semicolon), or swdb_targets in
    /// .editorconfig (per folder, wins). Default: all databases; "None" turns the analyzer off.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class DbSupportAnalyzer : DiagnosticAnalyzer
    {
        const String AttributeName = "SysWeaver.Db.DbSupportAttribute";
        const String BuildProperty = "build_property.SwDbTargets";
        const String EditorConfigKey = "swdb_targets";

        public static readonly DiagnosticDescriptor Unsupported = new DiagnosticDescriptor("SWDB1101", "Not available on a target database",
            "{0} is not available on {1}", "SysWeaver.Db.Support", DiagnosticSeverity.Warning, true);

        public static readonly DiagnosticDescriptor Speculative = new DiagnosticDescriptor("SWDB1102", "Not expected to be available on a target database (speculative)",
            "{0} is not expected to be available on {1} (speculative: no tested provider)", "SysWeaver.Db.Support", DiagnosticSeverity.Info, true);

        public static readonly DiagnosticDescriptor Partial = new DiagnosticDescriptor("SWDB1103", "Partially supported on a target database",
            "{0} is partially supported on {1}", "SysWeaver.Db.Support", DiagnosticSeverity.Info, true);

        public static readonly DiagnosticDescriptor UnknownTarget = new DiagnosticDescriptor("SWDB1104", "Unknown target database",
            "\"{0}\" is not a target database, use a comma separated list of MySql, PostgreSql, MsSql, MariaDb, Sqlite, Oracle, Db2, Implemented, All or None", "SysWeaver.Db.Support",
            DiagnosticSeverity.Warning, true, customTags: WellKnownDiagnosticTags.CompilationEnd);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Unsupported, Speculative, Partial, UnknownTarget);

        // the values of SysWeaver.Db.DbTargets (the analyzer can't reference SysWeaver.Db)
        internal const int MySql = 1, PostgreSql = 2, MsSql = 4, MariaDb = 8, Sqlite = 16, Oracle = 32, Db2 = 64;
        const int Implemented = MySql | PostgreSql | MsSql | MariaDb | Sqlite;
        const int AllTargets = Implemented | MariaDb | Sqlite | Oracle | Db2;

        static readonly KeyValuePair<int, String>[] Names =
        {
            new KeyValuePair<int, String>(MySql, "MySQL"), new KeyValuePair<int, String>(PostgreSql, "PostgreSQL"), new KeyValuePair<int, String>(MsSql, "SQL Server"),
            new KeyValuePair<int, String>(MariaDb, "MariaDB"), new KeyValuePair<int, String>(Sqlite, "SQLite"), new KeyValuePair<int, String>(Oracle, "Oracle"),
            new KeyValuePair<int, String>(Db2, "Db2"),
        };

        /// <summary>
        /// The targets of a file (.editorconfig, else the MSBuild property, else all)
        /// </summary>
        internal static int TargetsOf(AnalyzerConfigOptionsProvider o, SyntaxTree tree)
            => o.GetOptions(tree).TryGetValue(EditorConfigKey, out var v) && !String.IsNullOrWhiteSpace(v) || o.GlobalOptions.TryGetValue(BuildProperty, out v) && !String.IsNullOrWhiteSpace(v) ? State.Parse(v, out _) : AllTargets;

        sealed class Mark
        {
            public int Targets;
            public bool None;
            public String Note;
            public String Argument;
        }

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(Start);
        }

        static void Start(CompilationStartAnalysisContext cs)
        {
            var attribute = cs.Compilation.GetTypeByMetadataName(AttributeName);
            if (attribute == null)
                return;
            var s = new State(attribute, cs.Options.AnalyzerConfigOptionsProvider);
            // the names that can be marked: the identifiers of other names are never resolved
            s.Collect(cs.Compilation.GlobalNamespace, attribute.ContainingAssembly, cs.Compilation.Assembly, cs.CancellationToken);
            if (s.MarkedNames.Count > 0)
                cs.RegisterSyntaxNodeAction(s.Analyze, SyntaxKind.IdentifierName, SyntaxKind.GenericName);
            cs.RegisterSymbolAction(s.AnalyzeType, SymbolKind.NamedType);
            cs.RegisterCompilationEndAction(s.ReportUnknown);
        }

        sealed class State
        {
            readonly INamedTypeSymbol Attribute;
            readonly AnalyzerConfigOptionsProvider Options;
            readonly int Global;
            readonly String GlobalUnknown;
            public readonly HashSet<String> MarkedNames = new HashSet<String>(StringComparer.Ordinal);
            readonly Dictionary<ISymbol, List<Mark>> Marks = new Dictionary<ISymbol, List<Mark>>(SymbolEqualityComparer.Default);

            public State(INamedTypeSymbol attribute, AnalyzerConfigOptionsProvider options)
            {
                Attribute = attribute;
                Options = options;
                Global = options.GlobalOptions.TryGetValue(BuildProperty, out var v) && !String.IsNullOrWhiteSpace(v) ? Parse(v, out GlobalUnknown) : AllTargets;
            }

            /// <summary>
            /// The targets of a list; unknown names are skipped (the first one is returned, reported at the end of the compilation)
            /// </summary>
            internal static int Parse(String text, out String unknown)
            {
                unknown = null;
                var r = 0;
                foreach (var part in text.Split(',', '|', ' '))
                {
                    var p = part.Trim();
                    switch (p.ToLowerInvariant())
                    {
                        case "":
                        case "none": break;
                        case "all": r |= AllTargets; break;
                        case "implemented": r |= Implemented; break;
                        case "mysql": r |= MySql; break;
                        case "postgresql": r |= PostgreSql; break;
                        case "mssql":
                        case "sqlserver": r |= MsSql; break;
                        case "mariadb": r |= MariaDb; break;
                        case "sqlite": r |= Sqlite; break;
                        case "oracle": r |= Oracle; break;
                        case "db2": r |= Db2; break;
                        default: unknown = unknown ?? p; break;
                    }
                }
                return r;
            }

            int TargetsOf(SyntaxTree tree)
                => Options.GetOptions(tree).TryGetValue(EditorConfigKey, out var v) && !String.IsNullOrWhiteSpace(v) ? Parse(v, out _) : Global;

            public void ReportUnknown(CompilationAnalysisContext c)
            {
                if (GlobalUnknown != null)
                    c.ReportDiagnostic(Diagnostic.Create(UnknownTarget, Location.None, GlobalUnknown));
                var seen = new HashSet<String>(StringComparer.Ordinal);
                foreach (var tree in c.Compilation.SyntaxTrees)
                    if (Options.GetOptions(tree).TryGetValue(EditorConfigKey, out var v) && seen.Add(v))
                    {
                        Parse(v, out var unknown);
                        if (unknown != null)
                            c.ReportDiagnostic(Diagnostic.Create(UnknownTarget, Location.None, unknown));
                    }
            }

            #region Marked members

            public void Collect(INamespaceSymbol ns, IAssemblySymbol core, IAssemblySymbol own, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var m in ns.GetMembers())
                    if (m is INamespaceSymbol n)
                        Collect(n, core, own, ct);
                    else if (m is INamedTypeSymbol t && (Same(t.ContainingAssembly, core) || Same(t.ContainingAssembly, own) || References(t.ContainingAssembly, core)))
                        Collect(t);
            }

            readonly Dictionary<IAssemblySymbol, bool> Referencing = new Dictionary<IAssemblySymbol, bool>(SymbolEqualityComparer.Default);

            bool References(IAssemblySymbol a, IAssemblySymbol core)
            {
                if (a == null)
                    return false;
                if (Referencing.TryGetValue(a, out var r))
                    return r;
                foreach (var m in a.Modules)
                    foreach (var x in m.ReferencedAssemblySymbols)
                        r |= Same(x, core);
                return Referencing[a] = r;
            }

            static bool Same(ISymbol a, ISymbol b) => SymbolEqualityComparer.Default.Equals(a, b);

            void Collect(INamedTypeSymbol t)
            {
                Collect((ISymbol)t);
                foreach (var m in t.GetMembers())
                    if (m is INamedTypeSymbol n)
                        Collect(n);
                    else if (!m.IsImplicitlyDeclared)
                        Collect(m);
            }

            void Collect(ISymbol s)
            {
                List<Mark> l = null;
                foreach (var a in s.GetAttributes())
                {
                    if (!Same(a.AttributeClass, Attribute) || a.ConstructorArguments.Length < 3 || !(a.ConstructorArguments[0].Value is int targets) || !(a.ConstructorArguments[1].Value is int level))
                        continue;
                    String argument = null;
                    foreach (var na in a.NamedArguments)
                        if (na.Key == "Argument")
                            argument = na.Value.Value as String;
                    (l = l ?? new List<Mark>()).Add(new Mark { Targets = targets, None = level == 0, Note = a.ConstructorArguments[2].Value as String, Argument = argument });
                }
                if (l == null)
                    return;
                Marks[s.OriginalDefinition] = l;
                var name = s is IMethodSymbol m && m.MethodKind == MethodKind.Constructor ? m.ContainingType.Name : s.Name;
                MarkedNames.Add(name);
                if (name.EndsWith("Attribute", StringComparison.Ordinal))
                    MarkedNames.Add(name.Substring(0, name.Length - 9));
            }

            #endregion//Marked members

            #region Uses

            public void Analyze(SyntaxNodeAnalysisContext c)
            {
                var node = (SimpleNameSyntax)c.Node;
                if (!MarkedNames.Contains(node.Identifier.ValueText) || node.IsPartOfStructuredTrivia() || InNameOf(node))
                    return;
                var targets = TargetsOf(node.SyntaxTree);
                if (targets == 0)
                    return;
                var info = c.SemanticModel.GetSymbolInfo(node, c.CancellationToken);
                var symbol = info.Symbol;
                if (symbol == null)
                    return;
                Report(c, node, symbol, targets);
                // [X] / new X() resolve to the constructor: the type carries the marks
                if (symbol is IMethodSymbol ctor && ctor.MethodKind == MethodKind.Constructor)
                    Report(c, node, ctor.ContainingType, targets);
            }

            static bool InNameOf(SyntaxNode node)
            {
                for (var n = node.Parent; n != null && n is ExpressionSyntax || n is ArgumentSyntax || n is ArgumentListSyntax; n = n.Parent)
                    if (n is InvocationExpressionSyntax i && i.Expression is IdentifierNameSyntax id && id.Identifier.ValueText == "nameof")
                        return true;
                return false;
            }

            void Report(SyntaxNodeAnalysisContext c, SimpleNameSyntax node, ISymbol symbol, int targets)
            {
                if (!TryMarks(symbol, out var marks))
                    return;
                // a type name on the left of a member access / as a declaration isn't a use of an enum or static class: the member is
                if (symbol is INamedTypeSymbol t && t.TypeKind == TypeKind.Enum)
                    return;
                StringBuilder none = null, spec = null, partial = null;
                foreach (var m in marks)
                {
                    var hit = m.Targets & targets;
                    if (hit == 0 || m.Argument != null && !HasArgument(c, node, symbol, m.Argument))
                        continue;
                    if (!m.None)
                        Append(ref partial, hit, m.Note);
                    else
                    {
                        Append(ref none, hit & Implemented, m.Note);
                        Append(ref spec, hit & ~Implemented, m.Note);
                    }
                }
                var name = Display(symbol);
                var loc = node.GetLocation();
                if (none != null)
                    c.ReportDiagnostic(Diagnostic.Create(Unsupported, loc, name, none.ToString()));
                if (spec != null)
                    c.ReportDiagnostic(Diagnostic.Create(Speculative, loc, name, spec.ToString()));
                if (partial != null)
                    c.ReportDiagnostic(Diagnostic.Create(Partial, loc, name, partial.ToString()));
            }

            bool TryMarks(ISymbol symbol, out List<Mark> marks)
            {
                var s = symbol;
                if (s is IMethodSymbol m && m.ReducedFrom != null)
                    s = m.ReducedFrom;
                return Marks.TryGetValue(s.OriginalDefinition, out marks);
            }

            /// <summary>
            /// The call passes another value than the constant false / null for the parameter (an omitted argument is the default)
            /// </summary>
            static bool HasArgument(SyntaxNodeAnalysisContext c, SyntaxNode node, ISymbol symbol, String parameter)
            {
                if (!(symbol is IMethodSymbol m))
                    return false;
                var n = node.Parent;
                while (n is MemberAccessExpressionSyntax || n is MemberBindingExpressionSyntax)
                    n = n.Parent;
                if (!(n is InvocationExpressionSyntax call))
                    return false;
                var args = call.ArgumentList.Arguments;
                for (var i = 0; i < args.Count; ++i)
                {
                    var name = args[i].NameColon?.Name.Identifier.ValueText ?? (i < m.Parameters.Length ? m.Parameters[i].Name : null);
                    if (name != parameter)
                        continue;
                    var v = c.SemanticModel.GetConstantValue(args[i].Expression, c.CancellationToken);
                    return !v.HasValue || !(v.Value == null || v.Value is bool b && !b);
                }
                return false;
            }

            #endregion//Uses

            #region Combinations

            /// <summary>
            /// [DbFullText] together with range partitions: MySql has no full text indexes on partitioned tables, the SQL Server provider neither
            /// </summary>
            public void AnalyzeType(SymbolAnalysisContext c)
            {
                var t = (INamedTypeSymbol)c.Symbol;
                AttributeData partition = null;
                var fullText = false;
                foreach (var a in t.GetAttributes())
                {
                    if (!IsCore(a.AttributeClass))
                        continue;
                    if (a.AttributeClass.Name == "DbFullTextAttribute")
                        fullText = true;
                    if (a.AttributeClass.Name == "DbPartitionByTimeAttribute" || a.AttributeClass.Name == "DbPartitionByKeyAttribute")
                        partition = a;
                }
                if (partition == null)
                    return;
                if (!fullText)
                    foreach (var m in t.GetMembers())
                        foreach (var a in m.GetAttributes())
                            fullText |= IsCore(a.AttributeClass) && a.AttributeClass.Name == "DbFullTextAttribute";
                var syntax = partition.ApplicationSyntaxReference;
                if (!fullText || syntax == null)
                    return;
                var targets = TargetsOf(syntax.SyntaxTree);
                var loc = Location.Create(syntax.SyntaxTree, syntax.Span);
                StringBuilder none = null, spec = null;
                const String note = "no full text index on a partitioned table";
                Append(ref none, targets & (MySql | MsSql), note);
                Append(ref spec, targets & MariaDb, note);
                var name = "[DbFullText] on a partitioned table";
                if (none != null)
                    c.ReportDiagnostic(Diagnostic.Create(Unsupported, loc, name, none.ToString()));
                if (spec != null)
                    c.ReportDiagnostic(Diagnostic.Create(Speculative, loc, name, spec.ToString()));
            }

            bool IsCore(INamedTypeSymbol t) => t != null && Same(t.ContainingAssembly, Attribute.ContainingAssembly);

            #endregion//Combinations

            /// <summary>
            /// "MySQL, SQLite (note); Oracle (note)"
            /// </summary>
            static void Append(ref StringBuilder sb, int targets, String note)
            {
                if (targets == 0)
                    return;
                if (sb == null)
                    sb = new StringBuilder();
                else
                    sb.Append("; ");
                var first = true;
                foreach (var n in Names)
                    if ((targets & n.Key) != 0)
                    {
                        sb.Append(first ? "" : ", ").Append(n.Value);
                        first = false;
                    }
                if (!String.IsNullOrEmpty(note))
                    sb.Append(" (").Append(note).Append(')');
            }

            static String Display(ISymbol s)
            {
                if (s is INamedTypeSymbol t)
                    return TypeName(t);
                return s.ContainingType == null ? s.Name : String.Concat(TypeName(s.ContainingType), ".", s.Name);
            }

            static String TypeName(INamedTypeSymbol t)
            {
                for (var b = t.BaseType; b != null; b = b.BaseType)
                    if (b.SpecialType == SpecialType.None && b.Name == "Attribute" && b.ContainingNamespace?.Name == "System")
                        return String.Concat("[", t.Name.EndsWith("Attribute", StringComparison.Ordinal) ? t.Name.Substring(0, t.Name.Length - 9) : t.Name, "]");
                return t.Name;
            }
        }
    }
}
