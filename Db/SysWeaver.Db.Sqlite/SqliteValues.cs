using System;
using System.Globalization;

namespace SysWeaver.Db.Sqlite
{
    /// <summary>
    /// Values as SQLite stores them: INTEGER (every integer, bool, enum; ticks of DateTime / DateTimeOffset / TimeOnly / TimeSpan through the
    /// core's converters), REAL (double, float, decimal), TEXT (String, DateOnly "yyyy-MM-dd", [DbRoundtrip] decimals), BLOB (byte[], Guid as
    /// the 16 RFC 4122 bytes in big endian order: the order of MySql BINARY(16) / PostgreSql uuid).
    /// A value that SQLite can't keep exactly throws DbValidationException: a UInt64 above long.MaxValue, a decimal with more than 15
    /// significant digits after rounding to its column scale.
    /// </summary>
    internal static class SqliteValues
    {
        /// <summary>
        /// The decimal a stored REAL stands for: its 15 significant digits (what SqliteValues.Decimal accepts; sums and averages computed in
        /// SQL lose their binary noise)
        /// </summary>
        public static decimal FromDouble(double d)
            => decimal.Parse(d.ToString("G15", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);

        /// <summary>
        /// The parameter mode of a decimal column: "d" + scale (a REAL, checked), "t" (exact text), null = anything else
        /// </summary>
        public static String Mode(in DbColumnType type)
        {
            // (a precision above 28: a JSON path value, compared as a REAL, never stored)
            if (type.Kind == DbTypeKind.Decimal)
                return type.IsUnboundedDecimal ? "t" : type.Precision > 28 ? null : String.Concat("d", (type.Precision == 0 ? 4 : type.Scale).ToString(CultureInfo.InvariantCulture));
            if (type.Kind == DbTypeKind.Custom && String.Equals(type.Custom, SqliteDialect.DecimalText, StringComparison.OrdinalIgnoreCase))
                return "t";
            // a text column: an enum is its name, a Guid its text ("N" in a 32 character column)
            if (type.Kind is DbTypeKind.String or DbTypeKind.FixedString or DbTypeKind.Text or DbTypeKind.Enum)
                return type.Length == 32 ? "n" : "s";
            return null;
        }

        /// <summary>
        /// The value bound for a parameter (mode from <see cref="Mode"/>)
        /// </summary>
        public static Object ToDb<T>(T value, String mode)
        {
            if (value is null)
                return DBNull.Value;
            if (typeof(T) == typeof(String))
                return value;
            if (typeof(T) == typeof(long) || typeof(T) == typeof(long?))
                return (long)(Object)value;
            if (typeof(T) == typeof(int) || typeof(T) == typeof(int?))
                return (long)(int)(Object)value;
            if (typeof(T) == typeof(bool) || typeof(T) == typeof(bool?))
                return (bool)(Object)value ? 1L : 0L;
            if (typeof(T) == typeof(double) || typeof(T) == typeof(double?))
                return (double)(Object)value;
            if (typeof(T) == typeof(decimal) || typeof(T) == typeof(decimal?))
                return Decimal((decimal)(Object)value, mode);
            if (typeof(T) == typeof(byte[]))
                return value;
            if (typeof(T) == typeof(Guid) || typeof(T) == typeof(Guid?))
                return Guid((Guid)(Object)value, mode);
            return Boxed(value, mode);
        }

        /// <summary>
        /// The bound form of a boxed value (raw SQL values, lists, everything <see cref="ToDb{T}"/> doesn't test directly)
        /// </summary>
        public static Object Boxed(Object value, String mode) => value switch
        {
            null => DBNull.Value,
            DBNull => DBNull.Value,
            String s => s,
            long l => l,
            int i => (long)i,
            short s => (long)s,
            byte b => (long)b,
            sbyte s => (long)s,
            ushort u => (long)u,
            uint u => (long)u,
            ulong u => UInt64(u),
            bool b => b ? 1L : 0L,
            double d => d,
            float f => (double)f,
            decimal m => Decimal(m, mode),
            char c => c.ToString(),
            byte[] b => b,
            Guid g => Guid(g, mode),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            // (members are converted to ticks by the core; raw SQL values follow the same rule)
            DateTime d => DbDateTimeTicksConverter.Instance.ToProvider(d),
            DateTimeOffset o => o.UtcTicks,
            TimeOnly t => t.Ticks,
            TimeSpan t => t.Ticks,
            Enum e => mode is "s" or "n" ? e.ToString() : Convert.ToInt64(e, CultureInfo.InvariantCulture),
            ReadOnlyMemory<byte> m => m.ToArray(),
            Memory<byte> m => m.ToArray(),
            ArraySegment<byte> a => a.ToArray(),
            _ => value,
        };

        static Object Guid(Guid g, String mode) => mode == "s" ? g.ToString("D") : mode == "n" ? g.ToString("N") : g.ToByteArray(true);

        static long UInt64(ulong u)
        {
            if (u > long.MaxValue)
                throw new DbValidationException(String.Concat("The UInt64 value ", u.ToString(CultureInfo.InvariantCulture), " is above long.MaxValue: SQLite integers are signed 64 bit"), DbValidationRule.OutOfRange, null, u.ToString(CultureInfo.InvariantCulture));
            return (long)u;
        }

        /// <summary>
        /// A decimal as bound: "t" the exact invariant text, "dN" rounded to N decimals (like the DECIMAL(p, N) columns of the other servers) as
        /// a REAL that must read back as the same decimal (at most 15 significant digits), else as a REAL (a value compared or computed in SQL)
        /// </summary>
        public static Object Decimal(decimal m, String mode)
        {
            if (mode == "t")
                return m.ToString(CultureInfo.InvariantCulture);
            if (mode == null || mode.Length < 2 || mode[0] != 'd')
                return (double)m;
            var scale = mode[1] - '0';
            if (mode.Length > 2)
                scale = int.Parse(mode.AsSpan(1), CultureInfo.InvariantCulture);
            var r = scale < 28 ? Math.Round(m, scale, MidpointRounding.AwayFromZero) : m;
            var d = (double)r;
            // (decimal)double is the exact binary value (19.95 -> 19.9499999...): 15 significant digits are the decimal a REAL stands for
            if (FromDouble(d) != r)
                throw new DbValidationException(String.Concat("The decimal ", r.ToString(CultureInfo.InvariantCulture), " can't be stored exactly in a SQLite REAL (at most 15 significant digits; [DbRoundtrip] stores the exact text)"),
                    DbValidationRule.OutOfRange, null, r.ToString(CultureInfo.InvariantCulture));
            return d;
        }
    }
}
