using System;
using System.Reflection;

namespace SysWeaver.Db
{
    /// <summary>
    /// How a column holds its member when the stored value isn't the member's own SQL type (a [DbRoundtrip] storage, an adopted column):
    /// queries compare / order the stored form and convert it where SQL needs the value (DbTranslator: value form)
    /// </summary>
    internal enum DbStoredForm : byte
    {
        /// <summary>
        /// The column type is the member's own (no conversion in SQL)
        /// </summary>
        None = 0,
        /// <summary>
        /// A DateTime / DateTimeOffset (UTC) / TimeOnly as a BIGINT of 100 ns ticks (same order as the values)
        /// </summary>
        Ticks,
        /// <summary>
        /// A char as its UTF-16 code unit (an integer column: same order as ordinal char comparisons)
        /// </summary>
        CharCode,
        /// <summary>
        /// A decimal in a SQL Server sql_variant (exact for every value; compared / ordered as a number, CAST for arithmetic)
        /// </summary>
        Variant,
        /// <summary>
        /// A float in a DOUBLE column (MySql [DbRoundtrip]: widened exactly; SQL uses it as it is, values are written as doubles)
        /// </summary>
        Widened,
    }

    /// <summary>
    /// [DbRoundtrip]: which C# types need another storage to round trip every value, the default choice (a dialect refines it:
    /// <see cref="DbDialect.RoundtripType"/>) and the stored form of a member / column type pair
    /// </summary>
    internal static class DbRoundtrip
    {
        /// <summary>
        /// The SQL Server type of an exact decimal (every C# decimal; no numeric type of SQL Server holds 29 integer digits and 28 decimals)
        /// </summary>
        public const String Variant = "sql_variant";

        /// <summary>
        /// The type of the value form of a sql_variant decimal (arithmetic, aggregates, functions in SQL)
        /// </summary>
        public static readonly DbColumnType VariantValueType = new DbColumnType(DbTypeKind.Decimal, 0, 38, 10);

        /// <summary>
        /// True when the default storage of the type loses values on some provider (decimal, DateTime, DateTimeOffset, TimeOnly, char, float);
        /// [DbRoundtrip] on any other type changes nothing (SWDB1220). The same list is in DbModelAnalyzer.
        /// </summary>
        public static bool Needs(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            return t == typeof(decimal) || t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(TimeOnly) || t == typeof(char) || t == typeof(float);
        }

        /// <summary>
        /// The provider neutral default of a round trip storage (MySql uses it as it is): decimal -> DECIMAL(57,28) (29 integer digits + 28 decimals:
        /// every C# decimal), DateTime / DateTimeOffset / TimeOnly -> BIGINT ticks, char -> its UTF-16 code unit (INT: the converter writes an int on every server); other types unchanged
        /// </summary>
        public static DbColumnType Default(Type clrType, in DbColumnType wanted)
        {
            var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
            if (t == typeof(decimal))
                return new DbColumnType(DbTypeKind.Decimal, 0, 57, 28);
            if (t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(TimeOnly))
                return new DbColumnType(DbTypeKind.Int64);
            if (t == typeof(char))
                return new DbColumnType(DbTypeKind.Int32);
            return wanted;
        }

        /// <summary>
        /// What else states how the member is stored ([DbRoundtrip] can't be combined with it), null = nothing
        /// </summary>
        public static String Conflict(MemberInfo info)
        {
            if (Attribute.IsDefined(info, typeof(DbPrecisionAttribute), true))
                return "[DbPrecision]";
            if (Attribute.IsDefined(info, typeof(DbTypeAttribute), true))
                return "[DbType]";
            if (Attribute.IsDefined(info, typeof(DbConverterAttribute), true))
                return "[DbConverter]";
            if (Attribute.IsDefined(info, typeof(DbJsonAttribute), true))
                return "[DbJson]";
            if (Attribute.IsDefined(info, typeof(DbBlobAttribute), true))
                return "[DbBlob]";
            if (Attribute.IsDefined(info, typeof(DbBinaryAttribute), true))
                return "[DbBinary]";
            return null;
        }

        /// <summary>
        /// The stored form of a member type in a column type (also for adopted columns: a DateTime member on an existing BIGINT column is ticks)
        /// </summary>
        public static DbStoredForm Form(Type clrType, in DbColumnType type)
        {
            var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
            if (type.Kind == DbTypeKind.Int64 && (t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(TimeOnly)))
                return DbStoredForm.Ticks;
            if (t == typeof(char) && type.Kind == DbTypeKind.Int32)
                return DbStoredForm.CharCode;
            if (t == typeof(float) && type.Kind == DbTypeKind.Float64)
                return DbStoredForm.Widened;
            if (t == typeof(decimal) && type.Kind == DbTypeKind.Custom && String.Equals(type.Custom, Variant, StringComparison.OrdinalIgnoreCase))
                return DbStoredForm.Variant;
            return DbStoredForm.None;
        }

        /// <summary>
        /// A value (a default, a literal) in its stored form: DateTime / DateTimeOffset / TimeOnly -> ticks, char -> its code; others unchanged
        /// </summary>
        public static Object StoredValue(Object value) => value switch
        {
            DateTime d => DbDateTimeTicksConverter.Instance.ToProvider(d),
            DateTimeOffset o => o.UtcTicks,
            TimeOnly t => t.Ticks,
            char c => (int)c,
            _ => value,
        };

        /// <summary>
        /// The converter between a member type and its stored form (null = none: the connector reads / writes the member type)
        /// </summary>
        public static IDbValueConverter Converter(Type clrType, DbStoredForm form)
        {
            var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
            switch (form)
            {
                case DbStoredForm.Ticks:
                    if (t == typeof(DateTime))
                        return DbDateTimeTicksConverter.Instance;
                    if (t == typeof(DateTimeOffset))
                        return DbDateTimeOffsetTicksConverter.Instance;
                    if (t == typeof(TimeOnly))
                        return DbTimeOnlyTicksConverter.Instance;
                    return null;
                case DbStoredForm.CharCode:
                    return DbCharCodeConverter.Instance;
                case DbStoredForm.Widened:
                    return DbFloatDoubleConverter.Instance;
            }
            return null;
        }
    }

    /// <summary>
    /// DateTime &lt;-&gt; BIGINT ticks of the UTC value (every DateTime, 100 ns): Local is converted, Unspecified is taken as UTC (as every DateTime
    /// column), read back as Utc
    /// </summary>
    internal sealed class DbDateTimeTicksConverter : DbValueConverter<DateTime, long>
    {
        public static readonly DbDateTimeTicksConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Int64);
        public override long ToProvider(DateTime value) => (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value).Ticks;
        public override DateTime FromProvider(long value)
        {
            if ((ulong)value > (ulong)DateTime.MaxValue.Ticks)
                throw new DbValidationException(String.Concat("The ticks ", value.ToString(System.Globalization.CultureInfo.InvariantCulture), " are no DateTime"), DbValidationRule.Conversion, null, null);
            return new DateTime(value, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// DateTimeOffset &lt;-&gt; BIGINT ticks of its UTC instant (read back with offset 0: DateTimeOffset.Equals is true)
    /// </summary>
    internal sealed class DbDateTimeOffsetTicksConverter : DbValueConverter<DateTimeOffset, long>
    {
        public static readonly DbDateTimeOffsetTicksConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Int64);
        public override long ToProvider(DateTimeOffset value) => value.UtcTicks;
        public override DateTimeOffset FromProvider(long value)
        {
            if ((ulong)value > (ulong)DateTime.MaxValue.Ticks)
                throw new DbValidationException(String.Concat("The ticks ", value.ToString(System.Globalization.CultureInfo.InvariantCulture), " are no DateTimeOffset"), DbValidationRule.Conversion, null, null);
            return new DateTimeOffset(value, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// TimeOnly &lt;-&gt; BIGINT ticks since midnight
    /// </summary>
    internal sealed class DbTimeOnlyTicksConverter : DbValueConverter<TimeOnly, long>
    {
        public static readonly DbTimeOnlyTicksConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Int64);
        public override long ToProvider(TimeOnly value) => value.Ticks;
        public override TimeOnly FromProvider(long value)
        {
            if ((ulong)value > (ulong)TimeOnly.MaxValue.Ticks)
                throw new DbValidationException(String.Concat("The ticks ", value.ToString(System.Globalization.CultureInfo.InvariantCulture), " are no TimeOnly"), DbValidationRule.Conversion, null, null);
            return new TimeOnly(value);
        }
    }

    /// <summary>
    /// char &lt;-&gt; its UTF-16 code unit (every char: '\0' and lone surrogates too)
    /// </summary>
    internal sealed class DbCharCodeConverter : DbValueConverter<char, int>
    {
        public static readonly DbCharCodeConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Int32);
        public override int ToProvider(char value) => value;
        public override char FromProvider(int value)
        {
            if ((uint)value > Char.MaxValue)
                throw new DbValidationException(String.Concat("The code ", value.ToString(System.Globalization.CultureInfo.InvariantCulture), " is no char"), DbValidationRule.Conversion, null, null);
            return (char)value;
        }
    }

    /// <summary>
    /// float &lt;-&gt; double (a float in a DOUBLE column: widened exactly, the read narrows back to the same float)
    /// </summary>
    internal sealed class DbFloatDoubleConverter : DbValueConverter<float, double>
    {
        public static readonly DbFloatDoubleConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Float64);
        public override double ToProvider(float value) => value;
        public override float FromProvider(double value) => (float)value;
    }
}
