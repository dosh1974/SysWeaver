using System;
using System.Collections.Generic;
using System.Data.SqlTypes;
using System.Globalization;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// SQL Server (2022+) SQL vocabulary. Whole statements are rendered here (TOP / OFFSET FETCH, table hints, MERGE, OUTPUT, CTE limited writes):
    /// only the Sql.* library of <see cref="DbStandardDialect"/> is shared. Comments show the generated SQL.
    /// </summary>
    /// <remarks>
    /// SQL Server has no boolean VALUE type (<see cref="BoolValues"/> false): bool columns are bit, a bool value in a predicate position is
    /// written <c>[x] = 1</c>, a predicate in a value position <c>CASE WHEN p THEN 1 WHEN NOT (p) THEN 0 END</c> (cast to bit).
    /// Text is UTF-8 varchar with a binary UTF-8 collation (Latin1_General_100_BIN2_UTF8, code point order) declared 4n bytes wide (lengths are
    /// code points; above 8000 bytes varchar(max)).
    /// </remarks>
    public sealed partial class MsSqlDialect : DbStandardDialect
    {
        public MsSqlDialect(DbCapabilities caps, MsSqlDbParams p) : base(caps ?? new DbCapabilities())
        {
            var order = p?.TextOrder ?? DbTextOrder.CodePoint;
            TextCollation = p?.TextCollation ?? (order == DbTextOrder.CodePoint ? MsSqlTypes.CodePointCollation : null);
            CICollation = p?.CaseInsensitiveCollation ?? MsSqlTypes.CaseInsensitiveCollation;
            Filegroups = p?.Filegroups;
        }

        readonly String TextCollation;
        readonly String CICollation;
        readonly String[] Filegroups;

        /// <summary>
        /// The collation that counts supplementary characters as one character (LEN / SUBSTRING / CHARINDEX by code point), case and accent sensitive
        /// </summary>
        internal const String CodePointSearch = "Latin1_General_100_CS_AS_SC_UTF8";

        int MaxIdentifier => Caps.MaxIdentifierLength > 0 ? Caps.MaxIdentifierLength : 128;

        #region Identifiers, parameters, literals

        /// <summary>
        /// Identifiers follow the DATABASE collation: case insensitive by default (probed: DbCapabilities.CaseInsensitiveTableNames)
        /// </summary>
        public override StringComparer IdentifierComparer => Caps.CaseInsensitiveTableNames ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        /// <summary>
        /// 0 -> 0, the next power of two, capped at MaxInListItems (1000: 513 - 1000 values use one bucket of 1000), 1 above (the OPENJSON form):
        /// ~11 statement variants per IN list. The cap keeps the padded list within MaxInListItems parameters (a power of two would be 1024)
        /// </summary>
        public override int InBucket(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count == 0)
                return 0;
            var max = Caps.MaxInListItems > 0 ? Caps.MaxInListItems : 1000;
            if (count > max)
                return 1;
            return Math.Min((int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)count), max);
        }

        /// <summary> [name] (] doubled) </summary>
        public override void QuoteIdentifier(ref DbSqlWriter w, ReadOnlySpan<char> name)
        {
            w.Append('[');
            if (name.IndexOf(']') < 0)
                w.Append(name);
            else
                foreach (var c in name)
                {
                    if (c == ']')
                        w.Append(']');
                    w.Append(c);
                }
            w.Append(']');
        }

        /// <summary> At most 128 characters </summary>
        public override void ValidateIdentifier(String name, String what) => ValidateIdentifierCore(name, what, MaxIdentifier, false);

        /// <summary> Default AsIs ([UserGuid]), SnakeCase opt in </summary>
        public override String ApplyNaming(String codeName, DbNaming naming) => ApplyNamingCore(codeName, naming);

        /// <summary> @p0, @p1 ... (named: the text order of the placeholders doesn't matter) </summary>
        public override void Parameter(ref DbSqlWriter w, int index)
        {
            w.Append("@p");
            w.Append(index);
        }

        /// <summary> N'...' (' doubled; T-SQL has no backslash escapes) </summary>
        static void NString(ref DbSqlWriter w, String s)
        {
            w.Append("N'");
            if (s.IndexOf('\'') < 0)
                w.Append(s);
            else
                foreach (var c in s)
                {
                    if (c == '\'')
                        w.Append('\'');
                    w.Append(c);
                }
            w.Append('\'');
        }

        internal static String NStringText(String s) => String.Concat("N'", s.Replace("'", "''"), "'");

        /// <summary>
        /// Literals (DbDialect.Literal rule: shape constants, DDL and debug output, never query values): N'' strings, 0x.. binary, ISO date
        /// times (datetime2 converts them exactly), 1 / 0 for bool, NULL
        /// </summary>
        public override void Literal<T>(ref DbSqlWriter w, T value)
        {
            switch ((Object)value)
            {
                case null:
                    w.Append("NULL");
                    return;
                case bool b:
                    w.Append(b ? "1" : "0");
                    return;
                case String s:
                    NString(ref w, s);
                    return;
                case char ch:
                    NString(ref w, ch.ToString());
                    return;
                case byte[] bytes:
                    w.Append("0x");
                    w.Append(Convert.ToHexString(bytes));
                    return;
                case Guid g:
                    w.Append('\'');
                    w.Append(g.ToString("D"));
                    w.Append('\'');
                    return;
                case DateTime dt:
                    if (dt.Kind == DateTimeKind.Local)
                        dt = dt.ToUniversalTime();
                    w.Append('\'');
                    w.Append(dt.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture));
                    w.Append('\'');
                    return;
                case DateTimeOffset dto:
                    w.Append('\'');
                    w.Append(dto.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture));
                    w.Append('\'');
                    return;
                case DateOnly d:
                    w.Append('\'');
                    w.Append(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    w.Append('\'');
                    return;
                case TimeOnly to:
                    w.Append('\'');
                    w.Append(to.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
                    w.Append('\'');
                    return;
                case TimeSpan ts:
                    w.Append(ts.Ticks);
                    return;
                case Enum e:
                    w.Append(Convert.ToString(Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType()), CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
                    return;
                case double d:
                    DoubleLiteral(ref w, d);
                    return;
                case float f:
                    DoubleLiteral(ref w, f);
                    return;
                case IFormattable n:
                    w.Append(n.ToString(null, CultureInfo.InvariantCulture));
                    return;
            }
            NString(ref w, value.ToString());
        }

        /// <summary> 0.25E0 (a float literal; a plain 0.25 is numeric). NaN / Infinity can't be written. </summary>
        internal override void DoubleLiteral(ref DbSqlWriter w, double d)
        {
            if (!double.IsFinite(d))
                throw new DbValidationException("NaN / Infinity can't be written as a literal", DbValidationRule.NotANumber, null, d.ToString(CultureInfo.InvariantCulture));
            var s = d.ToString("R", CultureInfo.InvariantCulture);
            w.Append(s);
            if (s.IndexOf('E') < 0)
                w.Append("E0");
        }

        #endregion//Identifiers, parameters, literals

        #region Types

        String CollationOf(in DbColumnType type) => type.Collation ?? ((type.Text & DbTextOptions.CaseInsensitive) != 0 ? CICollation : (type.Text & DbTextOptions.Ascii) != 0 ? MsSqlTypes.AsciiCollation : TextCollation);

        void Collate(ref DbSqlWriter w, in DbColumnType type)
        {
            var c = CollationOf(type);
            if (c == null)
                return;
            w.Append(" COLLATE ");
            w.Append(c);
        }

        static void Sized(ref DbSqlWriter w, String name, int n)
        {
            w.Append(name);
            w.Append('(');
            if (n < 0)
                w.Append("max");
            else
                w.Append(n);
            w.Append(')');
        }

        /// <summary>
        /// Bool -> bit, UInt8 -> tinyint, Int8 / Int16 -> smallint, UInt16 / Int32 -> int, UInt32 / Int64 / TimeSpan -> bigint, UInt64 -> decimal(20,0),
        /// Float32 -> real, Float64 -> float, Decimal -> decimal(p,s) (19,4 default),
        /// String(n) -> varchar(4n) (UTF-8 bytes, lengths are code points; above 8000 bytes varchar(max)) COLLATE Latin1_General_100_BIN2_UTF8
        /// (case sensitive, code point order), CaseInsensitive -> COLLATE Latin1_General_100_CI_AS_SC_UTF8, Ascii -> varchar(n) COLLATE
        /// Latin1_General_100_BIN2, FixedString(n) -> nchar(n), Text -> varchar(max), Json / Array -> json (2025) or varchar(max), Enum (native) -> varchar(512),
        /// Binary(n) -> varbinary(n), FixedBinary(n) -> binary(n), Blob -> varbinary(max), Guid -> uniqueidentifier, DateTime / DateTimeOffset /
        /// LocalDateTime -> datetime2(6) (UTC instants, like DATETIME(6) / timestamptz; datetimeoffset(p) when the type keeps the offset), Date -> date,
        /// Time -> time(6), Custom -> its text (sql_variant for a [DbRoundtrip] decimal)
        /// </summary>
        public override void ColumnType(ref DbSqlWriter w, in DbColumnType type) => TypeName(ref w, type, true);

        void TypeName(ref DbSqlWriter w, in DbColumnType type, bool collate)
        {
            switch (type.Kind)
            {
                case DbTypeKind.Bool:
                    w.Append("bit");
                    return;
                case DbTypeKind.UInt8:
                    w.Append("tinyint");
                    return;
                case DbTypeKind.Int8:
                case DbTypeKind.Int16:
                    w.Append("smallint");
                    return;
                case DbTypeKind.UInt16:
                case DbTypeKind.Int32:
                    w.Append("int");
                    return;
                case DbTypeKind.UInt32:
                case DbTypeKind.Int64:
                case DbTypeKind.TimeSpan:
                    w.Append("bigint");
                    return;
                case DbTypeKind.UInt64:
                    w.Append("decimal(20,0)");
                    return;
                case DbTypeKind.Float32:
                    w.Append("real");
                    return;
                case DbTypeKind.Float64:
                    w.Append("float");
                    return;
                case DbTypeKind.Decimal:
                    w.Append("decimal(");
                    w.Append(type.Precision == 0 ? 19 : Math.Min((int)type.Precision, 38));
                    w.Append(',');
                    w.Append(type.Precision == 0 ? 4 : type.Scale);
                    w.Append(')');
                    return;
                case DbTypeKind.String:
                    if (MsSqlTypes.SingleByte(type))
                        Sized(ref w, "varchar", type.Length <= 0 ? DbMapping.DefaultStringLength : type.Length > MsSqlTypes.MaxVarChar ? -1 : type.Length);
                    else if (MsSqlTypes.Utf16(type))
                        Sized(ref w, "nvarchar", MsSqlTypes.NVarCharUnits(type.Length));
                    else
                        Sized(ref w, "varchar", MsSqlTypes.Utf8Bytes(type.Length));
                    if (collate)
                        Collate(ref w, type);
                    return;
                case DbTypeKind.FixedString:
                    Sized(ref w, MsSqlTypes.SingleByte(type) ? "char" : "nchar", type.Length <= 0 ? 1 : type.Length);
                    if (collate)
                        Collate(ref w, type);
                    return;
                case DbTypeKind.Text:
                    w.Append(MsSqlTypes.Utf16(type) ? "nvarchar(max)" : "varchar(max)");
                    if (collate)
                        Collate(ref w, type);
                    return;
                case DbTypeKind.Enum:
                    w.Append("varchar(512)");
                    if (collate)
                        Collate(ref w, type);
                    return;
                case DbTypeKind.Json:
                case DbTypeKind.Array:
                    // SQL Server 2025: the native json type; 2022: the document as UTF-8 text (ColumnDefinition adds CHECK (ISJSON(c) = 1))
                    // a scalar document ([DbJson] int, String ...) is text too: the json type holds objects and arrays only
                    if (Caps.Json && !type.IsJsonScalar)
                        w.Append("json");
                    else
                    {
                        w.Append("varchar(max)");
                        if (collate)
                            Collate(ref w, new DbColumnType(DbTypeKind.Text));
                    }
                    return;
                case DbTypeKind.Binary:
                    Sized(ref w, "varbinary", type.Length <= 0 || type.Length > MsSqlTypes.MaxVarChar ? -1 : type.Length);
                    return;
                case DbTypeKind.FixedBinary:
                    Sized(ref w, "binary", type.Length <= 0 ? 1 : type.Length);
                    return;
                case DbTypeKind.Blob:
                    w.Append("varbinary(max)");
                    return;
                case DbTypeKind.Guid:
                    w.Append("uniqueidentifier");
                    return;
                case DbTypeKind.DateTime:
                case DbTypeKind.DateTimeOffset:
                case DbTypeKind.LocalDateTime:
                    // (a DateTimeOffset column stores the UTC instant, datetimeoffset only when it keeps the offset: [DbRoundtrip])
                    Sized(ref w, type.KeepsOffset ? "datetimeoffset" : "datetime2", MsSqlTypes.Fraction(type));
                    return;
                case DbTypeKind.Date:
                    w.Append("date");
                    return;
                case DbTypeKind.Time:
                    Sized(ref w, "time", MsSqlTypes.Fraction(type));
                    return;
                case DbTypeKind.Custom:
                    w.Append(type.Custom);
                    return;
            }
            throw new DbDefinitionException(String.Concat("The column type ", type.ToText(), " has no SQL Server mapping"), null);
        }

        /// <summary>
        /// DateTime -> datetime2(6), TimeSpan -> bigint (ticks), byte[] -> varbinary(max), Guid -> uniqueidentifier, UInt64 -> decimal(20,0) (see ColumnType)
        /// </summary>
        public override DbColumnType MapType(Type clrType, in DbColumnType wanted) => wanted.Kind == DbTypeKind.Default ? DbMapping.OfClr(clrType) : wanted;

        /// <summary>
        /// TimeSpan -> bigint ticks, UInt64 -> decimal, DateTimeOffset -> its UTC instant; null = SqlClient reads / writes the type natively
        /// </summary>
        public override IDbValueConverter GetConverter(Type clrType, in DbColumnType type) => DbConverters.Builtin(clrType, type, true) ?? MsSqlConverters.For(clrType, type);

        /// <summary>
        /// [DbRoundtrip]: decimal -> sql_variant (no numeric type of SQL Server holds every C# decimal: decimal(38) at most; a sql_variant keeps
        /// each value with its own precision and compares / orders them as numbers), DateTime -> datetime2(7), TimeOnly -> time(7),
        /// DateTimeOffset -> datetimeoffset(7) (the offset too), char -> int code; float is a real already (exact)
        /// </summary>
        /// <summary>
        /// sys.objects of the schema and of the login's default schema (an unqualified CREATE FUNCTION goes there), the schema first, with the
        /// marker extended property (swdb_hash)
        /// </summary>
        internal override String RoutineLookup(String schema, String name)
        {
            var s = schema == null ? "SCHEMA_NAME()" : TextLiteral(schema);
            return String.Concat("SELECT sc.name, CASE WHEN o.type IN ('P', 'PC') THEN 'PROCEDURE' ELSE 'FUNCTION' END, CAST(ep.value AS nvarchar(4000)) FROM sys.objects o",
                " JOIN sys.schemas sc ON sc.schema_id = o.schema_id LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = o.object_id AND ep.minor_id = 0",
                " AND ep.name = N'swdb_hash' WHERE o.name = ", TextLiteral(name), " AND o.type IN ('FN', 'IF', 'TF', 'FS', 'FT', 'P', 'PC') AND sc.name IN (", s,
                ", SCHEMA_NAME()) ORDER BY CASE WHEN sc.name = ", s, " THEN 0 ELSE 1 END");
        }

        /// <summary> The extended property swdb_hash of the routine (a routine that was just created has none) </summary>
        internal override String RoutineMark(String schema, String name, String kind, String marker)
            => String.Concat("EXEC sys.sp_addextendedproperty @name = N'swdb_hash', @value = ", TextLiteral(marker), ", @level0type = N'SCHEMA', @level0name = ",
                TextLiteral(schema), ", @level1type = N'", kind, "', @level1name = ", TextLiteral(name));

        public override DbColumnType RoundtripType(Type clrType, in DbColumnType wanted)
        {
            var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
            if (t == typeof(decimal))
                return new DbColumnType(DbTypeKind.Custom, Custom: DbRoundtrip.Variant);
            if (t == typeof(DateTime))
                return new DbColumnType(DbTypeKind.DateTime, Precision: 7);
            if (t == typeof(TimeOnly))
                return new DbColumnType(DbTypeKind.Time, Precision: 7);
            if (t == typeof(DateTimeOffset))
                return new DbColumnType(DbTypeKind.DateTimeOffset, Precision: 7, Custom: DbColumnType.WithOffset);
            return base.RoundtripType(clrType, wanted);
        }

        /// <summary>
        /// SqlGuid order for uniqueidentifier (bytes 10-15 first: what the server sorts by), code unit order for binary collated text, ignoring
        /// case for case insensitive text, the natural order for the rest
        /// </summary>
        public override IComparer<T> KeyComparer<T>(in DbColumnType type)
        {
            if (typeof(T) == typeof(String))
                return (IComparer<T>)(Object)((type.Text & DbTextOptions.CaseInsensitive) != 0 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (typeof(T) == typeof(Guid) && type.Kind is DbTypeKind.Guid or DbTypeKind.Default)
                return (IComparer<T>)(Object)Comparer<Guid>.Create(static (x, y) => new SqlGuid(x).CompareTo(new SqlGuid(y)));
            return Comparer<T>.Default;
        }

        #endregion//Types

        #region Expressions: booleans, LIKE, IN lists

        /// <summary> No boolean value type: predicates and bit values are converted by position (see DbDialect.BoolValues) </summary>
        internal override bool BoolValues => false;

        /// <summary> CAST(1 AS bit) / CAST(0 AS bit) as a value, 1 = 1 / 1 = 0 as a predicate </summary>
        internal override void BoolLiteral(ref DbSqlWriter w, bool value, bool predicate)
        {
            if (predicate)
                w.Append(value ? "1 = 1" : "1 = 0");
            else
                w.Append(value ? "CAST(1 AS bit)" : "CAST(0 AS bit)");
        }

        /// <summary> CASE WHEN p THEN CAST(1 AS bit) WHEN NOT (p) THEN CAST(0 AS bit) END (NULL stays NULL) </summary>
        internal override void PredicateValue(ref DbSqlWriter w, DbExprNode predicate)
        {
            w.Append("CASE WHEN ");
            WritePredicateNode(ref w, predicate);
            w.Append(" THEN CAST(1 AS bit) WHEN NOT (");
            WritePredicateNode(ref w, predicate);
            w.Append(") THEN CAST(0 AS bit) END");
        }

        void WritePredicateNode(ref DbSqlWriter w, DbExprNode n) => WritePredicate(ref w, n);

        /// <summary> IS [NOT] DISTINCT FROM and the search primitives render predicates </summary>
        internal override bool FunctionIsPredicate(DbSqlFunction function) => function is DbSqlFunction.NullSafeEqual or DbSqlFunction.NullSafeNotEqual
            or DbSqlFunction.Contains or DbSqlFunction.StartsWith or DbSqlFunction.EndsWith or DbSqlFunction.Between or DbSqlFunction.Like or DbSqlFunction.Regex;

        /// <summary> [Enabled] = 1 / [Enabled] = 0 </summary>
        public override void BoolPredicate(ref DbSqlWriter w, in DbExprArg value, bool negate, DbExprWriter writeArg)
        {
            WriteOperand(ref w, value.Node, 5);
            w.Append(negate ? " = 0" : " = 1");
        }

        /// <summary> SQL Server has no default LIKE escape: the portable backslash is declared </summary>
        internal override String LikeEscapeClause => " ESCAPE '\\'";

        /// <summary> IN (@p0, @p1, ...) (bucketed, padded with the last value) </summary>
        public override void InList(ref DbSqlWriter w, int firstParameter, int count, bool not)
        {
            w.Append(not ? "NOT IN (" : "IN (");
            for (var i = 0; i < count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                Parameter(ref w, firstParameter + i);
            }
            w.Append(')');
        }

        /// <summary>
        /// The JSON form of a long list: (SELECT [v] FROM OPENJSON(@p0) WITH ([v] type '$')) - text values get the column's collation
        /// (an OPENJSON column has the database default collation)
        /// </summary>
        void JsonSet(ref DbSqlWriter w, int index, char marker, in DbColumnType type)
        {
            if (type.Kind == DbTypeKind.Custom && String.Equals(type.Custom, DbRoundtrip.Variant, StringComparison.OrdinalIgnoreCase))
            {
                // a [DbRoundtrip] decimal (sql_variant): each number as a decimal of its own scale, exact (a C# decimal has at most 29 digits:
                // up to 10 integer digits fit decimal(38,28), up to 20 decimal(38,18), the rest decimal(38,9))
                w.Append("(SELECT CASE WHEN [n] <= 10 THEN CAST(CAST([v] AS decimal(38,28)) AS sql_variant) WHEN [n] <= 20 THEN CAST(CAST([v] AS decimal(38,18)) AS sql_variant)");
                w.Append(" ELSE CAST(CAST([v] AS decimal(38,9)) AS sql_variant) END FROM (SELECT [v], CHARINDEX('.', [v] + '.') - 1 - CASE WHEN LEFT([v], 1) = '-' THEN 1 ELSE 0 END AS [n] FROM OPENJSON(");
                if (index < 0)
                    w.Append(marker);
                else
                    Parameter(ref w, index);
                w.Append(") WITH ([v] varchar(64) '$')) sw_l)");
                return;
            }
            w.Append("(SELECT [v]");
            var k = type.Kind;
            var text = k is DbTypeKind.String or DbTypeKind.FixedString or DbTypeKind.Text or DbTypeKind.Enum;
            if (text && CollationOf(type) is { } c)
            {
                w.Append(" COLLATE ");
                w.Append(c);
            }
            w.Append(" FROM OPENJSON(");
            if (index < 0)
                w.Append(marker);
            else
                Parameter(ref w, index);
            w.Append(") WITH ([v] ");
            if (text)
                w.Append("nvarchar(max)");
            else
                TypeName(ref w, type, false);
            w.Append(" '$'))");
        }

        internal override void WriteInList(ref DbSqlWriter w, DbInListNode l)
        {
            if (!l.Json)
            {
                base.WriteInList(ref w, l);
                return;
            }
            WriteOperand(ref w, l.Value, 5);
            w.Append(l.Not ? " NOT IN " : " IN ");
            JsonSet(ref w, l.FirstParameter, '\0', l.Value.Type.Kind == DbTypeKind.Default ? new DbColumnType(DbTypeKind.String, 255) : l.Value.Type);
        }

        internal override void RawInList(ref DbSqlWriter w, int bucket, DbListMode mode, in DbColumnType elementType, char marker)
        {
            if (bucket == 0)
            {
                w.Append("(SELECT NULL WHERE 1 = 0)");
                return;
            }
            if (mode == DbListMode.Json)
            {
                JsonSet(ref w, -1, marker, elementType);
                return;
            }
            base.RawInList(ref w, bucket, DbListMode.Bucket, elementType, marker);
        }

        #endregion//Expressions

        #region SELECT

        /// <summary>
        /// SELECT [DISTINCT] [TOP (@n)] list FROM [s].[t] [alias] [WITH (table hints / lock)] WHERE .. GROUP BY expressions .. HAVING ..
        /// ORDER BY .. [OFFSET @s ROWS FETCH NEXT @n ROWS ONLY] [query hints]; the Exists form is
        /// SELECT CAST(CASE WHEN EXISTS(SELECT 1 FROM ...) THEN 1 ELSE 0 END AS bit)
        /// </summary>
        public override void WriteSelect(ref DbSqlWriter w, DbSelectModel select)
        {
            ArgumentNullException.ThrowIfNull(select);
            PartitionChecks(ref w, select);
            if (select.SubQuery == DbSubQueryKind.Exists)
            {
                w.Append("SELECT CAST(CASE WHEN EXISTS(");
                SelectCore(ref w, select, true);
                w.Append(") THEN 1 ELSE 0 END AS bit)");
                QueryHints(ref w, select);
                return;
            }
            SelectCore(ref w, select, false);
            QueryHints(ref w, select);
        }

        internal override void WriteSubSelect(ref DbSqlWriter w, DbSelectModel select) => SelectCore(ref w, select, true);

        /// <summary>
        /// The text in the error a selection of a partition that doesn't exist raises (MsSqlDbProvider.Classify: PartitionMissing)
        /// </summary>
        internal const String PartitionMissingMarker = "sw_partition_missing";

        /// <summary>
        /// A selection of named partitions (top level selects): SQL Server has no partition names, a name is a range of the partition
        /// function, so a statement before the select fails like MySql / PostgreSql do for an unknown partition:
        /// IF NOT EXISTS (the upper bound is a boundary of the function) THROW 50000, N'sw_partition_missing p20260101', 1;
        /// (pmax: the function declares an overflow). Run before the select: deterministic, unlike a check inside the query.
        /// </summary>
        void PartitionChecks(ref DbSqlWriter w, DbSelectModel m)
        {
            if (m.Partitions == null || m.Partitions.Count == 0 || m.TableDef?.Partitioning is not DbRangePartitioning rp)
                return;
            var pf = MsSqlPartitions.Function(m.Table.Name, rp);
            foreach (var name in m.Partitions)
            {
                if (name == "pmax")
                {
                    if (rp.Overflow)
                        continue;
                    w.Append("THROW 50000, ");
                    NString(ref w, String.Concat(PartitionMissingMarker, " ", name));
                    w.Append(", 1; ");
                    continue;
                }
                if (!MsSqlPartitions.TryRange(name, rp.Interval, rp.Step, out _, out var hi))
                    continue;
                w.Append("IF NOT EXISTS (SELECT 1 FROM sys.partition_range_values v JOIN sys.partition_functions f ON f.function_id = v.function_id WHERE f.name = ");
                NString(ref w, pf);
                w.Append(" AND CAST(v.value AS ");
                TypeName(ref w, ColumnOf(m.TableDef, rp).Type, false);
                w.Append(") = ");
                Literal(ref w, hi);
                w.Append(") THROW 50000, ");
                NString(ref w, String.Concat(PartitionMissingMarker, " ", name));
                w.Append(", 1; ");
            }
        }

        static void QueryHints(ref DbSqlWriter w, DbSelectModel m)
        {
            if (m.Hints == null)
                return;
            foreach (var h in m.Hints)
                if (h.Placement == DbHintPlacement.Query)
                {
                    w.Append(' ');
                    w.Append(h.Text);
                }
        }

        void SelectCore(ref DbSqlWriter w, DbSelectModel m, bool nested)
        {
            var skip = m.SkipParameter != null;
            w.Append("SELECT ");
            if (m.Distinct)
                w.Append("DISTINCT ");
            if (!skip)
            {
                if (m.LimitLiteral != null)
                {
                    w.Append("TOP (");
                    w.Append(m.LimitLiteral.Value);
                    w.Append(") ");
                }
                else if (m.LimitParameter != null)
                {
                    w.Append("TOP (");
                    Parameter(ref w, m.LimitParameter.Value);
                    w.Append(") ");
                }
            }
            if (m.SubQuery == DbSubQueryKind.Exists)
                w.Append('1');
            else
                List(ref w, m.Columns);
            w.Append(" FROM ");
            if (m.Partitions != null && m.Partitions.Count > 0)
            {
                var names = new String[m.Partitions.Count];
                for (var i = 0; i < names.Length; ++i)
                    names[i] = m.Partitions[i];
                PartitionSelection(ref w, m.Table, m.TableDef, names);
            }
            else
                w.Table(m.Table);
            if (m.Alias != null)
            {
                w.Append(' ');
                w.Append(m.Alias);
            }
            var lockMode = m.Lock;
            if (lockMode == DbLockMode.None && m.TxMode == DbTxMode.Locked && m.SubQuery == DbSubQueryKind.None)
                lockMode = DbLockMode.ForUpdate;
            if (lockMode != DbLockMode.None && !nested)
            {
                w.Append(' ');
                Lock(ref w, lockMode);
            }
            if (m.Hints != null)
                foreach (var h in m.Hints)
                    if (h.Placement == DbHintPlacement.Table)
                    {
                        w.Append(' ');
                        w.Append(h.Text);
                    }
            if (m.Where != null)
            {
                w.Append(" WHERE ");
                WritePredicate(ref w, m.Where);
            }
            var group = m.GroupByTerms ?? m.GroupBy;
            if (group != null && group.Count > 0)
            {
                w.Append(" GROUP BY ");
                List(ref w, group);
            }
            if (m.Having != null)
            {
                w.Append(" HAVING ");
                WritePredicate(ref w, m.Having);
            }
            // ORDER BY in a sub query is only allowed with TOP / OFFSET (and means nothing without them)
            var limited = skip || m.LimitLiteral != null || m.LimitParameter != null;
            if (!nested || limited)
                Order(ref w, m.OrderBy, skip);
            if (skip)
            {
                w.Append(" OFFSET ");
                Parameter(ref w, m.SkipParameter.Value);
                w.Append(" ROWS");
                if (m.LimitParameter != null || m.LimitLiteral != null)
                {
                    w.Append(" FETCH NEXT ");
                    if (m.LimitParameter != null)
                        Parameter(ref w, m.LimitParameter.Value);
                    else
                        w.Append(m.LimitLiteral.Value);
                    w.Append(" ROWS ONLY");
                }
            }
        }

        void List(ref DbSqlWriter w, IReadOnlyList<DbExprNode> nodes)
        {
            for (var i = 0; i < nodes.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                WriteExpression(ref w, nodes[i]);
            }
        }

        /// <summary>
        /// ORDER BY terms; required: OFFSET needs an ORDER BY (ORDER BY (SELECT NULL) when none is given; the core orders paged selects)
        /// </summary>
        void Order(ref DbSqlWriter w, IReadOnlyList<(DbExprNode Term, bool Descending)> order, bool required)
        {
            if (order == null || order.Count == 0)
            {
                if (required)
                    w.Append(" ORDER BY (SELECT NULL)");
                return;
            }
            w.Append(" ORDER BY ");
            for (var i = 0; i < order.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                OrderTerm(ref w, new DbExprArg(order[i].Term), order[i].Descending, ArgWriter);
            }
        }

        /// <summary>
        /// Row locks as table hints after the table: ForUpdate WITH (UPDLOCK, ROWLOCK) (U locks held to the end of the transaction), SkipLocked
        /// WITH (UPDLOCK, ROWLOCK, READPAST), NoWait WITH (UPDLOCK, ROWLOCK, NOWAIT), ForShare WITH (HOLDLOCK, ROWLOCK) (serializable range
        /// locks: stronger than FOR SHARE)
        /// </summary>
        public override void Lock(ref DbSqlWriter w, DbLockMode mode)
        {
            switch (mode)
            {
                case DbLockMode.ForUpdate:
                    w.Append("WITH (UPDLOCK, ROWLOCK)");
                    return;
                case DbLockMode.ForUpdateSkipLocked:
                    w.Append("WITH (UPDLOCK, ROWLOCK, READPAST)");
                    return;
                case DbLockMode.ForUpdateNoWait:
                    w.Append("WITH (UPDLOCK, ROWLOCK, NOWAIT)");
                    return;
                case DbLockMode.ForShare:
                    w.Append("WITH (HOLDLOCK, ROWLOCK)");
                    return;
            }
        }

        /// <summary> Not used: paging is part of the SELECT shape (TOP / OFFSET FETCH) </summary>
        public override void Limit(ref DbSqlWriter w, int? limitParameter, int? skipParameter) => throw new NotSupportedException("MsSqlDialect renders paging in WriteSelect");

        /// <summary> Not used: upserts are MERGE statements (WriteWrite) </summary>
        public override void UpsertTail(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbMergeColumn> merges) => throw new NotSupportedException("MsSqlDialect renders upserts as MERGE in WriteWrite");

        /// <summary>
        /// A selection of partitions: a derived table with the ranges of the names as a predicate on the partition column
        /// (SELECT * FROM [s].[t] WHERE ([Time] &gt;= '...' AND [Time] &lt; '...') OR ...) AS [t]. The overflow partition "pmax" is the
        /// range above the highest boundary of the table's partition function.
        /// </summary>
        public override void PartitionSelection(ref DbSqlWriter w, DbTableRef table, DbTableDef def, ReadOnlySpan<String> partitions)
        {
            var rp = def?.Partitioning as DbRangePartitioning ?? throw new DbDefinitionException(String.Concat("Partition selection on SQL Server needs the range partitioning of ", table.Quoted, " (a bound table)"), null);
            var col = ColumnName(def, rp);
            w.Append("(SELECT * FROM ");
            w.Table(table);
            w.Append(" WHERE ");
            for (var i = 0; i < partitions.Length; ++i)
            {
                if (i > 0)
                    w.Append(" OR ");
                var name = partitions[i];
                w.Append('(');
                if (name == "pmax")
                {
                    QuoteIdentifier(ref w, col.AsSpan());
                    w.Append(" >= (SELECT MAX(CAST(v.value AS ");
                    TypeName(ref w, ColumnOf(def, rp).Type, false);
                    w.Append(")) FROM sys.partition_range_values v JOIN sys.partition_functions f ON f.function_id = v.function_id WHERE f.name = ");
                    NString(ref w, MsSqlPartitions.Function(table.Name, rp));
                    w.Append(')');
                }
                else if (MsSqlPartitions.TryRange(name, rp.Interval, rp.Step, out var lo, out var hi))
                {
                    // the first partition holds everything below the lowest boundary (like MySql's first range), not only its own range:
                    // its lower bound applies unless its upper bound is the lowest boundary of the function
                    w.Append('(');
                    QuoteIdentifier(ref w, col.AsSpan());
                    w.Append(" >= ");
                    Literal(ref w, lo);
                    w.Append(" OR ");
                    Literal(ref w, hi);
                    w.Append(" <= (SELECT MIN(CAST(v.value AS ");
                    TypeName(ref w, ColumnOf(def, rp).Type, false);
                    w.Append(")) FROM sys.partition_range_values v JOIN sys.partition_functions f ON f.function_id = v.function_id WHERE f.name = ");
                    NString(ref w, MsSqlPartitions.Function(table.Name, rp));
                    w.Append(")) AND ");
                    QuoteIdentifier(ref w, col.AsSpan());
                    w.Append(" < ");
                    Literal(ref w, hi);
                }
                else
                    throw new DbStatementException(String.Concat("The partition ", name, " of ", table.Quoted, " doesn't exist"), null, DbErrorKind.PartitionMissing, null, null, table, null);
                w.Append(')');
            }
            w.Append(") AS ");
            QuoteIdentifier(ref w, table.Name.AsSpan());
        }

        static DbColumnDef ColumnOf(DbTableDef def, DbRangePartitioning rp) => def.ByMember[def.Map.Find(rp.Member).Index];

        static String ColumnName(DbTableDef def, DbRangePartitioning rp) => ColumnOf(def, rp).Name;

        #endregion//SELECT

        #region Writes

        void ColumnList(ref DbSqlWriter w, DbTableDef t, in DbColumnSet cols, String prefix)
        {
            var first = true;
            foreach (var c in t.Columns)
            {
                if (!cols.Contains(c.Member.Index))
                    continue;
                if (!first)
                    w.Append(", ");
                first = false;
                if (prefix != null)
                    w.Append(prefix);
                QuoteIdentifier(ref w, c.Name.AsSpan());
            }
        }

        int ColumnCount(DbTableDef t, in DbColumnSet cols)
        {
            var n = 0;
            foreach (var c in t.Columns)
                if (cols.Contains(c.Member.Index))
                    ++n;
            return n;
        }

        void KeyMatch(ref DbSqlWriter w, DbTableDef t, in DbColumnSet target, String a, String b)
        {
            var first = true;
            if (target.IsEmpty)
                foreach (var k in t.PrimaryKey)
                {
                    if (!first)
                        w.Append(" AND ");
                    first = false;
                    Match(ref w, k, a, b);
                }
            else
                foreach (var c in t.Columns)
                {
                    if (!target.Contains(c.Member.Index))
                        continue;
                    if (!first)
                        w.Append(" AND ");
                    first = false;
                    Match(ref w, c, a, b);
                }
        }

        void Match(ref DbSqlWriter w, DbColumnDef c, String a, String b)
        {
            w.Append(a);
            QuoteIdentifier(ref w, c.Name.AsSpan());
            w.Append(" = ");
            w.Append(b);
            QuoteIdentifier(ref w, c.Name.AsSpan());
        }

        /// <summary>
        /// (VALUES (@p0, @p1), (@p2, @p3)) AS s ([a], [b]) - the rows as a derived table (upserts, insert ignore, ordered inserts); withRowNumber:
        /// a last column [sw_rn] with the input position (0, 1, ...)
        /// </summary>
        void ValuesSource(ref DbSqlWriter w, DbWriteModel m, bool withRowNumber)
        {
            var t = m.Table;
            if (m.Stage != null)
            {
                // (the stage table has exactly these columns)
                w.Append(m.Stage);
                w.Append(" AS s");
                return;
            }
            w.Append("(");
            if (m.Source != null)
                WriteSelect(ref w, m.Source);
            else
            {
                w.Append("VALUES ");
                var n = ColumnCount(t, m.Columns);
                var rows = Math.Max(1, m.Rows);
                var p = 0;
                for (var r = 0; r < rows; ++r)
                {
                    if (r > 0)
                        w.Append(", ");
                    w.Append('(');
                    for (var i = 0; i < n; ++i)
                    {
                        if (i > 0)
                            w.Append(", ");
                        Parameter(ref w, p++);
                    }
                    if (withRowNumber)
                    {
                        w.Append(", ");
                        w.Append(r);
                    }
                    w.Append(')');
                }
            }
            w.Append(") AS s (");
            ColumnList(ref w, t, m.Columns, null);
            if (withRowNumber)
                w.Append(", [sw_rn]");
            w.Append(')');
        }

        /// <summary>
        /// INSERT / INSERT ignore / MERGE upsert / UPDATE / DELETE (CTE for a limit) / KeepFirst delete
        /// </summary>
        public override void WriteWrite(ref DbSqlWriter w, DbWriteModel write)
        {
            ArgumentNullException.ThrowIfNull(write);
            if (write.ListRows)
                throw new NotSupportedException("SQL Server has no list parameter rows (DbCapabilities.ListParameters is false)");
            switch (write.Kind)
            {
                case DbWriteKind.Insert:
                    Insert(ref w, write);
                    return;
                case DbWriteKind.InsertIgnore:
                    InsertIgnore(ref w, write);
                    return;
                case DbWriteKind.Upsert:
                    Merge(ref w, write);
                    return;
                case DbWriteKind.Update:
                    Update(ref w, write);
                    return;
                case DbWriteKind.Delete:
                    Delete(ref w, write);
                    return;
            }
            throw new ArgumentOutOfRangeException(nameof(write), write.Kind, "Unknown write kind");
        }

        void Output(ref DbSqlWriter w, DbWriteModel m)
        {
            if (m.Returning.IsEmpty && !m.ReturnInserted)
                return;
            w.Append(" OUTPUT ");
            if (!m.Returning.IsEmpty)
            {
                ColumnList(ref w, m.Table, m.Returning, "inserted.");
                if (m.ReturnInserted)
                    w.Append(", ");
            }
            if (m.ReturnInserted)
                w.Append(UpsertInsertedFlag);
        }

        /// <summary>
        /// INSERT INTO [s].[t] ([a], [b]) [OUTPUT inserted.[Id]] VALUES (@p0, @p1), ...;
        /// several rows that return identities: INSERT INTO [s].[t] ([a], [b]) OUTPUT inserted.[Id] SELECT [a], [b] FROM (VALUES (@p0, @p1, 0),
        /// (@p2, @p3, 1)) AS s ([a], [b], [sw_rn]) ORDER BY [sw_rn] (INSERT ... SELECT ... ORDER BY assigns the identities in that order; the
        /// OUTPUT order is undefined, the core sorts the returned ids)
        /// </summary>
        void Insert(ref DbSqlWriter w, DbWriteModel m)
        {
            var t = m.Table;
            w.Append("INSERT INTO ");
            w.Table(t.Ref);
            w.Append(" (");
            ColumnList(ref w, t, m.Columns, null);
            w.Append(')');
            Output(ref w, m);
            if (m.Source != null)
            {
                w.Append(' ');
                WriteSelect(ref w, m.Source);
                return;
            }
            if (m.Rows > 1 && !m.Returning.IsEmpty)
            {
                w.Append(" SELECT ");
                ColumnList(ref w, t, m.Columns, "s.");
                w.Append(" FROM ");
                ValuesSource(ref w, m, true);
                w.Append(" ORDER BY s.[sw_rn]");
                return;
            }
            w.Append(" VALUES ");
            var n = ColumnCount(t, m.Columns);
            var rows = Math.Max(1, m.Rows);
            var p = 0;
            for (var r = 0; r < rows; ++r)
            {
                if (r > 0)
                    w.Append(", ");
                w.Append('(');
                for (var i = 0; i < n; ++i)
                {
                    if (i > 0)
                        w.Append(", ");
                    Parameter(ref w, p++);
                }
                w.Append(')');
            }
        }

        /// <summary>
        /// INSERT INTO [s].[t] (cols) [OUTPUT ...] SELECT s.cols FROM (VALUES ...) AS s (cols) WHERE NOT EXISTS (SELECT 1 FROM [s].[t] t WITH
        /// (UPDLOCK, HOLDLOCK) WHERE t.[pk] = s.[pk]) AND NOT EXISTS (... each unique index ...) - the row is skipped when ANY unique key exists
        /// (MySql INSERT IGNORE / PostgreSql ON CONFLICT DO NOTHING); the range locks keep a concurrent insert of the same key out
        /// </summary>
        void InsertIgnore(ref DbSqlWriter w, DbWriteModel m)
        {
            var t = m.Table;
            w.Append("INSERT INTO ");
            w.Table(t.Ref);
            w.Append(" (");
            ColumnList(ref w, t, m.Columns, null);
            w.Append(')');
            Output(ref w, m);
            w.Append(" SELECT ");
            ColumnList(ref w, t, m.Columns, "s.");
            w.Append(" FROM ");
            var any = false;
            var pk = t.PrimaryKey.Count > 0 && AllIn(t.PrimaryKey, t, m.Columns);
            if (pk && m.Source == null && m.Rows > 1)
            {
                // rows with the same key in the input: the first one (input order) is inserted, the others ignored like an existing row
                // (MySql INSERT IGNORE / PostgreSql ON CONFLICT DO NOTHING behave the same)
                w.Append("(SELECT s.*, ROW_NUMBER() OVER (PARTITION BY ");
                for (var i = 0; i < t.PrimaryKey.Count; ++i)
                {
                    if (i > 0)
                        w.Append(", ");
                    w.Append("s.");
                    QuoteIdentifier(ref w, t.PrimaryKey[i].Name.AsSpan());
                }
                w.Append(" ORDER BY s.[sw_rn]) AS [sw_k] FROM ");
                ValuesSource(ref w, m, true);
                w.Append(") AS s WHERE s.[sw_k] = 1");
                any = true;
            }
            else
                ValuesSource(ref w, m, false);
            if (pk)
            {
                w.Append(any ? " AND NOT EXISTS (SELECT 1 FROM " : " WHERE NOT EXISTS (SELECT 1 FROM ");
                w.Table(t.Ref);
                w.Append(" t WITH (UPDLOCK, HOLDLOCK) WHERE ");
                KeyMatch(ref w, t, default, "t.", "s.");
                w.Append(')');
                any = true;
            }
            foreach (var ix in t.Indices)
            {
                if (!ix.Unique || ix.Where != null)
                    continue;
                var cols = new List<DbColumnDef>(ix.Columns.Count);
                foreach (var ic in ix.Columns)
                    foreach (var c in t.Columns)
                        if (String.Equals(c.Name, ic.Column, StringComparison.OrdinalIgnoreCase))
                            cols.Add(c);
                if (cols.Count != ix.Columns.Count || !AllIn(cols, t, m.Columns))
                    continue;
                w.Append(any ? " AND NOT EXISTS (SELECT 1 FROM " : " WHERE NOT EXISTS (SELECT 1 FROM ");
                any = true;
                w.Table(t.Ref);
                w.Append(" t WITH (UPDLOCK, HOLDLOCK) WHERE ");
                for (var i = 0; i < cols.Count; ++i)
                {
                    if (i > 0)
                        w.Append(" AND ");
                    Match(ref w, cols[i], "t.", "s.");
                }
                w.Append(')');
            }
            if (m.Stage != null)
                w.Append(" OPTION (LOOP JOIN)");
        }

        static bool AllIn(IReadOnlyList<DbColumnDef> key, DbTableDef t, in DbColumnSet cols)
        {
            foreach (var k in key)
                if (k.Member == null || !cols.Contains(k.Member.Index))
                    return false;
            return true;
        }

        /// <summary>
        /// MERGE [s].[t] WITH (HOLDLOCK) AS t USING (VALUES (@p0, @p1)) AS s ([k], [v]) ON t.[k] = s.[k]
        /// WHEN MATCHED THEN UPDATE SET [v] = s.[v], [n] = COALESCE(t.[n], 0) + COALESCE(s.[n], 0), ...
        /// WHEN NOT MATCHED THEN INSERT ([k], [v]) VALUES (s.[k], s.[v]) [OUTPUT inserted.[Id], CAST(CASE WHEN $action = 'INSERT' ...)];
        /// HOLDLOCK makes the MERGE race free (without it two sessions can both "not match" and collide). The DbMergeOp rules use the old row
        /// t. and the incoming row s. (GREATEST / LEAST ignore NULL on SQL Server 2022 like PostgreSql: no COALESCE guard).
        /// </summary>
        void Merge(ref DbSqlWriter w, DbWriteModel m)
        {
            var t = m.Table;
            w.Append("MERGE ");
            w.Table(t.Ref);
            w.Append(" WITH (HOLDLOCK) AS t USING ");
            ValuesSource(ref w, m, false);
            w.Append(" ON ");
            // a key that isn't written (a generated identity) can't match an existing row: always an insert (ON CONFLICT never fires either)
            var target = m.ConflictTarget.IsEmpty ? null : new List<DbColumnDef>();
            if (target != null)
                foreach (var c in t.Columns)
                    if (m.ConflictTarget.Contains(c.Member.Index))
                        target.Add(c);
            if (AllIn(target ?? t.PrimaryKey, t, m.Columns))
                KeyMatch(ref w, t, m.ConflictTarget, "t.", "s.");
            else
                w.Append("1 = 0");
            var n = 0;
            if (m.Merges != null)
                foreach (var mc in m.Merges)
                {
                    if (mc.Op == DbMergeOp.Keep)
                        continue;
                    w.Append(n++ == 0 ? " WHEN MATCHED THEN UPDATE SET " : ", ");
                    MergeExpression(ref w, mc);
                }
            w.Append(" WHEN NOT MATCHED THEN INSERT (");
            ColumnList(ref w, t, m.Columns, null);
            w.Append(") VALUES (");
            ColumnList(ref w, t, m.Columns, "s.");
            w.Append(')');
            Output(ref w, m);
            // seeks by key (and their range locks), never a scan of the target: HOLDLOCK would lock all of it
            if (m.Stage != null)
                w.Append(" OPTION (LOOP JOIN)");
            w.Append(';');
        }

        /// <summary> [c] = new value by the DbMergeOp rule, the old row t., the incoming row s. </summary>
        public override void MergeExpression(ref DbSqlWriter w, in DbMergeColumn merge) => MergeExpressionCore(ref w, merge, "t.", "s.", false, false);

        /// <summary>
        /// Add / Sub -> CAST(COALESCE(SUM(c), 0) AS type), Min / Max -> MIN / MAX(NULLIF(c, default)), the others MAX(c) (no ANY_VALUE)
        /// </summary>
        public override void MergeAggregate(ref DbSqlWriter w, in DbMergeColumn merge) => MergeAggregateCore(ref w, merge, "MAX");

        /// <summary> RETURNING-like: OUTPUT inserted.[Id] </summary>
        public override DbIdentityStrategy IdentityStrategy => DbIdentityStrategy.Returning;

        /// <summary> MERGE's $action tells insert and update apart exactly (no ambiguous unchanged rows) </summary>
        internal override String UpsertInsertedFlag => "CAST(CASE WHEN $action = 'INSERT' THEN 1 ELSE 0 END AS bit)";

        void Set(ref DbSqlWriter w, DbWriteModel m)
        {
            var s = m.Set;
            for (var i = 0; i < s.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                w.Append(s[i].Column.Quoted);
                w.Append(" = ");
                WriteExpression(ref w, s[i].Value);
            }
        }

        /// <summary>
        /// WITH c AS (SELECT TOP (@n) * FROM [s].[t] WHERE .. ORDER BY ..) - the rows of a write with a limit (UPDATE / DELETE through the CTE)
        /// </summary>
        void LimitCte(ref DbSqlWriter w, DbWriteModel m)
        {
            w.Append("WITH [sw_c] AS (SELECT TOP (");
            Parameter(ref w, m.LimitParameter.Value);
            w.Append(") * FROM ");
            w.Table(m.Table.Ref);
            if (m.Where != null)
            {
                w.Append(" WHERE ");
                WritePredicate(ref w, m.Where);
            }
            Order(ref w, m.Order, false);
            w.Append(") ");
        }

        /// <summary> UPDATE [s].[t] SET .. WHERE ..; with a limit: WITH [sw_c] AS (SELECT TOP (@n) * ...) UPDATE [sw_c] SET .. </summary>
        void Update(ref DbSqlWriter w, DbWriteModel m)
        {
            if (m.LimitParameter != null)
            {
                LimitCte(ref w, m);
                w.Append("UPDATE [sw_c] SET ");
                Set(ref w, m);
                return;
            }
            w.Append("UPDATE ");
            w.Table(m.Table.Ref);
            w.Append(" SET ");
            Set(ref w, m);
            if (m.Where != null)
            {
                w.Append(" WHERE ");
                WritePredicate(ref w, m.Where);
            }
        }

        /// <summary> DELETE FROM [s].[t] WHERE ..; with a limit: WITH [sw_c] AS (SELECT TOP (@n) * ...) DELETE FROM [sw_c] </summary>
        void Delete(ref DbSqlWriter w, DbWriteModel m)
        {
            if (m.KeepFirst != null)
            {
                KeepFirst(ref w, m);
                return;
            }
            if (m.LimitParameter != null)
            {
                LimitCte(ref w, m);
                w.Append("DELETE FROM [sw_c]");
                return;
            }
            w.Append("DELETE FROM ");
            w.Table(m.Table.Ref);
            if (m.Where != null)
            {
                w.Append(" WHERE ");
                WritePredicate(ref w, m.Where);
            }
        }

        /// <summary>
        /// DELETE b FROM [s].[t] b JOIN (SELECT pk, ROW_NUMBER() OVER (PARTITION BY .. ORDER BY ..) AS rn FROM [s].[t] WHERE ..) r ON b.pk = r.pk
        /// WHERE r.rn &gt; n
        /// </summary>
        void KeepFirst(ref DbSqlWriter w, DbWriteModel m)
        {
            var t = m.Table;
            var k = m.KeepFirst.Value;
            w.Append("DELETE b FROM ");
            w.Table(t.Ref);
            w.Append(" b JOIN (SELECT ");
            for (var i = 0; i < t.PrimaryKey.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                QuoteIdentifier(ref w, t.PrimaryKey[i].Name.AsSpan());
            }
            w.Append(", ROW_NUMBER() OVER (");
            if (k.Group != null)
            {
                w.Append("PARTITION BY ");
                WriteExpression(ref w, k.Group);
                w.Append(' ');
            }
            w.Append("ORDER BY ");
            for (var i = 0; i < k.Order.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                OrderTerm(ref w, new DbExprArg(k.Order[i].Term), k.Order[i].Descending, ArgWriter);
            }
            KeepFirstTieBreak(ref w, t, k.Order);
            w.Append(") AS rn FROM ");
            w.Table(t.Ref);
            if (m.Where != null)
            {
                w.Append(" WHERE ");
                WritePredicate(ref w, m.Where);
            }
            w.Append(") r ON ");
            KeyMatch(ref w, t, default, "b.", "r.");
            w.Append(" WHERE r.rn > ");
            w.Append(k.N);
        }

        #endregion//Writes

        #region Sessions and transactions

        /// <summary>
        /// Nothing: SqlClient's login sets ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, CONCAT_NULL_YIELDS_NULL, QUOTED_IDENTIFIER ON; XACT_ABORT stays
        /// OFF (ON would doom the whole transaction on any error, nested BeginAsync savepoints could never roll back). The lock wait is sent by
        /// the first statement of each session (the pool resets it: <see cref="LockWaitResetByPool"/>).
        /// </summary>
        public override void SessionPrologue(ref DbSqlWriter w, DbParams p) { }

        /// <summary> sp_reset_connection sets LOCK_TIMEOUT back to -1 on every reuse </summary>
        internal override bool LockWaitResetByPool => true;

        /// <summary>
        /// SET TRANSACTION ISOLATION LEVEL READ COMMITTED (Default, Locked: with READ_COMMITTED_SNAPSHOT readers never wait) / SNAPSHOT /
        /// SERIALIZABLE; BEGIN TRANSACTION (the isolation is session scoped on SQL Server: EndTransaction restores it)
        /// </summary>
        public override void BeginTransaction(ref DbSqlWriter w, DbTxMode mode)
        {
            w.Append("SET TRANSACTION ISOLATION LEVEL ");
            w.Append(mode switch
            {
                DbTxMode.Snapshot => "SNAPSHOT",
                DbTxMode.Serializable => "SERIALIZABLE",
                _ => "READ COMMITTED",
            });
            w.Append("; BEGIN TRANSACTION");
        }

        /// <summary>
        /// COMMIT TRANSACTION / IF @@TRANCOUNT &gt; 0 ROLLBACK TRANSACTION (after a deadlock or a severe error the server rolled back already),
        /// then SET TRANSACTION ISOLATION LEVEL READ COMMITTED after a Snapshot / Serializable transaction (session scoped)
        /// </summary>
        public override void EndTransaction(ref DbSqlWriter w, bool commit, DbTxMode mode)
        {
            w.Append(commit ? "COMMIT TRANSACTION" : "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION");
            if (mode is DbTxMode.Snapshot or DbTxMode.Serializable)
                w.Append("; SET TRANSACTION ISOLATION LEVEL READ COMMITTED");
        }

        /// <summary> SAVE TRANSACTION [n] / (no release: nothing is sent) / IF XACT_STATE() = 1 ROLLBACK TRANSACTION [n] </summary>
        public override void Savepoint(ref DbSqlWriter w, String name, DbSavepointOp op)
        {
            switch (op)
            {
                case DbSavepointOp.Create:
                    w.Append("SAVE TRANSACTION ");
                    QuoteIdentifier(ref w, name.AsSpan());
                    return;
                case DbSavepointOp.Release:
                    return;
                default:
                    w.Append("IF XACT_STATE() = 1 ROLLBACK TRANSACTION ");
                    QuoteIdentifier(ref w, name.AsSpan());
                    return;
            }
        }

        /// <summary>
        /// SET name value (a T-SQL SET option: SET DATEFIRST 1, SET LANGUAGE ...): a number as is, else a string literal. Reverting (null) sends
        /// nothing meaningful on SQL Server: the pool resets every SET option when the connection is reused, so the revert is SET name DEFAULT
        /// only where the option knows it.
        /// </summary>
        public override void SetSession(ref DbSqlWriter w, String name, String value)
        {
            ValidateIdentifier(name, "session setting");
            w.Append("SET ");
            w.Append(name);
            w.Append(' ');
            if (value == null)
            {
                w.Append("DEFAULT");
                return;
            }
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                w.Append(value);
            else
                NString(ref w, value);
        }

        /// <summary> SET LOCK_TIMEOUT ms (0 or less = wait forever, -1) </summary>
        internal override void LockWaitSetting(ref DbSqlWriter w, int seconds)
        {
            w.Append("SET LOCK_TIMEOUT ");
            w.Append(seconds <= 0 ? -1 : seconds * 1000);
        }

        /// <summary> Also #temp tables, SELECT ... INTO #t, sp_getapplock </summary>
        internal override bool ChangesSessionState(String text)
            => base.ChangesSessionState(text) || text.Contains("sp_getapplock", StringComparison.OrdinalIgnoreCase)
                || text.Contains("CREATE TABLE #", StringComparison.OrdinalIgnoreCase) || text.Contains("INTO #", StringComparison.OrdinalIgnoreCase);

        /// <summary> SET IDENTITY_INSERT [s].[t] ON before, OFF after (one table per session at a time; the identity moves past explicit ids by itself) </summary>
        public override void ExplicitIdentity(ref DbSqlWriter w, DbTableDef table, bool before)
        {
            if (table.Identity == null)
                return;
            w.Append("SET IDENTITY_INSERT ");
            w.Table(table.Ref);
            w.Append(before ? " ON" : " OFF");
        }

        /// <summary>
        /// SqlDataReader's typed getters throw SqlNullValueException on NULL: NOT NULL columns skip IsDBNull
        /// </summary>
        internal override bool NullReadThrows(System.Data.Common.DbDataReader r) => r is Microsoft.Data.SqlClient.SqlDataReader;

        /// <summary>
        /// SqlBatch reports the affected rows per command (SqlBatchCommand.RecordsAffected)
        /// </summary>
        internal override bool BatchAffected => true;

        /// <summary>
        /// SqlBulkCopy beats multi row INSERTs (at most 2100 parameters per statement, each statement text a costly compile) from a few hundred
        /// rows on (perf suite: 1k rows 6 ms vs 37 ms)
        /// </summary>
        internal override System.Reflection.MethodInfo BytesRead => MsSqlBytes.ReadMethod;

        internal override int StagedWriteRows => 500;

        internal override String StageName => "[#sw_stage]";

        internal override String StageClear => "TRUNCATE TABLE [#sw_stage]";

        internal override String StageDrop => "DROP TABLE IF EXISTS [#sw_stage]";

        internal override String StageCreate(DbTableDef table, in DbColumnSet columns)
        {
            var w = new DbSqlWriter(this, 256);
            try
            {
                // SELECT INTO: the types, collations and nullability of the target's columns
                w.Append("DROP TABLE IF EXISTS [#sw_stage]; SELECT TOP (0) ");
                ColumnList(ref w, table, columns, null);
                w.Append(", CAST(0 AS int) AS [sw_rn] INTO [#sw_stage] FROM ");
                w.Table(table.Ref);
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        internal override int NativeBulkThreshold => 256;

        /// <summary>
        /// SQL Server's time per row grows with the parameters of the statement: 1000 rows of 6 columns take 13 ms as statements of 50 rows
        /// (300 parameters), 18 ms of 100 and 35 ms of 350 (2100, the limit)
        /// </summary>
        internal override int ChunkParameters => 360;

        /// <summary> SET SHOWPLAN_XML ON / OFF (each alone in its batch): the estimated plan as one XML text, nothing runs </summary>
        internal override (String On, String Off)? PlanMode => ("SET SHOWPLAN_XML ON", "SET SHOWPLAN_XML OFF");

        /// <summary>
        /// @pN placeholders (outside '...' literals, [..] identifiers and comments) replaced by literals of the values: SHOWPLAN returns no plan
        /// for a parameterized RPC, and literals give the optimizer the actual values (the text is planned, never run)
        /// </summary>
        internal override String InlineValues(String text, Object[] values)
        {
            var w = new DbSqlWriter(this, text.Length + 16 * values.Length);
            try
            {
                for (var i = 0; i < text.Length; ++i)
                {
                    var c = text[i];
                    if (c == '\'' || c == '[')
                    {
                        // copy a literal / quoted identifier as is (doubled closing characters stay inside)
                        var close = c == '\'' ? '\'' : ']';
                        w.Append(c);
                        for (++i; i < text.Length; ++i)
                        {
                            w.Append(text[i]);
                            if (text[i] == close)
                            {
                                if (i + 1 < text.Length && text[i + 1] == close)
                                {
                                    w.Append(text[++i]);
                                    continue;
                                }
                                break;
                            }
                        }
                        continue;
                    }
                    if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
                    {
                        var e = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                        e = e < 0 ? text.Length : e + 2;
                        w.Append(text.AsSpan(i, e - i));
                        i = e - 1;
                        continue;
                    }
                    if (c == '@' && i + 2 < text.Length && text[i + 1] == 'p' && Char.IsAsciiDigit(text[i + 2]) && (i == 0 || !(Char.IsLetterOrDigit(text[i - 1]) || text[i - 1] == '@')))
                    {
                        var j = i + 2;
                        var n = 0;
                        while (j < text.Length && Char.IsAsciiDigit(text[j]))
                            n = n * 10 + (text[j++] - '0');
                        if (n < values.Length && (j >= text.Length || !(Char.IsLetterOrDigit(text[j]) || text[j] == '_')))
                        {
                            // text values are varchar parameters: an ASCII string as a varchar literal ('x', not N'x'), so the plan compares
                            // varchar with varchar as the real statement does (an nvarchar literal against a varchar column can plan an
                            // implicit conversion and a scan). Other strings keep N'' (a varchar literal could lose characters outside UTF-8
                            // databases)
                            if (values[n] is String sv && System.Text.Ascii.IsValid(sv))
                                w.Append(String.Concat("'", sv.Replace("'", "''"), "'"));
                            else
                                Literal(ref w, values[n]);
                            i = j - 1;
                            continue;
                        }
                    }
                    w.Append(c);
                }
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        /// <summary>
        /// A SqlBatch keeps executing the next commands after a statement error (XACT_ABORT OFF) and its commands are RPCs that may not begin /
        /// end a transaction (error 266): BEGIN / COMMIT are sent on their own, several writes are pipelined only in the batch's own transaction
        /// </summary>
        internal override bool BatchContinuesAfterError => true;

        /// <summary> CREATE SCHEMA / FUNCTION / VIEW must be alone in their batch: every DDL statement is sent on its own </summary>
        public override bool DdlNeedsSeparateBatches => true;

        /// <summary> EXEC [s].[name] @p0, @p1 (a stored procedure's result sets) </summary>
        internal override void CallRoutine(ref DbSqlWriter w, String schema, String name, int count, char marker)
        {
            w.Append("EXEC ");
            if (!String.IsNullOrEmpty(schema))
            {
                ValidateIdentifier(schema, "schema");
                QuoteIdentifier(ref w, schema.AsSpan());
                w.Append('.');
            }
            ValidateIdentifier(name, "routine");
            QuoteIdentifier(ref w, name.AsSpan());
            for (var i = 0; i < count; ++i)
            {
                w.Append(i == 0 ? " " : ", ");
                w.Append(marker);
            }
        }

        /// <summary> [ORDER BY (SELECT NULL)] OFFSET m ROWS FETCH NEXT m ROWS ONLY (the skip value first) </summary>
        internal override bool RawPaging(ref DbSqlWriter w, bool ordered, bool skip, char marker)
        {
            if (!ordered)
                w.Append(" ORDER BY (SELECT NULL)");
            w.Append(" OFFSET ");
            w.Append(marker);
            w.Append(" ROWS FETCH NEXT ");
            w.Append(marker);
            w.Append(" ROWS ONLY");
            return true;
        }

        /// <summary> EXEC sp_rename N'[s].[old]', N'new' </summary>
        public override void RenameTable(ref DbSqlWriter w, DbTableRef from, DbTableRef to)
        {
            w.Append("EXEC sp_rename ");
            NString(ref w, from.Quoted);
            w.Append(", ");
            NString(ref w, to.Name);
        }

        /// <summary> EXEC sp_rename N'[s].[t].[old]', N'new', N'COLUMN' </summary>
        public override void RenameColumn(ref DbSqlWriter w, DbTableRef table, String from, String to)
        {
            w.Append("EXEC sp_rename ");
            NString(ref w, String.Concat(table.Quoted, ".", Quote(from)));
            w.Append(", ");
            NString(ref w, to);
            w.Append(", N'COLUMN'");
        }

        #endregion//Sessions and transactions
    }
}
