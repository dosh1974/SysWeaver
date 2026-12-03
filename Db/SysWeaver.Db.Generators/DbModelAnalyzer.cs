using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace SysWeaver.Db.Generators
{
    /// <summary>
    /// Checks the attributes of row types at compile time (_docs/13_ModelAnalyzer.md): what the binder would reject when the table is bound
    /// (SWDB1204, 1205, ...) and, more important, what it would silently IGNORE ([DbPrecision] on a String).
    /// The rules follow DbMapping.Default, DbTypeMap.Build and DbTableDef.Build. A member with [DbConverter] is stored as the converter wants:
    /// its type isn't checked.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class DbModelAnalyzer : DiagnosticAnalyzer
    {
        const String Category = "SysWeaver.Db.Model";

        static DiagnosticDescriptor Rule(String id, DiagnosticSeverity severity, String title)
            => new DiagnosticDescriptor(id, title, "{0}", Category, severity, true);

        public static readonly DiagnosticDescriptor WrongType = Rule("SWDB1201", DiagnosticSeverity.Error, "The attribute doesn't apply to the type of the member");
        public static readonly DiagnosticDescriptor Conflict = Rule("SWDB1202", DiagnosticSeverity.Error, "Attributes that contradict each other, or make another one meaningless");
        public static readonly DiagnosticDescriptor BadValue = Rule("SWDB1203", DiagnosticSeverity.Error, "Invalid attribute value");
        public static readonly DiagnosticDescriptor UnknownMember = Rule("SWDB1204", DiagnosticSeverity.Error, "Not a mapped member of the row type");
        public static readonly DiagnosticDescriptor TableRule = Rule("SWDB1205", DiagnosticSeverity.Error, "The table definition isn't valid");
        public static readonly DiagnosticDescriptor NotMapped = Rule("SWDB1206", DiagnosticSeverity.Info, "The member is not a column (an object without [DbJson] / [DbBlob])");
        public static readonly DiagnosticDescriptor KeyLength = Rule("SWDB1207", DiagnosticSeverity.Warning, "The index key can get too long");
        public static readonly DiagnosticDescriptor FloatKey = Rule("SWDB1208", DiagnosticSeverity.Warning, "A floating point key");
        public static readonly DiagnosticDescriptor DefaultDecimal = Rule("SWDB1209", DiagnosticSeverity.Warning, "A decimal with the default precision");
        public static readonly DiagnosticDescriptor UseNameOf = Rule("SWDB1210", DiagnosticSeverity.Info, "Use nameof for member names");
        public static readonly DiagnosticDescriptor LosesValue = Rule("SWDB1211", DiagnosticSeverity.Warning, "Values of this type are silently changed on a target database");
        public static readonly DiagnosticDescriptor RejectsValue = Rule("SWDB1212", DiagnosticSeverity.Warning, "Some values of this type are rejected on a target database");
        public static readonly DiagnosticDescriptor Microseconds = Rule("SWDB1213", DiagnosticSeverity.Hidden, "Stored with microseconds (the 100 ns digit is dropped)");
        public static readonly DiagnosticDescriptor LoneSurrogate = Rule("SWDB1214", DiagnosticSeverity.Warning, "Half of a surrogate pair can't be stored");
        public static readonly DiagnosticDescriptor CutText = Rule("SWDB1215", DiagnosticSeverity.Warning, "Cutting a text can leave half of a character");
        public static readonly DiagnosticDescriptor SpeculativeRange = Rule("SWDB1216", DiagnosticSeverity.Info, "Some values don't fit on a database without a provider (speculative)");
        public static readonly DiagnosticDescriptor FixedText = Rule("SWDB1217", DiagnosticSeverity.Info, "A fixed length text changes shorter values");
        public static readonly DiagnosticDescriptor FullTextCase = Rule("SWDB1218", DiagnosticSeverity.Warning, "A full text search is case sensitive on MySQL");
        public static readonly DiagnosticDescriptor FullTextMixed = Rule("SWDB1219", DiagnosticSeverity.Warning, "The columns of a full text index differ on MySQL");
        public static readonly DiagnosticDescriptor RoundtripNotNeeded = Rule("SWDB1220", DiagnosticSeverity.Warning, "[DbRoundtrip] changes nothing on this type");
        public static readonly DiagnosticDescriptor TargetTable = Rule("SWDB1221", DiagnosticSeverity.Warning, "The table can't be created like this on a target database");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; }
            = ImmutableArray.Create(WrongType, Conflict, BadValue, UnknownMember, TableRule, NotMapped, KeyLength, FloatKey, DefaultDecimal, UseNameOf, LosesValue, RejectsValue, Microseconds, LoneSurrogate, CutText, SpeculativeRange, FixedText, FullTextCase, FullTextMixed, RoundtripNotNeeded, TargetTable);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(cs =>
            {
                var key = cs.Compilation.GetTypeByMetadataName("SysWeaver.Db.DbKeyAttribute");
                if (key == null)
                    return;
                var m = new Model(key.ContainingAssembly, cs.Compilation, cs.Options.AnalyzerConfigOptionsProvider);
                cs.RegisterSymbolAction(m.Analyze, SymbolKind.NamedType);
                cs.RegisterOperationAction(m.AnalyzeAssignment, OperationKind.SimpleAssignment);
            });
        }

        /// <summary>
        /// The column kinds the rules need (DbTypeKind of the core, what a member is stored as)
        /// </summary>
        enum Kind
        {
            Unknown, Bool, Integer, Float, Decimal, String, Text, Binary, Blob, Guid, DateTime, Date, Time, TimeSpan, Json, Enum, Custom, None,
        }

        /// <summary>
        /// The attributes of a member by their short name ("DbPrecision")
        /// </summary>
        sealed class Attrs
        {
            public readonly List<KeyValuePair<String, AttributeData>> All = new List<KeyValuePair<String, AttributeData>>();

            public AttributeData this[String name]
            {
                get
                {
                    foreach (var a in All)
                        if (a.Key == name)
                            return a.Value;
                    return null;
                }
            }

            public bool Has(String name) => this[name] != null;
        }

        sealed class Member
        {
            public ISymbol Symbol;
            public ITypeSymbol Type;        // Nullable<T> unwrapped
            public bool NullableValue;
            public Attrs Attrs;
            public Kind Kind;
            public bool Mapped;
            public String Column;
            public String Name => Symbol.Name;
        }

        sealed class Model
        {
            readonly IAssemblySymbol Core;
            readonly AnalyzerConfigOptionsProvider Options;
            readonly INamedTypeSymbol Guid, DateTimeOffset, DateOnly, TimeOnly, TimeSpan;

            public Model(IAssemblySymbol core, Compilation c, AnalyzerConfigOptionsProvider options)
            {
                Core = core;
                Options = options;
                Guid = c.GetTypeByMetadataName("System.Guid");
                DateTimeOffset = c.GetTypeByMetadataName("System.DateTimeOffset");
                DateOnly = c.GetTypeByMetadataName("System.DateOnly");
                TimeOnly = c.GetTypeByMetadataName("System.TimeOnly");
                TimeSpan = c.GetTypeByMetadataName("System.TimeSpan");
            }

            static bool Same(ISymbol a, ISymbol b) => a != null && SymbolEqualityComparer.Default.Equals(a, b);

            Attrs AttrsOf(ISymbol s)
            {
                var r = new Attrs();
                foreach (var a in s.GetAttributes())
                {
                    var c = a.AttributeClass;
                    if (c == null || !Same(c.ContainingAssembly, Core))
                        continue;
                    var n = c.Name;
                    r.All.Add(new KeyValuePair<String, AttributeData>(n.EndsWith("Attribute", StringComparison.Ordinal) ? n.Substring(0, n.Length - 9) : n, a));
                }
                return r;
            }

            #region Types

            static bool IsInteger(ITypeSymbol t)
            {
                switch (t.SpecialType)
                {
                    case SpecialType.System_SByte:
                    case SpecialType.System_Byte:
                    case SpecialType.System_Int16:
                    case SpecialType.System_UInt16:
                    case SpecialType.System_Int32:
                    case SpecialType.System_UInt32:
                    case SpecialType.System_Int64:
                    case SpecialType.System_UInt64:
                        return true;
                }
                return false;
            }

            /// <summary>
            /// Memory&lt;byte&gt; / ReadOnlyMemory&lt;byte&gt;
            /// </summary>
            static bool IsByteMemory(ITypeSymbol t)
                => t is INamedTypeSymbol n && n.TypeArguments.Length == 1 && n.TypeArguments[0].SpecialType == SpecialType.System_Byte && (n.Name == "Memory" || n.Name == "ReadOnlyMemory")
                    && n.ContainingNamespace?.Name == "System" && n.ContainingNamespace.ContainingNamespace?.IsGlobalNamespace == true;

            static bool IsBinary(ITypeSymbol t) => IsByteMemory(t) || (t is IArrayTypeSymbol a && a.ElementType.SpecialType == SpecialType.System_Byte && a.Rank == 1);

            /// <summary>
            /// The member is stored compressed or serialized (the server can't compare it): [DbBlob], binary data unless [DbBinary(Compressor = null)] / [DbComputed]
            /// </summary>
            static bool IsOpaque(Member m)
            {
                var at = m.Attrs;
                // [DbProtect]: encrypted, equal values only comparable with Find = true (deterministic)
                if (at["DbProtect"] is { } prot)
                {
                    foreach (var n in prot.NamedArguments)
                        if (n.Key == "Find" && n.Value.Value is bool f && f)
                            return false;
                    return true;
                }
                if (at.Has("DbConverter") || at.Has("DbJson"))
                    return false;
                if (at.Has("DbBlob") && !IsBinary(m.Type))
                    return true;
                if (at.Has("DbBinary") && m.Type.SpecialType == SpecialType.System_String)
                {
                    // uncompressed (Compressor = null): equal texts are equal bytes, == / IN / an index work
                    foreach (var n in at["DbBinary"].NamedArguments)
                        if (n.Key == "Compressor")
                            return !String.IsNullOrEmpty(n.Value.Value as String);
                    return true;
                }
                if (!IsBinary(m.Type))
                    return false;
                var a = at["DbBinary"] ?? at["DbBlob"];
                if (a == null)
                    return !at.Has("DbComputed");
                foreach (var n in a.NamedArguments)
                    if (n.Key == "Compressor")
                        return !String.IsNullOrEmpty(n.Value.Value as String);
                return true;
            }

            /// <summary>
            /// The default column kind of a CLR type (DbMapping.OfClr), None = no mapping
            /// </summary>
            Kind ClrKind(ITypeSymbol t)
            {
                if (t.TypeKind == TypeKind.Error || t.TypeKind == TypeKind.TypeParameter)
                    return Kind.Unknown;
                if (t.TypeKind == TypeKind.Enum)
                    return Kind.Integer;
                if (IsInteger(t))
                    return Kind.Integer;
                switch (t.SpecialType)
                {
                    case SpecialType.System_Boolean: return Kind.Bool;
                    case SpecialType.System_Single:
                    case SpecialType.System_Double: return Kind.Float;
                    case SpecialType.System_Decimal: return Kind.Decimal;
                    case SpecialType.System_String:
                    case SpecialType.System_Char: return Kind.String;
                    case SpecialType.System_DateTime: return Kind.DateTime;
                }
                if (t is IArrayTypeSymbol a)
                    return a.ElementType.SpecialType == SpecialType.System_Byte && a.Rank == 1 ? Kind.Blob : Kind.None;
                if (IsByteMemory(t))
                    return Kind.Blob;
                if (Same(t, Guid))
                    return Kind.Guid;
                if (Same(t, DateTimeOffset))
                    return Kind.DateTime;
                if (Same(t, DateOnly))
                    return Kind.Date;
                if (Same(t, TimeOnly))
                    return Kind.Time;
                if (Same(t, TimeSpan))
                    return Kind.TimeSpan;
                return Kind.None;
            }

            /// <summary>
            /// The kind of a [DbType(DbTypeKind.X)]
            /// </summary>
            static Kind DbTypeKindOf(AttributeData a)
            {
                var arg = a.ConstructorArguments.Length == 1 ? a.ConstructorArguments[0] : default;
                if (arg.Kind != TypedConstantKind.Enum || arg.Type == null)
                    return Kind.Custom;
                foreach (var m in arg.Type.GetMembers())
                    if (m is IFieldSymbol f && f.HasConstantValue && Equals(f.ConstantValue, arg.Value))
                        switch (f.Name)
                        {
                            case "Default": return Kind.Unknown;
                            case "Bool": return Kind.Bool;
                            case "Float32":
                            case "Float64": return Kind.Float;
                            case "Decimal": return Kind.Decimal;
                            case "String":
                            case "FixedString": return Kind.String;
                            case "Text": return Kind.Text;
                            case "Binary":
                            case "FixedBinary": return Kind.Binary;
                            case "Blob": return Kind.Blob;
                            case "Guid": return Kind.Guid;
                            case "DateTime":
                            case "LocalDateTime":
                            case "DateTimeOffset": return Kind.DateTime;
                            case "Date": return Kind.Date;
                            case "Time": return Kind.Time;
                            case "TimeSpan": return Kind.TimeSpan;
                            case "Json":
                            case "Array": return Kind.Json;
                            case "Enum": return Kind.Enum;
                            case "Custom": return Kind.Custom;
                            default: return Kind.Integer;
                        }
                return Kind.Unknown;
            }

            /// <summary>
            /// What the member is stored as (DbMapping.Default): attributes first, then the CLR type
            /// </summary>
            Kind KindOf(ITypeSymbol t, Attrs at)
            {
                if (at.Has("DbConverter"))
                    return Kind.Unknown;
                foreach (var a in at.All)
                {
                    if (a.Key != "DbType")
                        continue;
                    // a provider specific type: the others use the default mapping (which may not exist)
                    if (Named(a.Value, "Provider") is String)
                        return Kind.Unknown;
                    var k = DbTypeKindOf(a.Value);
                    if (k != Kind.Unknown)
                        return k;
                }
                if (at.Has("DbBlob"))
                    return Kind.Blob;
                if (at.Has("DbJson"))
                    return Kind.Json;
                // a String with [DbBinary] / [DbProtect]: its UTF-8 bytes in a binary column
                if ((at.Has("DbBinary") || at.Has("DbProtect")) && t.SpecialType == SpecialType.System_String)
                    return at.Has("DbLength") && IntArg(at["DbLength"], 0) != int.MaxValue ? Kind.Binary : Kind.Blob;
                if (t.TypeKind == TypeKind.Enum)
                    switch (EnumArg(at["DbEnum"], 0))
                    {
                        case "String": return Kind.String;
                        case "Native": return Kind.Enum;
                        default: return Kind.Integer;
                    }
                var d = ClrKind(t);
                if (d == Kind.String && IntArg(at["DbLength"], 0) == int.MaxValue)
                    return Kind.Text;
                if (d == Kind.Blob && at.Has("DbLength") && IntArg(at["DbLength"], 0) != int.MaxValue)
                    return Kind.Binary;
                return d;
            }

            #endregion//Types

            #region Attribute arguments

            static Object Named(AttributeData a, String name)
            {
                foreach (var n in a.NamedArguments)
                    if (n.Key == name && n.Value.Kind != TypedConstantKind.Array)
                        return n.Value.Value;
                return null;
            }

            static int? IntArg(AttributeData a, int index)
                => a != null && a.ConstructorArguments.Length > index && a.ConstructorArguments[index].Kind == TypedConstantKind.Primitive && a.ConstructorArguments[index].Value is int i ? i : (int?)null;

            static String StringArg(AttributeData a, int index)
                => a != null && a.ConstructorArguments.Length > index && a.ConstructorArguments[index].Kind == TypedConstantKind.Primitive ? a.ConstructorArguments[index].Value as String : null;

            /// <summary>
            /// The name of an enum argument (null = none / a combination)
            /// </summary>
            static String EnumArg(AttributeData a, int index)
            {
                if (a == null || a.ConstructorArguments.Length <= index)
                    return null;
                var arg = a.ConstructorArguments[index];
                if (arg.Kind != TypedConstantKind.Enum || arg.Type == null)
                    return null;
                foreach (var m in arg.Type.GetMembers())
                    if (m is IFieldSymbol f && f.HasConstantValue && Equals(f.ConstantValue, arg.Value))
                        return f.Name;
                return null;
            }

            /// <summary>
            /// The strings of a params String[] constructor argument or a String[] named argument
            /// </summary>
            static List<String> Strings(AttributeData a, String named)
            {
                var r = new List<String>();
                void Add(TypedConstant c)
                {
                    if (c.Kind == TypedConstantKind.Array && !c.IsNull)
                        foreach (var v in c.Values)
                            if (v.Value is String s)
                                r.Add(s);
                }
                if (named != null)
                {
                    foreach (var n in a.NamedArguments)
                        if (n.Key == named)
                            Add(n.Value);
                }
                else
                    foreach (var c in a.ConstructorArguments)
                        Add(c);
                return r;
            }

            static Location LocationOf(AttributeData a, ISymbol fallback)
                => a?.ApplicationSyntaxReference is SyntaxReference r ? Location.Create(r.SyntaxTree, r.Span) : fallback.Locations.FirstOrDefault() ?? Location.None;

            #endregion//Attribute arguments

            static readonly HashSet<String> NotColumnAttributes = new HashSet<String>(StringComparer.Ordinal)
            {
                "DbFunction", "DbExpansion", "DbSupport", "DbClientEvaluable", "DbConstructor", "DbJsonIndex",
            };

            public void Analyze(SymbolAnalysisContext c)
            {
                var t = (INamedTypeSymbol)c.Symbol;
                if (t.TypeKind != TypeKind.Class && t.TypeKind != TypeKind.Struct)
                    return;
                var typeAttrs = AttrsOf(t);
                var own = new List<Member>();
                var all = new List<Member>();
                var names = new HashSet<String>(StringComparer.Ordinal);
                var row = typeAttrs.All.Any(a => !NotColumnAttributes.Contains(a.Key));
                for (var x = t; x != null && x.SpecialType == SpecialType.None; x = x.BaseType)
                    foreach (var s in x.GetMembers())
                    {
                        var m = MemberOf(s, t);
                        if (m == null)
                            continue;
                        row |= m.Attrs.All.Any(a => !NotColumnAttributes.Contains(a.Key));
                        if (Same(x, t))
                            own.Add(m);
                        if (names.Add(m.Name))
                            all.Add(m);
                    }
                if (!row && !own.Any(m => m.Attrs.Has("DbJsonIndex")))
                    return;
                foreach (var m in own)
                    Check(c, m);
                if (row)
                    CheckTable(c, t, typeAttrs, own, all);
            }

            Member MemberOf(ISymbol s, INamedTypeSymbol t)
            {
                if (s.IsStatic || s.IsImplicitlyDeclared)
                    return null;
                ITypeSymbol type;
                bool settable;
                switch (s)
                {
                    case IPropertySymbol p when !p.IsIndexer && p.GetMethod != null:
                        type = p.Type;
                        settable = p.SetMethod != null;
                        break;
                    case IFieldSymbol f when !f.IsConst:
                        type = f.Type;
                        settable = !f.IsReadOnly;
                        break;
                    default:
                        return null;
                }
                var m = new Member { Symbol = s, Attrs = AttrsOf(s), Type = type };
                if (type is INamedTypeSymbol n && n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                {
                    m.Type = n.TypeArguments[0];
                    m.NullableValue = true;
                }
                // readonly members are mapped when a constructor parameter has their name (DbTypeMap)
                m.Mapped = !m.Attrs.Has("DbIgnore")
                    && (s.DeclaredAccessibility == Accessibility.Public || m.Attrs.Has("DbColumn"))
                    && (settable || m.Attrs.Has("DbColumn") || t.InstanceConstructors.Any(k => k.Parameters.Any(p => String.Equals(p.Name, s.Name, StringComparison.OrdinalIgnoreCase))));
                m.Column = StringArg(m.Attrs["DbColumn"], 0);
                m.Kind = KindOf(m.Type, m.Attrs);
                return m;
            }

            static String Of(Member m) => String.Concat(m.Symbol.ContainingType.Name, ".", m.Name);

            static String TypeName(Member m)
                => ((m.Symbol as IPropertySymbol)?.Type ?? (m.Symbol as IFieldSymbol)?.Type)?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

            #region Assignments

            readonly System.Collections.Concurrent.ConcurrentDictionary<INamedTypeSymbol, bool> Rows = new System.Collections.Concurrent.ConcurrentDictionary<INamedTypeSymbol, bool>(SymbolEqualityComparer.Default);

            bool IsRow(INamedTypeSymbol t)
                => Rows.GetOrAdd(t, x =>
                {
                    for (var b = x; b != null && b.SpecialType == SpecialType.None; b = b.BaseType)
                    {
                        if (AttrsOf(b).All.Any(a => !NotColumnAttributes.Contains(a.Key)))
                            return true;
                        foreach (var s in b.GetMembers())
                            if ((s is IPropertySymbol || s is IFieldSymbol) && AttrsOf(s).All.Any(a => !NotColumnAttributes.Contains(a.Key)))
                                return true;
                    }
                    return false;
                });

            /// <summary>
            /// row.Text = value (also in object initializers): texts with half a surrogate pair, and cuts that can make one
            /// </summary>
            public void AnalyzeAssignment(OperationAnalysisContext c)
            {
                var a = (ISimpleAssignmentOperation)c.Operation;
                if (!(a.Target is IMemberReferenceOperation r) || !(r.Member is IPropertySymbol || r.Member is IFieldSymbol) || a.Target.Type?.SpecialType != SpecialType.System_String
                    || r.Member.IsStatic || !(r.Member.ContainingType is INamedTypeSymbol t) || AttrsOf(r.Member).Has("DbIgnore"))
                    return;
                foreach (var v in Values(a.Value.Syntax))
                {
                    var constant = a.SemanticModel?.GetConstantValue(v, c.CancellationToken);
                    var lone = constant.HasValue && constant.Value.HasValue && constant.Value.Value is String s && HasLoneSurrogate(s);
                    var cut = !lone && Cuts(v, a.SemanticModel, c.CancellationToken);
                    if (!lone && !cut || !IsRow(t))
                        continue;
                    if (DbSupportAnalyzer.TargetsOf(Options, v.SyntaxTree) == 0)
                        return;
                    c.ReportDiagnostic(lone
                        ? Diagnostic.Create(LoneSurrogate, v.GetLocation(), String.Concat(t.Name, ".", r.Member.Name, ": the text has half of a surrogate pair, it is stored as U+FFFD on MySQL / SQL Server and rejected on PostgreSQL"))
                        : Diagnostic.Create(CutText, v.GetLocation(), String.Concat(t.Name, ".", r.Member.Name, ": cutting a text can split a character (emoji are two chars): the half is stored as U+FFFD on MySQL / SQL Server and rejected on PostgreSQL, use Sql.Left(text, n) or Sql.Substring(text, start, n)")));
                }
            }

            /// <summary>
            /// The possible value expressions: both sides of ?: and ??
            /// </summary>
            static IEnumerable<ExpressionSyntax> Values(SyntaxNode n)
            {
                switch (n)
                {
                    case ParenthesizedExpressionSyntax p:
                        return Values(p.Expression);
                    case ConditionalExpressionSyntax q:
                        return Values(q.WhenTrue).Concat(Values(q.WhenFalse));
                    case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.CoalesceExpression):
                        return Values(b.Left).Concat(Values(b.Right));
                    case ConditionalAccessExpressionSyntax ca:
                        return Values(ca.WhenNotNull);
                    case ExpressionSyntax e:
                        return new[] { e };
                }
                return new ExpressionSyntax[0];
            }

            static bool Cuts(ExpressionSyntax e, SemanticModel m, System.Threading.CancellationToken ct)
            {
                if (m == null)
                    return false;
                if (e is InvocationExpressionSyntax i)
                    return m.GetSymbolInfo(i, ct).Symbol is IMethodSymbol s && s.ContainingType?.SpecialType == SpecialType.System_String && (s.Name == "Substring" || s.Name == "Remove");
                var args = (e as ElementAccessExpressionSyntax)?.ArgumentList ?? (e as ElementBindingExpressionSyntax)?.ArgumentList;
                return args != null && args.Arguments.Count == 1 && args.Arguments[0].Expression is RangeExpressionSyntax && m.GetTypeInfo(e, ct).Type?.SpecialType == SpecialType.System_String;
            }

            static bool HasLoneSurrogate(String s)
            {
                for (var i = 0; i < s.Length; ++i)
                {
                    if (Char.IsHighSurrogate(s[i]) && i + 1 < s.Length && Char.IsLowSurrogate(s[i + 1]))
                        ++i;
                    else if (Char.IsSurrogate(s[i]))
                        return true;
                }
                return false;
            }

            #endregion//Assignments

            #region Members

            void Check(SymbolAnalysisContext c, Member m)
            {
                var at = m.Attrs;
                if (at.All.Count == 0)
                    return;
                void Report(DiagnosticDescriptor d, AttributeData a, String text) => c.ReportDiagnostic(Diagnostic.Create(d, LocationOf(a, m.Symbol), text));
                void Wrong(String name, String wants)
                    => Report(WrongType, at[name], String.Concat("[", name, "] has no effect on ", Of(m), ": it is for ", wants, ", not for ", TypeName(m), StoredAs(m)));

                // ignored members
                if (at.Has("DbIgnore"))
                {
                    foreach (var a in at.All)
                        if (a.Key != "DbIgnore" && !NotColumnAttributes.Contains(a.Key))
                            Report(Conflict, a.Value, String.Concat("[", a.Key, "] has no effect on ", Of(m), ": the member is [DbIgnore]"));
                    return;
                }
                var k = m.Kind;
                var known = k != Kind.Unknown && k != Kind.Custom;

                // facets on the wrong type
                if (known)
                {
                    if (at.Has("DbPrecision") && k != Kind.Decimal && k != Kind.DateTime && k != Kind.Time)
                        Wrong("DbPrecision", "decimal, DateTime, DateTimeOffset and TimeOnly members" + (k == Kind.String || k == Kind.Text ? " (text has [DbLength])" : ""));
                    if (at.Has("DbLength") && k != Kind.String && k != Kind.Text && k != Kind.Binary && k != Kind.Blob)
                        Wrong("DbLength", "String and byte[] members" + (k == Kind.Decimal ? " (decimals have [DbPrecision])" : ""));
                    if (at.Has("DbText") && k != Kind.String && k != Kind.Text)
                        Wrong("DbText", "text members");
                }
                if (k == Kind.Custom && !at.Has("DbConverter"))
                    foreach (var name in new[] { "DbPrecision", "DbLength", "DbText" })
                        if (at.Has(name))
                            Report(Conflict, at[name], String.Concat("[", name, "] has no effect on ", Of(m), ": [DbType(\"...\")] is the complete column type"));
                if (!at.Has("DbConverter"))
                {
                    if (at.Has("DbEnum") && m.Type.TypeKind != TypeKind.Enum)
                        Wrong("DbEnum", "enum members");
                    else if (at.Has("DbEnum") && (at.Has("DbJson") || at.Has("DbBlob")))
                        Report(Conflict, at["DbEnum"], String.Concat("[DbEnum] has no effect on ", Of(m), ": the member is stored as a document"));
                    if (at.Has("DbGuid") && !Same(m.Type, Guid))
                        Wrong("DbGuid", "Guid members");
                }
                if (at.Has("DbAutoIncrement") && (!IsInteger(m.Type) || at.Has("DbConverter")))
                    Report(WrongType, at["DbAutoIncrement"], String.Concat("[DbAutoIncrement] on ", Of(m), ": an identity must be an integer, not ", TypeName(m)));
                if (at.Has("DbVersion") && !IsInteger(m.Type))
                    Report(WrongType, at["DbVersion"], String.Concat("[DbVersion] on ", Of(m), ": a version is an integer that every update increments, not ", TypeName(m)));
                if (at.Has("DbVersion") && m.NullableValue)
                    Report(WrongType, at["DbVersion"], String.Concat("[DbVersion] on ", Of(m), ": a version can't be NULL (NULL + 1 is NULL), use ", m.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                if (at.Has("DbJson") && m.Type.SpecialType != SpecialType.System_String && Named(at["DbJson"], "Raw") is bool raw && raw)
                    Report(WrongType, at["DbJson"], String.Concat("[DbJson(Raw = true)] on ", Of(m), ": only a String can hold a raw document, not ", TypeName(m)));
                if (at.Has("DbBinary") && !IsBinary(m.Type) && m.Type.SpecialType != SpecialType.System_String && ClrKind(m.Type) != Kind.Unknown)
                    Wrong("DbBinary", "byte[], Memory<byte>, ReadOnlyMemory<byte> and String members (objects have [DbBlob] and [DbJson])");

                // values
                CheckLength(m, at["DbLength"], Report);
                CheckPrecision(m, at["DbPrecision"], k, Report);
                CheckText(m, at["DbText"], Report);
                CheckDefault(m, k, Report);
                CheckMerge(m, k, Report);
                var ji = at["DbJsonIndex"];
                if (ji != null)
                {
                    if (Named(ji, "Length") is int jl && (jl < 1 || jl > 512))
                        Report(BadValue, ji, String.Concat("[DbJsonIndex] on ", Of(m), ": Length ", jl.ToString(CultureInfo.InvariantCulture), " must be 1 .. 512"));
                    if (Named(ji, "Index") as bool? != false && ClrKind(m.Type) == Kind.None && !IsStringList(m.Type))
                        Report(WrongType, ji, String.Concat("[DbJsonIndex] on ", Of(m), ": it is for scalar members and lists of strings, not for ", TypeName(m)));
                    if (m.Attrs.Has("DbJson") || m.Attrs.Has("DbKey"))
                        Report(Conflict, ji, String.Concat("[DbJsonIndex] has no effect on ", Of(m), ": it belongs on the members of the document type, not on the column"));
                }

                // contradictions
                void Both(String a, String b, String why)
                {
                    if (at.Has(a) && at.Has(b))
                        Report(Conflict, at[b], String.Concat("[", a, "] and [", b, "] on ", Of(m), ": ", why));
                }
                Both("DbJson", "DbBlob", "the member is stored as one of them");
                Both("DbJson", "DbBinary", "the member is stored as one of them");
                Both("DbBinary", "DbBlob", "[DbBlob] has the properties of [DbBinary]");
                Both("DbAutoIncrement", "DbDefault", "the server generates the value");
                Both("DbAutoIncrement", "DbDefaultValue", "the server generates the value");
                Both("DbAutoIncrement", "DbVersion", "an identity never changes");
                Both("DbComputed", "DbAutoIncrement", "a computed column is never written");
                Both("DbComputed", "DbVersion", "a computed column is never written");
                Both("DbComputed", "DbMerge", "a computed column is never written");
                Both("DbComputed", "DbDefault", "a computed column is never written");
                Both("DbComputed", "DbDefaultValue", "a computed column is never written");
                Both("DbKey", "DbMerge", "key columns are never updated");
                Both("DbKey", "DbVersion", "key columns are never updated");
                Both("DbDefault", "DbDefaultValue", "a column has one default");
                // [DbRoundtrip] chooses the storage itself (DbRoundtrip.Conflict in the core)
                foreach (var other in new[] { "DbPrecision", "DbType", "DbConverter", "DbJson", "DbBlob", "DbBinary" })
                    Both(other, "DbRoundtrip", "both state how the value is stored, use one");
                Both("DbComputed", "DbRoundtrip", "the server computes the value in its own type");
                if (at.Has("DbRoundtrip") && !NeedsRoundtrip(m))
                    Report(RoundtripNotNeeded, at["DbRoundtrip"], String.Concat("[DbRoundtrip] changes nothing on ", Of(m), ": every ", TypeName(m), " value round trips on every server already",
                        " (it is for decimal, DateTime, DateTimeOffset, TimeOnly, char and float)"));
                var nul = at["DbNull"];
                var forcesNull = nul != null && !(nul.ConstructorArguments.Length > 0 && nul.ConstructorArguments[0].Value is bool nb && !nb);
                if (forcesNull && at.Has("DbNotNull"))
                    Report(Conflict, nul, String.Concat("[DbNull] and [DbNotNull] on ", Of(m), " contradict each other"));
                if (forcesNull && at.Has("DbKey"))
                    Report(Conflict, nul, String.Concat("[DbNull] has no effect on ", Of(m), ": key columns are NOT NULL"));
                else if (forcesNull && m.Type.IsValueType && !m.NullableValue && !at.Has("DbConverter"))
                    Report(Conflict, nul, String.Concat("[DbNull] on ", Of(m), ": ", TypeName(m), " can't hold NULL (a NULL would be read as the default value), use ", TypeName(m), "?"));
                if (at.Has("DbKey") && m.NullableValue)
                    Report(Conflict, at["DbKey"], String.Concat("[DbKey] on ", Of(m), ": key columns are NOT NULL, use ", m.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), " instead of ", TypeName(m)));
            }

            static String StoredAs(Member m)
            {
                if (m.Attrs.Has("DbJson"))
                    return " (stored as JSON)";
                if (m.Attrs.Has("DbBlob"))
                    return " (stored as a blob)";
                return "";
            }

            bool IsStringList(ITypeSymbol t)
            {
                if (t is IArrayTypeSymbol a)
                    return a.ElementType.SpecialType == SpecialType.System_String;
                foreach (var i in t.AllInterfaces.Concat(t is INamedTypeSymbol n ? new[] { n } : new INamedTypeSymbol[0]))
                    if (i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T && i.TypeArguments[0].SpecialType == SpecialType.System_String)
                        return true;
                return false;
            }

            static void CheckLength(Member m, AttributeData a, Action<DiagnosticDescriptor, AttributeData, String> report)
            {
                if (a == null || !(IntArg(a, 0) is int len))
                    return;
                if (len <= 0)
                    report(BadValue, a, String.Concat("[DbLength] on ", Of(m), ": the length must be at least 1 (int.MaxValue = unbounded)"));
                if (a.ConstructorArguments.Length > 1 && a.ConstructorArguments[1].Value is bool f && f)
                {
                    if (len == int.MaxValue)
                        report(BadValue, a, String.Concat("[DbLength] on ", Of(m), ": an unbounded column can't have a fixed length"));
                    else if (IsOpaque(m))
                        report(BadValue, a, String.Concat("[DbLength] on ", Of(m), ": compressed / serialized bytes have no fixed length, add [DbBinary(Compressor = null)] for binary data of a fixed length"));
                }
            }

            static void CheckPrecision(Member m, AttributeData a, Kind k, Action<DiagnosticDescriptor, AttributeData, String> report)
            {
                if (a == null || !(IntArg(a, 0) is int p) || !(IntArg(a, 1) is int s))
                    return;
                if (k == Kind.Decimal)
                {
                    if (p < 1 || p > 38)
                        report(BadValue, a, String.Concat("[DbPrecision] on ", Of(m), ": the precision must be 1 .. 38 digits (the limit of SQL Server), not ", p.ToString(CultureInfo.InvariantCulture)));
                    else if (s < 0 || s > p)
                        report(BadValue, a, String.Concat("[DbPrecision] on ", Of(m), ": the scale must be 0 .. ", p.ToString(CultureInfo.InvariantCulture), " (the precision), not ", s.ToString(CultureInfo.InvariantCulture)));
                    else if (s > 28)
                        report(BadValue, a, String.Concat("[DbPrecision] on ", Of(m), ": a C# decimal has at most 28 decimals, not ", s.ToString(CultureInfo.InvariantCulture)));
                }
                else if (k == Kind.DateTime || k == Kind.Time)
                {
                    if (p < 0 || p > 6)
                        report(BadValue, a, String.Concat("[DbPrecision] on ", Of(m), ": the fractional seconds must be 0 .. 6 digits (microseconds), not ", p.ToString(CultureInfo.InvariantCulture)));
                    if (s != 0)
                        report(BadValue, a, String.Concat("[DbPrecision] on ", Of(m), ": a date / time has no scale, use [DbPrecision(", p.ToString(CultureInfo.InvariantCulture), ")]"));
                }
            }

            static void CheckText(Member m, AttributeData a, Action<DiagnosticDescriptor, AttributeData, String> report)
            {
                if (a == null || !(IntEnum(a) is int o))
                    return;
                // DbTextOptions: CaseSensitive = 2, CaseInsensitive = 4
                if ((o & 6) == 6)
                    report(BadValue, a, String.Concat("[DbText] on ", Of(m), ": CaseSensitive and CaseInsensitive contradict each other"));
            }

            static int? IntEnum(AttributeData a)
                => a.ConstructorArguments.Length > 0 && a.ConstructorArguments[0].Kind == TypedConstantKind.Enum && a.ConstructorArguments[0].Value is int i ? i : (int?)null;

            static void CheckDefault(Member m, Kind k, Action<DiagnosticDescriptor, AttributeData, String> report)
            {
                if (k == Kind.Unknown || k == Kind.Custom)
                    return;
                foreach (var kv in m.Attrs.All)
                {
                    if (kv.Key != "DbDefault" || kv.Value.ConstructorArguments.Length != 1)
                        continue;
                    var kind = EnumArg(kv.Value, 0);
                    if (kind == "Now" && k != Kind.DateTime && k != Kind.Date && k != Kind.Time)
                        report(WrongType, kv.Value, String.Concat("[DbDefault(DbDefaultKind.Now)] on ", Of(m), ": it is for DateTime members, not for ", TypeName(m)));
                    else if (kind == "NewGuid" && k != Kind.Guid)
                        report(WrongType, kv.Value, String.Concat("[DbDefault(DbDefaultKind.NewGuid)] on ", Of(m), ": it is for Guid members, not for ", TypeName(m)));
                    else if (kind == "Empty" && (k == Kind.DateTime || k == Kind.Date || k == Kind.Time))
                        report(WrongType, kv.Value, String.Concat("[DbDefault(DbDefaultKind.Empty)] on ", Of(m), ": dates have no empty value, use ", TypeName(m), "? or DbDefaultKind.Now"));
                }
                var dv = m.Attrs["DbDefaultValue"];
                if (dv == null || dv.ConstructorArguments.Length != 1 || dv.ConstructorArguments[0].IsNull)
                    return;
                var arg = dv.ConstructorArguments[0];
                var isText = arg.Type?.SpecialType == SpecialType.System_String || arg.Type?.SpecialType == SpecialType.System_Char;
                var isBool = arg.Type?.SpecialType == SpecialType.System_Boolean;
                var isNumber = !isText && !isBool;
                String wants = null;
                switch (k)
                {
                    case Kind.Bool:
                        wants = isBool ? null : "true / false";
                        break;
                    case Kind.Integer:
                        wants = isNumber && arg.Type?.SpecialType != SpecialType.System_Double && arg.Type?.SpecialType != SpecialType.System_Single ? null : m.Type.TypeKind == TypeKind.Enum ? "a value of the enum (it is stored as an integer)" : "an integer";
                        break;
                    case Kind.Float:
                    case Kind.Decimal:
                        // a decimal isn't a legal attribute argument: text is the only exact way to write one
                        wants = isNumber || k == Kind.Decimal && isText ? null : "a number";
                        break;
                    case Kind.String:
                    case Kind.Text:
                        wants = isText ? null : m.Type.TypeKind == TypeKind.Enum ? "the name of the value (the enum is stored as text)" : "a text";
                        break;
                    case Kind.Guid:
                    case Kind.DateTime:
                    case Kind.Date:
                    case Kind.Time:
                        wants = isText ? null : "a text";
                        break;
                }
                if (wants != null)
                    report(WrongType, dv, String.Concat("[DbDefaultValue] on ", Of(m), ": the default of a ", TypeName(m), " column must be ", wants));
                else if (isText && k == Kind.String && arg.Value is String text && text.Length > (IntArg(m.Attrs["DbLength"], 0) ?? 255))
                    report(BadValue, dv, String.Concat("[DbDefaultValue] on ", Of(m), ": the text is longer than the column"));
            }

            static void CheckMerge(Member m, Kind k, Action<DiagnosticDescriptor, AttributeData, String> report)
            {
                var a = m.Attrs["DbMerge"];
                if (a == null)
                    return;
                var op = EnumArg(a, 0);
                if (op == null)
                    return;
                var compare = StringArg(a, 1);
                var compares = op.StartsWith("AddSame", StringComparison.Ordinal) || op.StartsWith("SetIf", StringComparison.Ordinal);
                if (compares && String.IsNullOrEmpty(compare))
                    report(BadValue, a, String.Concat("[DbMerge] on ", Of(m), ": ", op, " needs the member to compare, ex: [DbMerge(DbMergeOp.", op, ", nameof(...))]"));
                if (!compares && !String.IsNullOrEmpty(compare))
                    report(BadValue, a, String.Concat("[DbMerge] on ", Of(m), ": ", op, " compares no member, remove \"", compare, "\""));
                if (k == Kind.Unknown || k == Kind.Custom)
                    return;
                if ((op == "Add" || op == "Sub" || op.StartsWith("AddSame", StringComparison.Ordinal)) && (k != Kind.Integer && k != Kind.Float && k != Kind.Decimal && k != Kind.TimeSpan || m.Type.TypeKind == TypeKind.Enum))
                    report(WrongType, a, String.Concat("[DbMerge(DbMergeOp.", op, ")] on ", Of(m), ": it is for numbers, not for ", TypeName(m)));
                if ((op == "Min" || op == "Max") && (k == Kind.Json || k == Kind.Blob || k == Kind.Binary || k == Kind.Bool))
                    report(WrongType, a, String.Concat("[DbMerge(DbMergeOp.", op, ")] on ", Of(m), ": ", TypeName(m), " has no smaller / larger value"));
            }

            #endregion//Members

            #region Table

            void CheckTable(SymbolAnalysisContext c, INamedTypeSymbol t, Attrs typeAttrs, List<Member> own, List<Member> all)
            {
                void Report(DiagnosticDescriptor d, Location loc, String text) => c.ReportDiagnostic(Diagnostic.Create(d, loc, text));

                Member Find(String name)
                {
                    foreach (var m in all)
                        if (m.Mapped && String.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
                            return m;
                    foreach (var m in all)
                        if (m.Mapped && m.Column != null && String.Equals(m.Column, name, StringComparison.OrdinalIgnoreCase))
                            return m;
                    return null;
                }

                // "-Name", "Name(16)" -> Name
                String Plain(String s)
                {
                    s = s.Trim();
                    if (s.StartsWith("-", StringComparison.Ordinal))
                        s = s.Substring(1);
                    var p = s.IndexOf('(');
                    return p > 0 && s.EndsWith(")", StringComparison.Ordinal) ? s.Substring(0, p) : s;
                }

                Member Need(AttributeData a, String attribute, String name)
                {
                    var plain = Plain(name);
                    var m = Find(plain);
                    if (m == null)
                    {
                        var hidden = all.FirstOrDefault(x => String.Equals(x.Name, plain, StringComparison.OrdinalIgnoreCase));
                        Report(UnknownMember, LocationOf(a, t), String.Concat("[", attribute, "] on ", t.Name, ": \"", plain, "\" is ", hidden == null ? "not a member of the type" : hidden.Attrs.Has("DbIgnore") ? "[DbIgnore]" : "not mapped (not public, or read only without a constructor parameter)"));
                    }
                    else if (plain == name && Literal(a, name) is Location loc)
                        Report(UseNameOf, loc, String.Concat("Use nameof(", m.Name, ") instead of \"", name, "\": a rename of the member keeps working"));
                    return m;
                }

                // unmapped types and default decimals
                foreach (var m in own)
                {
                    if (!m.Mapped)
                        continue;
                    var loc0 = m.Symbol.Locations.FirstOrDefault();
                    if (m.Kind == Kind.None && !m.Attrs.Has("DbBinary"))
                        Report(NotMapped, loc0, String.Concat(Of(m), " is not a column (", TypeName(m), "): ", Instead(m.Type)));
                    var targets = loc0?.SourceTree == null ? 0 : DbSupportAnalyzer.TargetsOf(Options, loc0.SourceTree);
                    if (targets != 0)
                        RoundTrip(m, targets, (d, text) => Report(d, loc0, text));
                    if (targets != 0 && m.Kind == Kind.Decimal && m.Type.SpecialType == SpecialType.System_Decimal && !m.Attrs.Has("DbPrecision") && !m.Attrs.Has("DbType") && !m.Attrs.Has("DbRoundtrip"))
                        Report(DefaultDecimal, m.Symbol.Locations.FirstOrDefault(), String.Concat(Of(m), " is stored as DECIMAL(19, 4): values are rounded to 4 decimals, more than 15 digits before the decimal point throw",
                            (targets & DbSupportAnalyzer.Sqlite) != 0 ? " (SQLite: a REAL, more than 15 significant digits in all throw)" : "", ", state the precision with [DbPrecision(digits, decimals)], or [DbRoundtrip] for every decimal"));
                }

                // key
                var keys = all.Where(m => m.Mapped && m.Attrs.Has("DbKey")).ToList();
                if (keys.Count == 0)
                    keys = all.Where(m => m.Mapped && String.Equals(m.Name, "Id", StringComparison.OrdinalIgnoreCase)).Take(1).ToList();
                var identities = all.Where(m => m.Mapped && m.Attrs.Has("DbAutoIncrement")).ToList();
                if (identities.Count > 1 && own.Any(m => m.Attrs.Has("DbAutoIncrement")))
                    Report(TableRule, LocationOf(identities[1].Attrs["DbAutoIncrement"], t), String.Concat(t.Name, ": only one member can be [DbAutoIncrement], found ", String.Join(" and ", identities.Select(x => x.Name))));
                var versions = all.Where(m => m.Mapped && m.Attrs.Has("DbVersion")).ToList();
                if (versions.Count > 1 && own.Any(m => m.Attrs.Has("DbVersion")))
                    Report(TableRule, LocationOf(versions[1].Attrs["DbVersion"], t), String.Concat(t.Name, ": only one member can be [DbVersion], found ", String.Join(" and ", versions.Select(x => x.Name))));
                // SQLite: an identity is the rowid, the only primary key column (INTEGER PRIMARY KEY AUTOINCREMENT)
                if (identities.Count == 1 && own.Contains(identities[0]) && (keys.Count != 1 || keys[0] != identities[0]))
                {
                    var iloc = LocationOf(identities[0].Attrs["DbAutoIncrement"], t);
                    if (iloc?.SourceTree != null && (DbSupportAnalyzer.TargetsOf(Options, iloc.SourceTree) & DbSupportAnalyzer.Sqlite) != 0)
                        Report(TargetTable, iloc, String.Concat(t.Name, ": the [DbAutoIncrement] member ", identities[0].Name, " must be the only primary key column on SQLite (an INTEGER PRIMARY KEY), the table is a definition error there"));
                }
                var ownKeys = keys.Where(k => own.Contains(k)).ToList();
                foreach (var k in ownKeys)
                    KeyMember(k, k.Attrs["DbKey"], "the primary key", true);
                if (ownKeys.Count > 0)
                    Bytes(keys, "The primary key", LocationOf(keys[0].Attrs["DbKey"], keys[0].Symbol), true);

                // indices: name -> unique, members
                var unique = new List<KeyValuePair<String, List<Member>>>();
                var groups = new Dictionary<String, List<Member>>(StringComparer.OrdinalIgnoreCase);
                var groupUnique = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
                var groupLoc = new Dictionary<String, Location>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in typeAttrs.All)
                {
                    var a = kv.Value;
                    switch (kv.Key)
                    {
                        case "DbIndex":
                        case "DbUnique":
                        case "DbFullText":
                            {
                                var names = Strings(a, null);
                                if (names.Count == 0)
                                {
                                    Report(BadValue, LocationOf(a, t), String.Concat("[", kv.Key, "] on ", t.Name, " names no members and is ignored, ex: [", kv.Key, "(\"name\", nameof(...))]"));
                                    break;
                                }
                                var ms = new List<Member>();
                                foreach (var n in names)
                                    if (Need(a, kv.Key, n) is Member m)
                                        ms.Add(m);
                                foreach (var n in Strings(a, "Include"))
                                    Need(a, kv.Key, n);
                                var what = String.Concat("the index ", StringArg(a, 0) ?? "");
                                if (kv.Key == "DbFullText")
                                {
                                    foreach (var m in ms)
                                        FullText(m, a);
                                    FullTextText(ms, LocationOf(a, t));
                                    break;
                                }
                                var isUnique = kv.Key == "DbUnique" || Named(a, "Unique") as bool? == true;
                                if (isUnique)
                                    unique.Add(new KeyValuePair<String, List<Member>>(StringArg(a, 0), ms));
                                foreach (var m in ms)
                                    KeyMember(m, a, what, isUnique, names.Any(n => n.IndexOf('(') > 0));
                                Bytes(ms, String.Concat("The index ", StringArg(a, 0)), LocationOf(a, t), false);
                                break;
                            }
                        case "DbUpsertTarget":
                            foreach (var n in Strings(a, null))
                                Need(a, kv.Key, n);
                            break;
                    }
                }
                foreach (var m in all)
                    foreach (var kv in m.Attrs.All)
                    {
                        var mine = own.Contains(m);
                        if (kv.Key == "DbMerge" && mine && StringArg(kv.Value, 1) is String cmp && cmp.Length > 0)
                            Need(kv.Value, "DbMerge", cmp);
                        if (kv.Key != "DbIndex" && kv.Key != "DbUnique" && kv.Key != "DbFullText")
                            continue;
                        if (mine && Strings(kv.Value, null).Count > 0)
                            Report(Conflict, LocationOf(kv.Value, m.Symbol), String.Concat("[", kv.Key, "] on the member ", Of(m), ": the member list is ignored, move the attribute to the type (or name the index on each member)"));
                        if (kv.Key == "DbFullText")
                        {
                            if (mine)
                            {
                                FullText(m, kv.Value);
                                // the members of one index (the same name)
                                var group = all.Where(x => x.Attrs.All.Any(y => y.Key == "DbFullText" && Strings(y.Value, null).Count == 0 && StringArg(y.Value, 0) == StringArg(kv.Value, 0))).ToList();
                                if (group.Count > 0 && group[0] == m)
                                    FullTextText(group, LocationOf(kv.Value, m.Symbol));
                            }
                            continue;
                        }
                        if (mine)
                            foreach (var n in Strings(kv.Value, "Include"))
                                Need(kv.Value, kv.Key, n);
                        var isUnique = kv.Key == "DbUnique" || Named(kv.Value, "Unique") as bool? == true;
                        if (mine)
                            KeyMember(m, kv.Value, "an index", isUnique);
                        var name = Named(kv.Value, "Name") as String ?? StringArg(kv.Value, 0) ?? String.Concat("\0", m.Name, isUnique ? "u" : "");
                        if (!groups.TryGetValue(name, out var g))
                        {
                            groups[name] = g = new List<Member>();
                            groupLoc[name] = LocationOf(kv.Value, m.Symbol);
                        }
                        g.Add(m);
                        if (isUnique)
                            groupUnique.Add(name);
                    }
                foreach (var g in groups)
                {
                    if (groupUnique.Contains(g.Key))
                        unique.Add(g);
                    if (g.Value.Any(m => own.Contains(m)))
                        Bytes(g.Value, g.Key[0] == '\0' ? String.Concat("The index on ", g.Value[0].Name) : String.Concat("The index ", g.Key), groupLoc[g.Key], false);
                }

                // partitioning
                var part = typeAttrs["DbPartitionByTime"];
                if (part != null)
                {
                    var pm = StringArg(part, 0) is String pn ? Need(part, "DbPartitionByTime", pn) : null;
                    if (pm != null)
                    {
                        if (pm.Kind != Kind.DateTime && pm.Kind != Kind.Date && pm.Kind != Kind.Unknown)
                            Report(TableRule, LocationOf(part, t), String.Concat(t.Name, ": time partitioning needs a DateTime / DateOnly member, ", pm.Name, " is ", TypeName(pm)));
                        if (keys.Count > 0 && !keys.Contains(pm))
                            Report(TableRule, LocationOf(part, t), String.Concat(t.Name, ": the partition member ", pm.Name, " must be part of the primary key, add [DbKey(", keys.Count.ToString(CultureInfo.InvariantCulture), ")] to it"));
                        foreach (var u in unique)
                            if (!u.Value.Contains(pm))
                                Report(TableRule, LocationOf(part, t), String.Concat(t.Name, ": the unique index ", u.Key != null && u.Key.Length > 0 && u.Key[0] != '\0' ? u.Key : "on " + u.Value.FirstOrDefault()?.Name, " must contain the partition member ", pm.Name));
                    }
                    foreach (var n in new[] { "Ahead", "Keep" })
                        if (Named(part, n) is int v && v < 0)
                            Report(BadValue, LocationOf(part, t), String.Concat("[DbPartitionByTime] on ", t.Name, ": ", n, " can't be negative"));
                }
                var keyPart = typeAttrs["DbPartitionByKey"];
                if (keyPart != null)
                {
                    // no members = the primary key
                    var kNames = Strings(keyPart, null);
                    var kms = new List<Member>();
                    foreach (var n in kNames)
                        if (Need(keyPart, "DbPartitionByKey", n) is Member km)
                            kms.Add(km);
                    if (kNames.Count == 0)
                        kms.AddRange(keys);
                    foreach (var km in kms)
                    {
                        if (keys.Count > 0 && !keys.Contains(km))
                            Report(TableRule, LocationOf(keyPart, t), String.Concat(t.Name, ": the key partition member ", km.Name, " must be part of the primary key, add [DbKey(", keys.Count.ToString(CultureInfo.InvariantCulture), ")] to it"));
                        foreach (var u in unique)
                            if (!u.Value.Contains(km))
                                Report(TableRule, LocationOf(keyPart, t), String.Concat(t.Name, ": the unique index ", u.Key != null && u.Key.Length > 0 && u.Key[0] != '\0' ? u.Key : "on " + u.Value.FirstOrDefault()?.Name, " must contain the key partition member ", km.Name));
                    }
                    if (Named(keyPart, "Count") is int kc && kc < 0)
                        Report(BadValue, LocationOf(keyPart, t), String.Concat("[DbPartitionByKey] on ", t.Name, ": Count can't be negative"));
                }

                void FullText(Member m, AttributeData a)
                {
                    if (m.Kind != Kind.String && m.Kind != Kind.Text && m.Kind != Kind.Unknown && m.Kind != Kind.Custom)
                        Report(WrongType, LocationOf(a, t), String.Concat("[DbFullText] on ", t.Name, ": ", m.Name, " is ", TypeName(m), ", a full text index is for text members"));
                }

                void FullTextText(List<Member> ms, Location loc)
                {
                    if (loc?.SourceTree == null || (DbSupportAnalyzer.TargetsOf(Options, loc.SourceTree) & (DbSupportAnalyzer.MySql | DbSupportAnalyzer.MariaDb)) == 0)
                        return;
                    var texts = ms.Where(m => m.Kind == Kind.String || m.Kind == Kind.Text).ToList();
                    // DbTextOptions: Ascii = 1, CaseInsensitive = 4
                    int Text(Member m) => m.Attrs["DbText"] is AttributeData ta && IntEnum(ta) is int o ? o & 5 : 0;
                    if (texts.Count == 0)
                        return;
                    if (texts.Select(Text).Distinct().Count() > 1)
                        Report(FullTextMixed, loc, String.Concat("[DbFullText] on ", t.Name, ": the columns ", String.Join(", ", texts.Select(m => m.Name)), " must have the same [DbText] options, MySQL refuses the index otherwise"));
                    else if ((Text(texts[0]) & 4) == 0)
                        Report(FullTextCase, loc, String.Concat("[DbFullText] on ", t.Name, ": a search is case sensitive on MySQL (and case insensitive on PostgreSQL / SQL Server), add [DbText(DbTextOptions.CaseInsensitive)] to ", String.Join(", ", texts.Select(m => m.Name))));
                }

                void KeyMember(Member m, AttributeData a, String what, bool identifies, bool prefix = false)
                {
                    var loc = LocationOf(a, m.Symbol);
                    if (m.Kind == Kind.Json)
                        Report(WrongType, loc, String.Concat(Of(m), " can't be part of ", what, ": it is stored as JSON (paths are indexed with [DbJsonIndex])"));
                    else if (IsOpaque(m))
                        Report(WrongType, loc, String.Concat(Of(m), " can't be part of ", what, ": it is stored compressed / serialized", IsBinary(m.Type) ? ", add [DbBinary(Compressor = null)]" : ""));
                    else if (m.Kind == Kind.Blob)
                        Report(WrongType, loc, String.Concat(Of(m), " can't be part of ", what, ": it is an unbounded binary column, add [DbLength(n)]"));
                    else if (m.Kind == Kind.Text && !prefix)
                        Report(WrongType, loc, String.Concat(Of(m), " can't be part of ", what, ": it is an unbounded text column, add [DbLength(n)] (or use [DbFullText])"));
                    else if (m.Kind == Kind.Float && identifies)
                        Report(FloatKey, loc, String.Concat(Of(m), " is ", TypeName(m), ": equality of floating point numbers isn't reliable, don't use it in ", what));
                }

                void Bytes(List<Member> ms, String what, Location loc, bool primary)
                {
                    var bytes = 0;
                    foreach (var m in ms)
                        switch (m.Kind)
                        {
                            case Kind.String:
                                {
                                    var chars = m.Type.SpecialType == SpecialType.System_Char ? 1 : IntArg(m.Attrs["DbLength"], 0) ?? 255;
                                    if (chars <= 0 || chars > 100000)
                                        return;
                                    var ascii = m.Attrs["DbText"] is AttributeData ta && IntEnum(ta) is int o && (o & 1) != 0;
                                    bytes += ascii ? chars : 4 * chars;
                                    break;
                                }
                            case Kind.Binary:
                                bytes += Math.Min(IntArg(m.Attrs["DbLength"], 0) ?? 0, 100000);
                                break;
                            case Kind.Decimal:
                            case Kind.Guid:
                                bytes += 17;
                                break;
                            default:
                                bytes += 8;
                                break;
                        }
                    if (loc == null || loc.SourceTree == null)
                        return;
                    var targets = DbSupportAnalyzer.TargetsOf(Options, loc.SourceTree);
                    var limits = new List<String>();
                    var ms0 = primary ? 900 : 1700;
                    if ((targets & DbSupportAnalyzer.MsSql) != 0 && bytes > ms0)
                        limits.Add(String.Concat("SQL Server ", ms0.ToString(CultureInfo.InvariantCulture)));
                    if ((targets & (DbSupportAnalyzer.MySql | DbSupportAnalyzer.MariaDb)) != 0 && bytes > 3072)
                        limits.Add((targets & DbSupportAnalyzer.MySql) != 0 ? ((targets & DbSupportAnalyzer.MariaDb) != 0 ? "MySQL / MariaDB 3072" : "MySQL 3072") : "MariaDB 3072");
                    if (limits.Count > 0)
                        Report(KeyLength, loc, String.Concat(what, " of ", t.Name, " can be ", bytes.ToString(CultureInfo.InvariantCulture), " bytes long (4 bytes per character), the limit is ", String.Join(", ", limits),
                            ": use a shorter [DbLength], or [DbText(DbTextOptions.Ascii)] (1 byte per character)"));
                }
            }

            /// <summary>
            /// What to use for a type without a column type
            /// </summary>
            static String Instead(ITypeSymbol t)
            {
                switch (t.Name)
                {
                    case "Half": return "use float, or [DbJson]";
                    case "Int128":
                    case "UInt128":
                    case "BigInteger": return "use decimal with [DbPrecision(38, 0)], String or byte[]";
                    case "IntPtr":
                    case "UIntPtr": return "use long";
                    case "Rune": return "use String with [DbLength(1)] or int";
                    case "Uri":
                    case "Version": return "use String (or [DbConverter])";
                }
                if (t is IArrayTypeSymbol a && a.ElementType.SpecialType == SpecialType.System_Char)
                    return "use String";
                if (t.Name == "ArraySegment")
                    return "use ReadOnlyMemory<byte> or byte[]";
                return "add [DbJson] (queryable), [DbBlob] (opaque), [DbConverter] or [DbIgnore]";
            }

            /// <summary>
            /// The values that don't survive a round trip (measured, _docs/11_Types.md): by the CLR type, not for members with their own storage
            /// </summary>
            /// <summary>
            /// The default storage of the type loses values on some server: [DbRoundtrip] changes it (DbRoundtrip.Needs in the core)
            /// </summary>
            bool NeedsRoundtrip(Member m)
            {
                var t = m.Type;
                return t.SpecialType is SpecialType.System_Decimal or SpecialType.System_DateTime or SpecialType.System_Char or SpecialType.System_Single
                    || Same(t, DateTimeOffset) || Same(t, TimeOnly);
            }

            void RoundTrip(Member m, int targets, Action<DiagnosticDescriptor, String> report)
            {
                var at = m.Attrs;
                if (at.Has("DbConverter") || at.Has("DbJson") || at.Has("DbBlob"))
                    return;
                var mysql = targets & (DbSupportAnalyzer.MySql | DbSupportAnalyzer.MariaDb);
                var on = (targets & DbSupportAnalyzer.MySql) == 0 ? "MariaDB" : (targets & DbSupportAnalyzer.MariaDb) == 0 ? "MySQL" : "MySQL, MariaDB";
                // [DbRoundtrip]: every value comes back (only the offset of a DateTimeOffset outside SQL Server)
                if (at.Has("DbRoundtrip"))
                {
                    if (Same(m.Type, DateTimeOffset) && (targets & ~DbSupportAnalyzer.MsSql) != 0)
                        report(LosesValue, String.Concat(Of(m), ": [DbRoundtrip] keeps the instant (Equals is true) but the offset only on SQL Server, it is read back as 0 elsewhere; store the offset in an extra column if it matters"));
                    return;
                }
                if (m.Type.SpecialType == SpecialType.System_Single && mysql != 0 && !at.Has("DbType"))
                    report(LosesValue, String.Concat(Of(m), ": a float can be read with only 6 digits on ", on, " (until the statement is prepared), use [DbRoundtrip] (DOUBLE: 8 bytes instead of 4) or double for exact values"));
                if (m.Type.SpecialType == SpecialType.System_Char && !at.Has("DbType"))
                    report(LoneSurrogate, String.Concat(Of(m), ": a char can't hold every character (emoji are two), half of a pair is stored as U+FFFD on MySQL / SQL Server and rejected on PostgreSQL, use [DbRoundtrip] (the UTF-16 code: every char) or String with [DbLength(1)]"));
                if (m.Type.SpecialType == SpecialType.System_String && at["DbLength"] is AttributeData fl && fl.ConstructorArguments.Length > 1 && fl.ConstructorArguments[1].Value is bool fixedLength && fixedLength && IntArg(fl, 0) is int fixedCount && fixedCount > 0 && fixedCount != int.MaxValue)
                    report(FixedText, String.Concat(Of(m), ": a fixed length text is padded with spaces (PostgreSQL, SQL Server) or loses its trailing spaces (MySQL), only for values that always have ",
                        fixedCount.ToString(CultureInfo.InvariantCulture), " characters (a hash)"));
                if (Same(m.Type, DateTimeOffset) && !at.Has("DbType"))
                    report(LosesValue, String.Concat(Of(m), ": the offset of a DateTimeOffset isn't stored (the instant is read back with offset 0), use DateTime, an extra column for the offset, or [DbRoundtrip] (SQL Server: datetimeoffset(7))"));
                var sql = targets & DbSupportAnalyzer.MsSql;
                var lite = targets & DbSupportAnalyzer.Sqlite;
                // values above long.MaxValue: SQL Server (an enum : ulong is a bigint) and SQLite (signed 64 bit integers, also ulong)
                var bigEnum = m.Type is INamedTypeSymbol e && e.TypeKind == TypeKind.Enum && e.EnumUnderlyingType?.SpecialType == SpecialType.System_UInt64 && m.Kind == Kind.Integer;
                var rejectOn = new List<String>();
                if (sql != 0 && bigEnum)
                    rejectOn.Add("SQL Server");
                if (lite != 0 && !at.Has("DbType") && (bigEnum || m.Type.SpecialType == SpecialType.System_UInt64))
                    rejectOn.Add("SQLite");
                if (rejectOn.Count > 0)
                    report(RejectsValue, String.Concat(Of(m), ": values above ", long.MaxValue.ToString(CultureInfo.InvariantCulture), " are rejected on ", String.Join(", ", rejectOn), " (signed 64 bit integers)"));
                if ((m.Type.SpecialType == SpecialType.System_DateTime || Same(m.Type, DateTimeOffset) || Same(m.Type, TimeOnly)) && !at.Has("DbType") && (targets & ~DbSupportAnalyzer.Sqlite) != 0)
                    report(Microseconds, String.Concat(Of(m), " is stored with ", (IntArg(at["DbPrecision"], 0) ?? 6).ToString(CultureInfo.InvariantCulture), " fractional digits (C# has 7; SQLite: exact ticks), use [DbRoundtrip] for exact values"));
            }

            /// <summary>
            /// The string literal of an attribute argument that is exactly this text (null = nameof or a constant)
            /// </summary>
            static Location Literal(AttributeData a, String text)
            {
                if (!(a.ApplicationSyntaxReference?.GetSyntax() is AttributeSyntax s) || s.ArgumentList == null)
                    return null;
                // the first text of an index is its name
                var name = a.AttributeClass?.Name;
                var skip = name == "DbIndexAttribute" || name == "DbUniqueAttribute" || name == "DbFullTextAttribute" ? 1 : 0;
                for (var i = 0; i < s.ArgumentList.Arguments.Count; ++i)
                {
                    var arg = s.ArgumentList.Arguments[i];
                    if (arg.NameEquals == null && i < skip)
                        continue;
                    foreach (var n in arg.Expression.DescendantNodesAndSelf())
                        if (n is LiteralExpressionSyntax l && l.IsKind(SyntaxKind.StringLiteralExpression) && l.Token.ValueText == text && (arg.NameEquals == null || arg.NameEquals.Name.Identifier.ValueText == "Include"))
                            return l.GetLocation();
                }
                return null;
            }

            #endregion//Table
        }
    }
}
