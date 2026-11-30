using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace SysWeaver.Db.Generators
{
    /// <summary>
    /// The [DbFunction] diagnostics (_docs/10_Functions.md)
    /// </summary>
    static class DbDiagnostics
    {
        const String Category = "SysWeaver.Db";

        static DiagnosticDescriptor Error(String id, String title, String message, params String[] tags)
            => new DiagnosticDescriptor(id, title, message, Category, DiagnosticSeverity.Error, true, customTags: tags);

        static DiagnosticDescriptor Warning(String id, String title, String message)
            => new DiagnosticDescriptor(id, title, message, Category, DiagnosticSeverity.Warning, true);

        public static readonly DiagnosticDescriptor NotStaticPartial = Error("SWDB1001",
            "[DbFunction] must be a static method of a static partial class",
            "[DbFunction] '{0}' must be a public or internal static method of a static partial class (every containing type partial): {1}");

        public static readonly DiagnosticDescriptor Statement = Error("SWDB1002",
            "A statement or expression that can't be translated",
            "{0} can't be translated in a [DbFunction] body{1}");

        public static readonly DiagnosticDescriptor Assignment = Error("SWDB1003",
            "A local must be assigned once, at its declaration",
            "{0}: a local is assigned once, at its declaration (no second assignment, compound assignment, ++ or --)");

        public static readonly DiagnosticDescriptor Member = Error("SWDB1004",
            "A String / DateTime member can't be translated",
            "'{0}' can't be translated in a [DbFunction] body: use {1}");

        public static readonly DiagnosticDescriptor Culture = Error("SWDB1005",
            "A culture sensitive or nondeterministic API",
            "'{0}' is culture sensitive or nondeterministic: {1}");

        public static readonly DiagnosticDescriptor State = Error("SWDB1006",
            "Static or instance state",
            "'{0}' is state (a non const field or property): pass it as an argument or make it const");

        public static readonly DiagnosticDescriptor Call = Error("SWDB1007",
            "A call that can't be translated",
            "'{0}' can't be called in a [DbFunction] body{1}");

        public static readonly DiagnosticDescriptor Recursion = Error("SWDB1008",
            "Recursion",
            "[DbFunction] '{0}' is recursive (it calls '{1}', which reaches '{0}' again): an inline expansion can't recurse",
            WellKnownDiagnosticTags.CompilationEnd);

        public static readonly DiagnosticDescriptor Parameter = Error("SWDB1009",
            "A ref / out / in / params parameter",
            "Parameter '{0}' of a [DbFunction] can't be ref, out, in or params");

        public static readonly DiagnosticDescriptor ControlFlow = Error("SWDB1010",
            "A code path without return, or control flow that can't become ?:",
            "{0}");

        public static readonly DiagnosticDescriptor Growth = Warning("SWDB1011",
            "The expansion grows a lot",
            "The inline expansion of '{0}' has about {1} nodes (the body has {2}): a large local used many times is written into the SQL at every use");

        public static readonly DiagnosticDescriptor NullableArgument = Warning("SWDB1012",
            "A nullable value passed to a non nullable parameter",
            "Argument '{0}' may be null but parameter '{1}' of '{2}' isn't nullable: on the server that row gives NULL (in C# the call throws); declare the parameter nullable");

        public static readonly DiagnosticDescriptor ResultInWhere = new DiagnosticDescriptor("SWDB1013",
            "A function result used in a Where",
            "The result of '{0}' is used in a Where: fine, but no index can be used for it",
            Category, DiagnosticSeverity.Info, true);

        // SWDB1014 (named / omitted optional arguments in a query expression) is documentation only: the compiler reports CS0853 / CS0854

        public static readonly DiagnosticDescriptor IntMultiply = Warning("SWDB1015",
            "int multiplication",
            "int multiplication '{0}': C# wraps at 32 bits, the servers compute in 64 bits (use long)");

        public static readonly DiagnosticDescriptor ExternBody = Error("SWDB1016",
            "An extern mapping must throw DbFunctionException.ServerOnly()",
            "The extern mapping '{0}' must have the body '=> throw DbFunctionException.ServerOnly()'");

        public static readonly DiagnosticDescriptor Constant = Error("SWDB1017",
            "An argument must be a constant",
            "{0} must be a constant (a literal or a const)");

        public static readonly DiagnosticDescriptor Divisor = Warning("SWDB1018",
            "A divisor that can be 0",
            "'{0}': the divisor can be 0 (NULL on the server, an exception or Infinity in C#): use Sql.SafeDivide or Sql.Mod");

        public static readonly DiagnosticDescriptor Generic = Error("SWDB1019",
            "Generic [DbFunction]",
            "[DbFunction] '{0}' can't be generic or be declared in a generic type");

        public static readonly DiagnosticDescriptor TooManyParameters = Error("SWDB1020",
            "Too many parameters",
            "[DbFunction] '{0}' has {1} parameters: at most 16 are supported");

        public static readonly DiagnosticDescriptor TextHole = Error("SWDB1021",
            "A non String value in a text",
            "'{0}' is a {1}, not a String: text holes and string concatenation take String values only, convert with Sql.ToText (no format specifiers or alignment)");

        public static readonly ImmutableArray<DiagnosticDescriptor> All = ImmutableArray.Create(
            NotStaticPartial, Statement, Assignment, Member, Culture, State, Call, Recursion, Parameter, ControlFlow, Growth, NullableArgument,
            ResultInWhere, IntMultiply, ExternBody, Constant, Divisor, Generic, TooManyParameters, TextHole);
    }
}
