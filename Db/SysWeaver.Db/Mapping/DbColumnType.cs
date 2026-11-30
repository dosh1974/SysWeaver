using System;

namespace SysWeaver.Db
{
    /// <summary>
    /// Provider neutral column type kinds.
    /// The core maps C# types to a <see cref="DbColumnType"/> (kind + size facets), the provider turns that into SQL text (DDL)
    /// and parses the catalog back into the same struct, so validation compares structs, never strings.
    /// </summary>
    public enum DbTypeKind : byte
    {
        /// <summary>
        /// Not specified (use the default mapping of the C# type)
        /// </summary>
        Default = 0,
        Bool,
        Int8,
        UInt8,
        Int16,
        UInt16,
        Int32,
        UInt32,
        Int64,
        UInt64,
        Float32,
        Float64,
        Decimal,
        /// <summary>
        /// Variable length string, uses Length (0 = provider default)
        /// </summary>
        String,
        /// <summary>
        /// Fixed length string CHAR(n)
        /// </summary>
        FixedString,
        /// <summary>
        /// Unbounded text (MySql TEXT family chosen by Length, PostgreSql text)
        /// </summary>
        Text,
        Binary,
        FixedBinary,
        /// <summary>
        /// Unbounded binary (MySql BLOB family chosen by Length, PostgreSql bytea)
        /// </summary>
        Blob,
        Guid,
        /// <summary>
        /// Point in time, always stored and read as UTC.
        /// MySql: DATETIME(p) (TIMESTAMP has the 2038 problem and session time zone conversion), PostgreSql: timestamptz.
        /// </summary>
        DateTime,
        /// <summary>
        /// Wall clock date time without zone (rare, explicit opt in only)
        /// </summary>
        LocalDateTime,
        DateTimeOffset,
        Date,
        Time,
        TimeSpan,
        Json,
        Enum,
        /// <summary>
        /// PostgreSql arrays (MySql: stored as JSON)
        /// </summary>
        Array,
        /// <summary>
        /// Raw provider type from [DbType("...")], compared textually after provider normalization
        /// </summary>
        Custom,
    }

    /// <summary>
    /// A provider neutral column type (an immutable value, cheap to compare).
    /// </summary>
    /// <remarks>
    /// Two places produce it: the mapping (code side: attributes + the member type + <c>DbDialect.MapType</c>) and the provider's schema reader (catalog
    /// side: the server's type text parsed back), so wanted and actual types are compared as values with <see cref="Compare"/>, never as strings.
    /// Thread safe (a value). Relation: <see cref="DbMember.DbType"/> is the wanted type, <see cref="DbColumnBinding"/> holds declared and actual,
    /// <see cref="IDbValueConverter.ColumnType"/> is what a converter stores, <c>DbDialect.ColumnType</c> writes it as DDL text.
    /// </remarks>
    /// <param name="Kind">The kind of type</param>
    /// <param name="Length">Length in characters (text) or bytes (binary), 0 = default / not applicable, int.MaxValue = unbounded</param>
    /// <param name="Precision">Total digits of a decimal (0 = default)</param>
    /// <param name="Scale">Digits after the decimal point</param>
    /// <param name="Text">Text options (ASCII, case insensitive ...)</param>
    /// <param name="Collation">An explicit collation, null = the provider's default for the text options</param>
    /// <param name="Custom">The provider type text of a <see cref="DbTypeKind.Custom"/> column ([DbType("...")])</param>
    /// <param name="Unicode">False for single byte text types where the server distinguishes them (SQL Server VARCHAR vs NVARCHAR)</param>
    public readonly record struct DbColumnType(
        DbTypeKind Kind,
        int Length = 0,
        byte Precision = 0,
        byte Scale = 0,
        DbTextOptions Text = DbTextOptions.None,
        String Collation = null,
        String Custom = null,
        bool Unicode = true)
    {
        /// <summary>
        /// <see cref="Custom"/> of a Json column whose documents are JSON scalars ([DbJson] on a String, int, Guid ...): SQL Server stores them as text
        /// (its json type holds objects and arrays only), the other servers natively
        /// </summary>
        internal const String JsonScalar = "scalar";

        /// <summary>
        /// A Json column of scalar documents
        /// </summary>
        internal bool IsJsonScalar => Kind == DbTypeKind.Json && Custom == JsonScalar;

        /// <summary>
        /// <see cref="Custom"/> of a Decimal column without a precision limit (PostgreSql numeric: every C# decimal, [DbRoundtrip])
        /// </summary>
        internal const String Unbounded = "unbounded";

        /// <summary>
        /// A Decimal column without a precision limit
        /// </summary>
        internal bool IsUnboundedDecimal => Kind == DbTypeKind.Decimal && Custom == Unbounded;

        /// <summary>
        /// <see cref="Custom"/> of a DateTimeOffset column that stores the offset too (SQL Server datetimeoffset, [DbRoundtrip]); without it a
        /// DateTimeOffset column stores the UTC instant
        /// </summary>
        internal const String WithOffset = "offset";

        /// <summary>
        /// A DateTimeOffset column that keeps the offset
        /// </summary>
        internal bool KeepsOffset => Kind == DbTypeKind.DateTimeOffset && Custom == WithOffset;

        /// <summary>
        /// A provider neutral description, ex: "String(64, Ascii)".
        /// The dialect has its own ColumnType(DbColumnType) that writes the real type, ex: "VARCHAR(64) CHARACTER SET ascii".
        /// </summary>
        public String ToText()
        {
            var sb = new System.Text.StringBuilder(32);
            sb.Append(Kind.ToString());
            var args = 0;
            void Arg(System.Text.StringBuilder b, String s, ref int n)
            {
                b.Append(n++ == 0 ? "(" : ", ").Append(s);
            }
            if (Length != 0)
                Arg(sb, Length == int.MaxValue ? "max" : Length.ToString(System.Globalization.CultureInfo.InvariantCulture), ref args);
            if (Precision != 0 || Scale != 0)
                Arg(sb, String.Concat(Precision.ToString(System.Globalization.CultureInfo.InvariantCulture), ",", Scale.ToString(System.Globalization.CultureInfo.InvariantCulture)), ref args);
            if (Text != DbTextOptions.None)
                Arg(sb, Text.ToString(), ref args);
            if (Collation != null)
                Arg(sb, String.Concat("collate ", Collation), ref args);
            if (Custom != null)
                Arg(sb, Custom, ref args);
            if (!Unicode)
                Arg(sb, "non unicode", ref args);
            if (args > 0)
                sb.Append(')');
            return sb.ToString();
        }

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToText()
        /// </summary>
        public override String ToString() => ToText();
#endif//DEBUG

        /// <summary>
        /// Compare a wanted type (from code) with an actual type (from the catalog).
        /// Not plain equality: some differences are acceptable (actual is larger than wanted, ex: VARCHAR(80) when 64 is wanted gives <see cref="DbTypeMatch.Wider"/>).
        /// </summary>
        public static DbTypeMatch Compare(in DbColumnType wanted, in DbColumnType actual)
        {
            var wk = wanted.Kind;
            var ak = actual.Kind;
            if (wk == ak)
            {
                switch (wk)
                {
                    case DbTypeKind.String:
                    case DbTypeKind.FixedString:
                    case DbTypeKind.Text:
                    case DbTypeKind.Binary:
                    case DbTypeKind.FixedBinary:
                    case DbTypeKind.Blob:
                        {
                            var c = CompareLength(wanted.Length, actual.Length);
                            if (c != DbTypeMatch.Exact)
                                return c;
                            if (!TextEquals(wanted, actual))
                                return DbTypeMatch.Collation;
                            return DbTypeMatch.Exact;
                        }
                    case DbTypeKind.Decimal:
                        if (wanted.IsUnboundedDecimal || actual.IsUnboundedDecimal)
                            return wanted.IsUnboundedDecimal == actual.IsUnboundedDecimal ? DbTypeMatch.Exact : actual.IsUnboundedDecimal ? DbTypeMatch.Wider : DbTypeMatch.Narrower;
                        if (wanted.Precision == actual.Precision && wanted.Scale == actual.Scale)
                            return DbTypeMatch.Exact;
                        if (actual.Scale >= wanted.Scale && actual.Precision - actual.Scale >= wanted.Precision - wanted.Scale)
                            return DbTypeMatch.Wider;
                        return DbTypeMatch.Narrower;
                    case DbTypeKind.DateTime:
                    case DbTypeKind.LocalDateTime:
                    case DbTypeKind.DateTimeOffset:
                    case DbTypeKind.Time:
                        if (wanted.Precision == actual.Precision)
                            return DbTypeMatch.Exact;
                        return actual.Precision > wanted.Precision ? DbTypeMatch.Wider : DbTypeMatch.Narrower;
                    case DbTypeKind.Custom:
                        return String.Equals(wanted.Custom, actual.Custom, StringComparison.OrdinalIgnoreCase) ? DbTypeMatch.Exact : DbTypeMatch.Different;
                    default:
                        return DbTypeMatch.Exact;
                }
            }
            var wr = IntRank(wk);
            var ar = IntRank(ak);
            if (wr > 0 && ar > 0)
            {
                // signed / unsigned widths: the actual type holds the wanted one if its range contains it
                var ws = IsSigned(wk);
                var @as = IsSigned(ak);
                var wb = IntBits(wk);
                var ab = IntBits(ak);
                if (ws == @as)
                    return ab > wb ? DbTypeMatch.Wider : DbTypeMatch.Narrower;
                if (!ws && @as)
                    return ab > wb ? DbTypeMatch.Wider : DbTypeMatch.Narrower;
                return DbTypeMatch.Narrower;
            }
            if (IsText(wk) && IsText(ak))
            {
                var c = CompareLength(wanted.Length, actual.Length);
                if (c == DbTypeMatch.Exact)
                    c = ak == DbTypeKind.Text ? DbTypeMatch.Wider : DbTypeMatch.Narrower;
                return c;
            }
            if (IsBinary(wk) && IsBinary(ak))
            {
                var c = CompareLength(wanted.Length, actual.Length);
                if (c == DbTypeMatch.Exact)
                    c = ak == DbTypeKind.Blob ? DbTypeMatch.Wider : DbTypeMatch.Narrower;
                return c;
            }
            if (wk == DbTypeKind.Float32 && ak == DbTypeKind.Float64)
                return DbTypeMatch.Wider;
            if (wk == DbTypeKind.Float64 && ak == DbTypeKind.Float32)
                return DbTypeMatch.Narrower;
            return DbTypeMatch.Different;
        }

        static bool TextEquals(in DbColumnType a, in DbColumnType b)
        {
            if (a.Collation != null && b.Collation != null)
                return String.Equals(a.Collation, b.Collation, StringComparison.OrdinalIgnoreCase);
            return a.Text == b.Text || a.Collation != null || b.Collation != null;
        }

        static int Len(int l) => l == 0 ? int.MaxValue : l;

        static DbTypeMatch CompareLength(int wanted, int actual)
        {
            var w = Len(wanted);
            var a = Len(actual);
            if (w == a)
                return DbTypeMatch.Exact;
            return a > w ? DbTypeMatch.Wider : DbTypeMatch.Narrower;
        }

        static bool IsText(DbTypeKind k) => k == DbTypeKind.String || k == DbTypeKind.FixedString || k == DbTypeKind.Text;
        static bool IsBinary(DbTypeKind k) => k == DbTypeKind.Binary || k == DbTypeKind.FixedBinary || k == DbTypeKind.Blob;

        static int IntRank(DbTypeKind k) => k >= DbTypeKind.Int8 && k <= DbTypeKind.UInt64 ? 1 : 0;
        static bool IsSigned(DbTypeKind k) => k == DbTypeKind.Int8 || k == DbTypeKind.Int16 || k == DbTypeKind.Int32 || k == DbTypeKind.Int64;
        static int IntBits(DbTypeKind k) => k switch
        {
            DbTypeKind.Int8 or DbTypeKind.UInt8 => 8,
            DbTypeKind.Int16 or DbTypeKind.UInt16 => 16,
            DbTypeKind.Int32 or DbTypeKind.UInt32 => 32,
            _ => 64,
        };
    }

    /// <summary>
    /// The result of comparing a wanted column type with an actual one (<see cref="DbColumnType.Compare"/>).
    /// </summary>
    public enum DbTypeMatch
    {
        /// <summary>
        /// Same type
        /// </summary>
        Exact,
        /// <summary>
        /// The actual type can hold all values of the wanted type (ex: longer string, bigger int), reported as Info
        /// </summary>
        Wider,
        /// <summary>
        /// The actual type can't hold all values (shorter string, smaller int, different precision), DbCompat.Lossy: reported as a Warning, an Error on key columns or with DbSchemaPolicy.LossyIsError, fix = ALTER COLUMN (may be slow and lossy => never automatic by default)
        /// </summary>
        Narrower,
        /// <summary>
        /// Same size but different text options / collation, reported as Warning
        /// </summary>
        Collation,
        /// <summary>
        /// Incompatible types
        /// </summary>
        Different,
    }
}
