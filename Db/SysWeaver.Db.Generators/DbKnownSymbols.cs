using System;
using Microsoft.CodeAnalysis;

namespace SysWeaver.Db.Generators
{
    /// <summary>
    /// The symbols the lowering and the analyzer compare against (null when the compilation doesn't have them)
    /// </summary>
    sealed class DbKnownSymbols
    {
        public const String FunctionAttributeName = "SysWeaver.Db.DbFunctionAttribute";
        public const String ExpansionAttributeName = "SysWeaver.Db.DbExpansionAttribute";

        public readonly Compilation Compilation;
        public readonly INamedTypeSymbol FunctionAttribute;
        public readonly INamedTypeSymbol ExpansionAttribute;
        public readonly INamedTypeSymbol FunctionException;
        public readonly INamedTypeSymbol Sql;
        public readonly INamedTypeSymbol Math;
        public readonly INamedTypeSymbol Expression1;
        public readonly INamedTypeSymbol DateOnly;
        public readonly INamedTypeSymbol TimeOnly;
        public readonly INamedTypeSymbol TimeSpan;
        public readonly INamedTypeSymbol DateTimeOffset;
        public readonly INamedTypeSymbol Guid;
        public readonly INamedTypeSymbol Random;
        public readonly INamedTypeSymbol Convert;
        public readonly INamedTypeSymbol CultureInfo;

        public DbKnownSymbols(Compilation c)
        {
            Compilation = c;
            FunctionAttribute = c.GetTypeByMetadataName(FunctionAttributeName);
            ExpansionAttribute = c.GetTypeByMetadataName(ExpansionAttributeName);
            FunctionException = c.GetTypeByMetadataName("SysWeaver.Db.DbFunctionException");
            Sql = c.GetTypeByMetadataName("SysWeaver.Db.Sql");
            Math = c.GetTypeByMetadataName("System.Math");
            Expression1 = c.GetTypeByMetadataName("System.Linq.Expressions.Expression`1");
            DateOnly = c.GetTypeByMetadataName("System.DateOnly");
            TimeOnly = c.GetTypeByMetadataName("System.TimeOnly");
            TimeSpan = c.GetTypeByMetadataName("System.TimeSpan");
            DateTimeOffset = c.GetTypeByMetadataName("System.DateTimeOffset");
            Guid = c.GetTypeByMetadataName("System.Guid");
            Random = c.GetTypeByMetadataName("System.Random");
            Convert = c.GetTypeByMetadataName("System.Convert");
            CultureInfo = c.GetTypeByMetadataName("System.Globalization.CultureInfo");
        }

        public static bool Is(ITypeSymbol a, ITypeSymbol b) => a != null && b != null && SymbolEqualityComparer.Default.Equals(a.OriginalDefinition, b.OriginalDefinition);

        /// <summary>
        /// The [DbFunction] attribute of a method, or null
        /// </summary>
        public AttributeData GetFunctionAttribute(IMethodSymbol m)
        {
            if (m == null || FunctionAttribute == null)
                return null;
            foreach (var a in m.GetAttributes())
                if (SymbolEqualityComparer.Default.Equals(a.AttributeClass, FunctionAttribute))
                    return a;
            return null;
        }

        /// <summary>
        /// True for [DbFunction("name")] (an extern mapping)
        /// </summary>
        public static bool IsExtern(AttributeData a)
        {
            if (a == null)
                return false;
            if (a.ConstructorArguments.Length > 0 && a.ConstructorArguments[0].Value is String s && s != null)
                return true;
            return false;
        }

        /// <summary>
        /// True for DateTime, DateOnly, TimeOnly, TimeSpan and DateTimeOffset (and their nullable forms)
        /// </summary>
        public bool IsDateType(ITypeSymbol t)
        {
            if (t == null)
                return false;
            if (t is INamedTypeSymbol n && n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                t = n.TypeArguments[0];
            return t.SpecialType == SpecialType.System_DateTime || Is(t, DateOnly) || Is(t, TimeOnly) || Is(t, TimeSpan) || Is(t, DateTimeOffset);
        }
    }
}
