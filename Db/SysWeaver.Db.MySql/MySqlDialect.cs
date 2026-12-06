using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// MySql / MariaDB SQL vocabulary. Comments show the generated SQL.
    /// The MariaDB dialect is this class with mariaDb set (the MariaDb provider, or a MariaDB server behind the MySql provider): VALUES()
    /// upserts, RETURNING identities, LOCK IN SHARE MODE, nopad / uca1400 collations, REGEXP (PCRE), JSON without MEMBER OF / RETURNING /
    /// CAST AS JSON, UUID_v4 defaults, no functional indexes.
    /// </summary>
    public sealed partial class MySqlDialect : DbStandardDialect
    {
        /// <summary>
        /// The dialect of a profile. mariaDb: render the MariaDB forms (null: a profile with InsertReturning is MariaDB, MySql has no RETURNING).
        /// server: the probed server version (null: unknown, the current forms); a MySql server before 8.0 gets the 5.7 forms (no 0900 collations,
        /// no STATISTICS.EXPRESSION, no information_schema_stats_expiry)
        /// </summary>
        public MySqlDialect(DbCapabilities caps, MySqlDbParams p, bool? mariaDb = null, Version server = null) : base(caps ?? new DbCapabilities())
        {
            MariaDb = mariaDb ?? Caps.InsertReturning;
            server ??= Caps.ServerVersion;
            // "8.0" (no build) compares below 8.0.0: a missing part is 0
            if (server != null && server.Build < 0)
                server = new Version(server.Major, server.Minor, 0);
            bool Before(int major, int minor, int build) => !MariaDb && server != null && server.Major > 0 && server < new Version(major, minor, build);
            bool MariaBefore(int major, int minor, int build) => MariaDb && server != null && server.Major > 0 && server < new Version(major, minor, build);
            // MariaDB before 10.10.1: no uca1400 collations; before 11.7.1: no UUID_v4()
            var noUca1400 = MariaBefore(10, 10, 1);
            NoUuidV4 = MariaBefore(11, 7, 1);
            var no0900 = Before(8, 0, 0);
            HasIndexExpressions = !MariaDb && !Before(8, 0, 13);
            HasStatsExpiry = !MariaDb && !Before(8, 0, 3);
            // MySql before 8.0.19 has no INSERT row alias (AS new): the VALUES() form, as on MariaDB
            ValuesUpsert = MariaDb || Before(8, 0, 19);
            // MySql before 8.0: no FOR SHARE (LOCK IN SHARE MODE); before 8.0.4: no ICU REGEXP_* functions
            OldShareLock = MariaDb || no0900;
            NoRegexFunctions = Before(8, 0, 4);
            NoCastDouble = Before(8, 0, 17);
            OldBatchCollect = no0900;
            Old57 = no0900;
            NoExplainTree = Before(8, 0, 16);
            NoExplainAnalyze = Before(8, 0, 18);
            ServerText = server?.ToString() ?? "(unknown version)";
            var bin = MariaDb ? "utf8mb4_nopad_bin" : no0900 ? "utf8mb4_bin" : "utf8mb4_0900_bin";
            CharSet = p?.CharSet ?? "utf8mb4";
            Collate = p?.CharSetCollate ?? bin;
            BinCollate = String.Concat(" COLLATE ", bin);
            SnapshotConflicts = MariaDb && (Caps.Deviations & DbDeviations.SnapshotWriteConflictsUndetected) == 0;
            CollateCI = p?.CharSetCollateCI ?? (MariaDb ? (noUca1400 ? "utf8mb4_unicode_ci" : "utf8mb4_uca1400_nopad_as_ci") : no0900 ? "utf8mb4_unicode_ci" : "utf8mb4_0900_as_ci");
            AsciiCollate = p?.CharSetAsciiCollate ?? "ascii_bin";
            AsciiCollateCI = p?.CharSetAsciiCollateCI ?? "ascii_general_ci";
            Comparer = Caps.CaseInsensitiveTableNames ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            LockWait = p?.LockWaitSeconds ?? 30;
            PartitionDirs = p?.Partitions;
        }

        /// <summary>
        /// MySqlDbParams.Partitions: the DATA DIRECTORY folders of key partitioned tables without DbTableOptions.PartitionLocations
        /// </summary>
        readonly String[] PartitionDirs;

        /// <summary> MySqlDbParams.Partitions (ByKey with Count 0: one partition per folder) </summary>
        public override IReadOnlyList<String> DefaultPartitionLocations => PartitionDirs == null || PartitionDirs.Length == 0 ? null : PartitionDirs;

        /// <summary> PARTITION BY KEY (MySql 5.7+, MariaDB) </summary>
        public override bool KeyPartitioning => true;

        readonly bool MariaDb;
        /// <summary>
        /// " COLLATE utf8mb4_0900_bin" (MySql) / " COLLATE utf8mb4_nopad_bin" (MariaDB): code point order and comparison, NO PAD
        /// </summary>
        readonly String BinCollate;
        /// <summary>
        /// MariaDB with innodb_snapshot_isolation: the prologue turns it on (Snapshot then detects write conflicts, error 1020)
        /// </summary>
        readonly bool SnapshotConflicts;
        /// <summary>
        /// True when this dialect renders the MariaDB forms
        /// </summary>
        public bool IsMariaDb => MariaDb;
        /// <summary>
        /// information_schema.STATISTICS has the EXPRESSION column (functional indexes): MySql 8.0.13+
        /// </summary>
        public bool HasIndexExpressions { get; }
        /// <summary>
        /// The information_schema_stats_expiry session variable exists: MySql 8.0.3+
        /// </summary>
        public bool HasStatsExpiry { get; }
        /// <summary>
        /// Upserts use ON DUPLICATE KEY UPDATE c = VALUES(c) (MariaDB, MySql before 8.0.19) instead of the row alias (AS new ... new.c)
        /// </summary>
        public bool ValuesUpsert { get; }
        readonly bool OldShareLock;
        readonly bool NoUuidV4;
        readonly bool NoCastDouble;
        readonly bool NoRegexFunctions;
        /// <summary> MySql before 8.0: the batch result variable in a /*!50000 */ comment (BatchCollect) </summary>
        readonly bool OldBatchCollect;
        /// <summary> MySql before 8.0 (5.7): no JSON_VALUE / MEMBER OF / JSON_TABLE, no RENAME COLUMN, no expression defaults, EXPLAIN FORMAT=JSON </summary>
        readonly bool Old57;
        /// <summary> MySql before 8.0.16: no EXPLAIN FORMAT=TREE (EXPLAIN FORMAT=JSON instead); before 8.0.18: no EXPLAIN ANALYZE </summary>
        readonly bool NoExplainTree, NoExplainAnalyze;
        readonly String ServerText;
        readonly String CharSet;
        readonly String Collate;
        readonly String CollateCI;
        readonly String AsciiCollate;
        readonly String AsciiCollateCI;
        readonly StringComparer Comparer;
        readonly int LockWait;

        int MaxIdentifier => Caps.MaxIdentifierLength > 0 ? Caps.MaxIdentifierLength : 64;

        /// <summary>
        /// The session sql_mode pinned by the prologue
        /// </summary>
        internal const String SqlMode = "STRICT_TRANS_TABLES,ERROR_FOR_DIVISION_BY_ZERO,NO_ZERO_DATE,NO_ZERO_IN_DATE,ONLY_FULL_GROUP_BY,NO_ENGINE_SUBSTITUTION";

        /// <summary>
        /// Case insensitive when the server runs lower_case_table_names 1 or 2 (probed: DbCapabilities.CaseInsensitiveTableNames), else exact
        /// </summary>
        public override StringComparer IdentifierComparer => Comparer;

        /// <summary>
        /// 0 -> 0, else the next power of two (1, 2, 4 ... 1024); above 1024 -> 1 (one JSON array parameter, see InList)
        /// </summary>
        public override int InBucket(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count == 0)
                return 0;
            var max = Caps.MaxInListItems;
            if (max <= 0)
            {
                // no JSON_TABLE (MySql before 8.0.4, MariaDB before 10.6): every value is a parameter (DbLists.Code never picks the JSON
                // form), powers of two while they stay well within the 65535 parameters, the exact count above
                var p = count <= 32768 ? (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)count) : count;
                return p;
            }
            if (count > max)
                return 1;
            return (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)count);
        }

        /// <summary> `name` (backticks doubled). Not validated: ValidateIdentifier is the check (every bound name is validated at bind). </summary>
        public override void QuoteIdentifier(ref DbSqlWriter w, ReadOnlySpan<char> name)
        {
            w.Append('`');
            var i = name.IndexOf('`');
            if (i < 0)
                w.Append(name);
            else
                foreach (var c in name)
                {
                    if (c == '`')
                        w.Append('`');
                    w.Append(c);
                }
            w.Append('`');
        }

        /// <summary>
        /// MySql quotes every identifier with backticks (doubled inside), so ANY text is safe in the SQL: names with spaces, '.', ';', quotes and
        /// backticks work (rooms / tables named after user text). Refused are only what the server refuses: empty, over the limit (64 chars),
        /// control characters (NUL included), a trailing space and lone surrogates / characters outside the BMP (identifiers are utf8mb3).
        /// </summary>
        public override void ValidateIdentifier(String name, String what)
        {
            what ??= "identifier";
            if (String.IsNullOrEmpty(name))
                throw new DbDefinitionException(String.Concat("The ", what, " name is empty"), null);
            var max = MaxIdentifier;
            if (max > 0 && name.Length > max)
                throw new DbDefinitionException(String.Concat("The ", what, " name \"", name.Length > 80 ? name.Substring(0, 80) + "..." : name, "\" is too long: ", name.Length.ToString(), " chars, the limit is ", max.ToString()), null);
            if (name[name.Length - 1] == ' ')
                throw new DbDefinitionException(String.Concat("The ", what, " name \"", name, "\" ends with a space (not allowed by MySql)"), null);
            foreach (var c in name)
            {
                if (Char.IsControl(c) || Char.IsSurrogate(c) || c == '￿')
                    throw new DbDefinitionException(String.Concat("The ", what, " name \"", name, "\" contains the character '\\u", ((int)c).ToString("X4"), "' (control characters and characters outside the BMP are not allowed)"), null);
            }
        }

        public override String ApplyNaming(String codeName, DbNaming naming) => ApplyNamingCore(codeName, naming);

        /// <summary> @p0, @p1 ... (MySqlConnector named parameters) </summary>
        public override void Parameter(ref DbSqlWriter w, int index)
        {
            w.Append("@p");
            w.Append(index);
        }

        static void Hex(ref DbSqlWriter w, scoped ReadOnlySpan<byte> data)
        {
            w.Append("0x");
            Span<char> two = stackalloc char[2];
            foreach (var b in data)
            {
                two[0] = "0123456789ABCDEF"[b >> 4];
                two[1] = "0123456789ABCDEF"[b & 15];
                w.Append(two);
            }
        }

        /// <summary>
        /// Literals (DbDialect.Literal rule: shape constants, DDL, the Statements bulk strategy's VALUES and debug output, never query values).
        /// Never escaping based, so sql_mode / charset can't break it:
        /// strings: _utf8mb4 0x6162 (hex with a charset introducer, '' for the empty string), binary / Guid: 0x..., numbers: invariant culture
        /// (NaN / Infinity throw DbValidationException), DateTime: '2026-11-21 13:45:00.123456', bool: 1 / 0, NULL: NULL.
        /// </summary>
        public override void Literal<T>(ref DbSqlWriter w, T value)
        {
            switch ((Object)value)
            {
                case null:
                    w.Append("NULL");
                    return;
                case bool b:
                    w.Append(b ? '1' : '0');
                    return;
                case String s:
                    if (s.Length == 0)
                    {
                        w.Append("''");
                        return;
                    }
                    w.Append("_utf8mb4 ");
                    Hex(ref w, Encoding.UTF8.GetBytes(s));
                    return;
                case char ch:
                    w.Append("_utf8mb4 ");
                    Hex(ref w, Encoding.UTF8.GetBytes(ch.ToString()));
                    return;
                case byte[] bytes:
                    if (bytes.Length == 0)
                        w.Append("''");
                    else
                        Hex(ref w, bytes);
                    return;
                case Guid g:
                    {
                        Span<byte> b16 = stackalloc byte[16];
                        g.TryWriteBytes(b16, true, out _);
                        Hex(ref w, b16);
                        return;
                    }
                case DateTime dt:
                    {
                        if (dt.Kind == DateTimeKind.Local)
                            dt = dt.ToUniversalTime();
                        w.Append('\'');
                        w.Append(dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                        w.Append('\'');
                        return;
                    }
                case DateTimeOffset dto:
                    w.Append('\'');
                    w.Append(dto.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                    w.Append('\'');
                    return;
                case DateOnly d:
                    w.Append('\'');
                    w.Append(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    w.Append('\'');
                    return;
                case TimeOnly to:
                    w.Append('\'');
                    w.Append(to.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                    w.Append('\'');
                    return;
                case TimeSpan ts:
                    w.Append(ts.Ticks);
                    return;
                case Enum e:
                    w.Append(Convert.ToString(Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType()), CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
                    return;
                case double d:
                    if (!double.IsFinite(d))
                        throw new DbValidationException("NaN / Infinity can't be written", DbValidationRule.NotANumber, null, d.ToString(CultureInfo.InvariantCulture));
                    w.Append(d.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case float f:
                    if (!float.IsFinite(f))
                        throw new DbValidationException("NaN / Infinity can't be written", DbValidationRule.NotANumber, null, f.ToString(CultureInfo.InvariantCulture));
                    w.Append(f.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case IFormattable n:
                    w.Append(n.ToString(null, CultureInfo.InvariantCulture));
                    return;
            }
            w.Append("_utf8mb4 ");
            Hex(ref w, Encoding.UTF8.GetBytes(value.ToString()));
        }

        void Charset(ref DbSqlWriter w, in DbColumnType type)
        {
            String cs, coll;
            if (type.Collation != null)
            {
                coll = type.Collation;
                var i = coll.IndexOf('_');
                cs = i > 0 ? coll.Substring(0, i) : CharSet;
            }
            else if ((type.Text & DbTextOptions.Ascii) != 0)
            {
                cs = "ascii";
                coll = (type.Text & DbTextOptions.CaseInsensitive) != 0 ? AsciiCollateCI : AsciiCollate;
            }
            else
            {
                cs = CharSet;
                coll = (type.Text & DbTextOptions.CaseInsensitive) != 0 ? CollateCI : Collate;
            }
            w.Append(" CHARACTER SET ");
            w.Append(cs);
            w.Append(" COLLATE ");
            w.Append(coll);
        }

        static void Sized(ref DbSqlWriter w, String name, int n)
        {
            w.Append(name);
            w.Append('(');
            w.Append(n);
            w.Append(')');
        }

        /// <summary>
        /// Bool -> TINYINT(1)  (BOOLEAN alias), Int8 -> TINYINT, UInt8 -> TINYINT UNSIGNED ... UInt64 -> BIGINT UNSIGNED
        /// Decimal -> DECIMAL(p,s) (default 19,4 or [DbPrecision])
        /// String(n) -> VARCHAR(n) up to 16383 utf8mb4 chars (65535 bytes row limit is checked per table), longer -> TEXT / MEDIUMTEXT / LONGTEXT
        ///   + CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin by default, CHARACTER SET ascii COLLATE ascii_bin for Ascii, COLLATE {ci} for
        ///   CaseInsensitive (collation names from MySqlDbParams, resolved per flavor)
        /// byte[] -> LONGBLOB by default, VARBINARY(n) only with [DbLength(n)] (BLOB / MEDIUMBLOB / LONGBLOB above the VARBINARY limit)
        /// Guid -> BINARY(16) for new tables (RFC 4122 byte order). Existing CHAR(36) / CHAR(32) columns keep working through adoption, no ALTER needed
        /// DateTime -> DATETIME(6) (UTC by convention, microsecond precision), Date -> DATE, TimeOnly -> TIME(6), TimeSpan -> BIGINT ticks (TIME is limited to +-838 h; same as PostgreSql)
        /// Json -> JSON (MySql; MariaDB: the alias of LONGTEXT + CHECK (json_valid(c)), normalized when validating)
        /// Enum -> underlying int type (or VARCHAR / ENUM(...) per [DbEnum])
        /// </summary>
        public override void ColumnType(ref DbSqlWriter w, in DbColumnType type)
        {
            switch (type.Kind)
            {
                case DbTypeKind.Bool:
                    w.Append("TINYINT(1)");
                    return;
                case DbTypeKind.Int8:
                    w.Append("TINYINT");
                    return;
                case DbTypeKind.UInt8:
                    w.Append("TINYINT UNSIGNED");
                    return;
                case DbTypeKind.Int16:
                    w.Append("SMALLINT");
                    return;
                case DbTypeKind.UInt16:
                    w.Append("SMALLINT UNSIGNED");
                    return;
                case DbTypeKind.Int32:
                    w.Append("INT");
                    return;
                case DbTypeKind.UInt32:
                    w.Append("INT UNSIGNED");
                    return;
                case DbTypeKind.Int64:
                case DbTypeKind.TimeSpan:
                    w.Append("BIGINT");
                    return;
                case DbTypeKind.UInt64:
                    w.Append("BIGINT UNSIGNED");
                    return;
                case DbTypeKind.Float32:
                    w.Append("FLOAT");
                    return;
                case DbTypeKind.Float64:
                    w.Append("DOUBLE");
                    return;
                case DbTypeKind.Decimal:
                    w.Append("DECIMAL(");
                    w.Append(type.Precision == 0 ? 19 : type.Precision);
                    w.Append(',');
                    w.Append(type.Precision == 0 ? 4 : type.Scale);
                    w.Append(')');
                    return;
                case DbTypeKind.String:
                    {
                        var n = type.Length == 0 ? DbMapping.DefaultStringLength : type.Length;
                        var max = Caps.MaxVarcharLength > 0 ? Caps.MaxVarcharLength : 16383;
                        if (n > max)
                            TextType(ref w, n);
                        else
                            Sized(ref w, "VARCHAR", n);
                        Charset(ref w, type);
                        return;
                    }
                case DbTypeKind.FixedString:
                    Sized(ref w, "CHAR", type.Length == 0 ? 1 : type.Length);
                    Charset(ref w, type);
                    return;
                case DbTypeKind.Text:
                    TextType(ref w, type.Length);
                    Charset(ref w, type);
                    return;
                case DbTypeKind.Binary:
                    if (type.Length > 0 && type.Length <= 65535)
                        Sized(ref w, "VARBINARY", type.Length);
                    else
                        BlobType(ref w, type.Length);
                    return;
                case DbTypeKind.FixedBinary:
                    Sized(ref w, "BINARY", type.Length == 0 ? 1 : type.Length);
                    return;
                case DbTypeKind.Blob:
                    BlobType(ref w, type.Length);
                    return;
                case DbTypeKind.Guid:
                    w.Append("BINARY(16)");
                    return;
                case DbTypeKind.DateTime:
                case DbTypeKind.LocalDateTime:
                case DbTypeKind.DateTimeOffset:
                    Sized(ref w, "DATETIME", type.Precision);
                    return;
                case DbTypeKind.Date:
                    w.Append("DATE");
                    return;
                case DbTypeKind.Time:
                    Sized(ref w, "TIME", type.Precision);
                    return;
                case DbTypeKind.Json:
                case DbTypeKind.Array:
                    // (MariaDB: an alias of LONGTEXT with a json_valid CHECK, added by the server)
                    w.Append("JSON");
                    return;
                case DbTypeKind.Enum:
                    w.Append(type.Custom ?? "VARCHAR(255)");
                    return;
                case DbTypeKind.Custom:
                    w.Append(type.Custom);
                    return;
            }
            throw new DbDefinitionException(String.Concat("The column type ", type.ToText(), " has no MySql mapping"), null);
        }

        static void TextType(ref DbSqlWriter w, int chars)
        {
            var bytes = chars <= 0 || chars == int.MaxValue ? long.MaxValue : (long)chars * 4;
            w.Append(bytes <= 65535 ? "TEXT" : bytes <= 16777215 ? "MEDIUMTEXT" : "LONGTEXT");
        }

        static void BlobType(ref DbSqlWriter w, int bytes)
        {
            var b = bytes <= 0 || bytes == int.MaxValue ? long.MaxValue : bytes;
            w.Append(b <= 65535 ? "BLOB" : b <= 16777215 ? "MEDIUMBLOB" : "LONGBLOB");
        }

        /// <summary>
        /// DateTime -> DATETIME(6), TimeSpan -> BIGINT (ticks), byte[] -> LONGBLOB (VARBINARY(n) with [DbLength(n)]), Guid -> BINARY(16),
        /// UInt64 -> BIGINT UNSIGNED (see ColumnType), native enums -> ENUM('a', 'b', ...)
        /// </summary>
        public override DbColumnType MapType(Type clrType, in DbColumnType wanted)
        {
            if (wanted.Kind == DbTypeKind.Default)
                return DbMapping.OfClr(clrType);
            // a char is a VARCHAR(1): MySql removes the trailing spaces of a CHAR(1) when it is read, ' ' would be '' (and not found by = ' ')
            if (wanted.Kind == DbTypeKind.FixedString && (Nullable.GetUnderlyingType(clrType) ?? clrType) == typeof(char))
                return wanted with { Kind = DbTypeKind.String };
            if (wanted.Kind == DbTypeKind.Enum && wanted.Custom == null)
            {
                var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
                if (t.IsEnum)
                {
                    var sb = new StringBuilder("ENUM(");
                    var first = true;
                    foreach (var n in Enum.GetNames(t))
                    {
                        if (!first)
                            sb.Append(", ");
                        first = false;
                        sb.Append('\'').Append(n.Replace("'", "''")).Append('\'');
                    }
                    return wanted with { Custom = sb.Append(')').ToString() };
                }
            }
            return wanted;
        }

        /// <summary>
        /// The converter for a member stored in a (declared or adopted) column type, null = MySqlConnector reads / writes it natively:
        /// Guid &lt;-&gt; BINARY(16) big endian (the connection runs with GuidFormat=None) or CHAR(36) / CHAR(32) text, bool &lt;-&gt; BIT(1),
        /// enum &lt;-&gt; name for text / ENUM columns, TimeSpan &lt;-&gt; BIGINT ticks (see MySqlConverters)
        /// </summary>
        public override IDbValueConverter GetConverter(Type clrType, in DbColumnType type) => MySqlConverters.Get(clrType, type);

        /// <summary>
        /// [DbRoundtrip]: float -> DOUBLE (a FLOAT is read with 6 digits until the statement is prepared; a float widens to a double exactly),
        /// the rest as the default (decimal -> DECIMAL(57,28), DateTime / DateTimeOffset / TimeOnly -> BIGINT ticks, char -> INT code)
        /// </summary>
        /// <summary> information_schema.ROUTINES of the schema (MySql: the database of the session when none is given) </summary>
        internal override String RoutineLookup(String schema, String name)
            => String.Concat("SELECT ROUTINE_SCHEMA, ROUTINE_TYPE, NULLIF(ROUTINE_COMMENT, '') FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = ",
                schema == null ? "DATABASE()" : TextLiteral(schema), " AND ROUTINE_NAME = ", TextLiteral(name));

        /// <summary> ALTER FUNCTION / PROCEDURE `s`.`name` COMMENT 'marker' (replaces a COMMENT of the definition) </summary>
        internal override String RoutineMark(String schema, String name, String kind, String marker)
            => String.Concat("ALTER ", kind, " ", Quote(schema), ".", Quote(name), " COMMENT '", marker, "'");   // (the marker is "swdb:" + hex digits: a plain literal, COMMENT takes no expression)

        public override DbColumnType RoundtripType(Type clrType, in DbColumnType wanted)
            => (Nullable.GetUnderlyingType(clrType) ?? clrType) == typeof(float) ? new DbColumnType(DbTypeKind.Float64) : base.RoundtripType(clrType, wanted);

        /// <summary> LIMIT @p3 / LIMIT @p3 OFFSET @p4 / LIMIT 18446744073709551615 OFFSET @p4 (parameter indices from the model) </summary>
        public override void Limit(ref DbSqlWriter w, int? limitParameter, int? skipParameter)
        {
            w.Append("LIMIT ");
            if (limitParameter != null)
                Parameter(ref w, limitParameter.Value);
            else
                w.Append("18446744073709551615");
            if (skipParameter != null)
            {
                w.Append(" OFFSET ");
                Parameter(ref w, skipParameter.Value);
            }
        }

        /// <summary>
        /// IN (@p0, @p1, ...), count bucketed to 1, 2, 4, 8 ... 1024 (padded with the last value) so the statement cache holds ~11 variants max.
        /// Larger lists (deduplicated first): ONE parameter as a JSON array:
        /// IN (SELECT v FROM JSON_TABLE(@p, '$[*]' COLUMNS (v {column type} PATH '$')) jt), for SELECT, COUNT, UPDATE and DELETE alike, never
        /// chunked (chunks would double count / double apply duplicates across chunks).
        /// </summary>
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

        void JsonSet(ref DbSqlWriter w, int index, char marker, in DbColumnType type)
        {
            w.Append("(SELECT v FROM JSON_TABLE(");
            if (index < 0)
                w.Append(marker);
            else
                Parameter(ref w, index);
            w.Append(", '$[*]' COLUMNS (v ");
            ColumnType(ref w, type);
            w.Append(" PATH '$')) jt)");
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
                w.Append("(SELECT NULL FROM DUAL WHERE FALSE)");
                return;
            }
            if (mode == DbListMode.Json)
            {
                JsonSet(ref w, -1, marker, elementType);
                return;
            }
            base.RawInList(ref w, bucket, mode, elementType, marker);
        }

        internal override bool NativeWriteLimit => true;
        internal override bool DeleteJoin => true;
        internal override bool InsertIgnoreKeyword => true;

        internal override void QueryHints(ref DbSqlWriter w, IReadOnlyList<DbHint> hints, bool before)
        {
            if (before)
                return;
            var any = false;
            foreach (var h in hints)
            {
                if (h.Placement != DbHintPlacement.Query)
                    continue;
                w.Append(any ? " " : "/*+ ");
                any = true;
                w.Append(h.Text);
            }
            if (any)
                w.Append(" */ ");
        }

        // Writes are rendered whole by WriteWrite (DbStandardDialect) from DbWriteModel:
        //   Insert:       INSERT INTO `s`.`t` (`a`,`b`) VALUES (@p0,@p1),(@p2,@p3)
        //   InsertIgnore: INSERT IGNORE INTO ... AFTER the layer validated every value client side (length, range, NOT NULL, ascii): IGNORE turns
        //                 those errors into warnings and would write truncated / zero values, so they never reach the server. Affected rows =
        //                 rows inserted (the same count as PostgreSql ON CONFLICT DO NOTHING).

        /// <summary>
        /// ON DUPLICATE KEY fires on ANY unique key, not only the primary key. So an upsert into a table with more than one unique key is REJECTED at
        /// bind on every provider with DbUsageException (UpsertAmbiguousKeys, 07_Portability.md), the same rule everywhere (IDbUpsert.OnConflict).
        /// PostgreSql names the conflict target, so behaviour differs only when such a secondary unique key collides.
        /// MySql 8.0.19+:  INSERT ... VALUES (...) AS new ON DUPLICATE KEY UPDATE `Count` = COALESCE(`t`.`Count`, 0) + COALESCE(new.`Count`, 0),
        ///                 `Best` = GREATEST(COALESCE(`t`.`Best`, new.`Best`), COALESCE(new.`Best`, `t`.`Best`)) (Max; LEAST for Min: the COALESCE guards NULL,
        ///                 MySql's GREATEST returns NULL for a NULL argument), `Last` = CASE ... (compare based ops, DbMergeOp NULL rule)
        ///   Native path (INSERT ... SELECT): the row alias isn't allowed after a SELECT, the select is wrapped as a derived table instead:
        ///   INSERT INTO `t` (`a`,`b`) SELECT * FROM (SELECT `a`,`b` FROM tmp) AS new ON DUPLICATE KEY UPDATE `b` = `b` + new.`b`
        /// MariaDB:        ... ON DUPLICATE KEY UPDATE `Count` = `Count` + VALUES(`Count`), ... (VALUES() works for both VALUES and SELECT forms)
        /// Single row upsert into an identity table (both forms): the tail ends with `Id` = LAST_INSERT_ID(`Id`), so the OK packet's
        ///   LastInsertedId is the row's id for an UPDATED row too (without it MySql reports 0 / a stale id when the row existed).
        ///
        /// Compare based ops reference the OLD compare column. MySql evaluates assignments left to right and later assignments see the
        /// already updated values, so compare based columns are emitted BEFORE the compare column is assigned (dependency order: the generator
        /// sorts assignments, declaration order doesn't matter).
        /// AddSameResetMax(cmp): `v` = CASE WHEN new.`cmp` IS NULL (or the not set default) THEN `v` WHEN `cmp` IS NULL OR new.`cmp` > `cmp` THEN new.`v`
        ///                       WHEN new.`cmp` = `cmp` THEN COALESCE(`v`, 0) + COALESCE(new.`v`, 0) ELSE `v` END
        /// SetIfNewMax(cmp):     `v` = CASE WHEN new.`cmp` IS NULL (or not set) THEN `v` WHEN `cmp` IS NULL OR new.`cmp` > `cmp` THEN new.`v` ELSE `v` END
        /// (an existing NULL compare value loses to any incoming value: the same NULL rule as Min / Max; the PostgreSql dialect renders the same CASE)
        /// </summary>
        public override void UpsertTail(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbMergeColumn> merges) => Tail(ref w, table, merges, false);

        internal override void UpsertTail(ref DbSqlWriter w, DbWriteModel write) => Tail(ref w, write.Table, write.Merges, write.Rows == 1 && !write.ExplicitIdentity && write.Source == null);

        void Tail(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbMergeColumn> merges, bool identityTrick)
        {
            w.Append(ValuesUpsert ? " ON DUPLICATE KEY UPDATE " : " AS new ON DUPLICATE KEY UPDATE ");
            // MySql 9.x rejects an unqualified reference to a column that exists in the table AND the row alias ("Column 'x' in field list is
            // ambiguous"): the existing row's columns are qualified with the table name (rendered on a cache miss only). The VALUES() form
            // (MariaDB, MySql before 8.0.19) has no row alias.
            var old = ValuesUpsert || table?.Ref == null ? null : OldPrefix(table);
            var n = 0;
            if (merges != null)
                foreach (var m in merges)
                {
                    if (m.Op == DbMergeOp.Keep)
                        continue;
                    if (n++ > 0)
                        w.Append(", ");
                    MergeExpressionCore(ref w, m, old, "new.", ValuesUpsert, true);
                }
            var id = table.Identity;
            if (identityTrick && id != null)
            {
                if (n++ > 0)
                    w.Append(", ");
                QuoteIdentifier(ref w, id.Name.AsSpan());
                w.Append(" = LAST_INSERT_ID(");
                if (old != null)
                    w.Append(old);
                QuoteIdentifier(ref w, id.Name.AsSpan());
                w.Append(')');
            }
            if (n == 0)
            {
                // nothing to update: a no op assignment (MySql needs one)
                var k = table.PrimaryKey.Count > 0 ? table.PrimaryKey[0] : table.Columns[0];
                QuoteIdentifier(ref w, k.Name.AsSpan());
                w.Append(" = ");
                if (old != null)
                    w.Append(old);
                QuoteIdentifier(ref w, k.Name.AsSpan());
            }
        }

        /// <summary> The qualifier of the existing row's columns in an upsert tail: `table`. (the table name, MySql resolves it against the INSERT target) </summary>
        String OldPrefix(DbTableDef t) => String.Concat(Quote(t.Ref.Name), ".");

        /// <summary> One merge assignment without its table context (the existing row's column unqualified); the upsert tail qualifies it with the table name </summary>
        public override void MergeExpression(ref DbSqlWriter w, in DbMergeColumn merge) => MergeExpressionCore(ref w, merge, null, "new.", ValuesUpsert, true);

        /// <summary> See DbMergeOp: Add / Sub -> CAST(COALESCE(SUM(c), 0) AS type), Min / Max -> MIN / MAX(NULLIF(c, default)), Set / Keep -> ANY_VALUE (MySql), MAX(c) (MariaDB: no ANY_VALUE, ONLY_FULL_GROUP_BY is pinned) </summary>
        public override void MergeAggregate(ref DbSqlWriter w, in DbMergeColumn merge) => MergeAggregateCore(ref w, merge, Caps.AnyValue && !MariaDb ? "ANY_VALUE" : "MAX");

        /// <summary>
        /// LastInsertId (MySqlCommand.LastInsertedId, no extra SELECT); MariaDB 10.5+: Returning.
        /// Multi row PLAIN inserts: first id + row index ONLY when innodb_autoinc_lock_mode is 0 or 1 (read at init; 2, the 8.x default, doesn't
        /// guarantee consecutive ids for concurrent inserts), else the keys are re-selected. Upserts / insert ignore never derive ids
        /// that way (updated / skipped rows consume no id): ReturnIdentities on them re-selects the keys of the written rows.
        /// </summary>
        public override DbIdentityStrategy IdentityStrategy => MariaDb ? DbIdentityStrategy.Returning : DbIdentityStrategy.LastInsertId;

        /// <summary> FOR UPDATE [SKIP LOCKED | NOWAIT] / FOR SHARE (MySql 8) / LOCK IN SHARE MODE (MariaDB) </summary>
        public override void Lock(ref DbSqlWriter w, DbLockMode mode)
        {
            switch (mode)
            {
                case DbLockMode.ForUpdate:
                    w.Append("FOR UPDATE");
                    return;
                case DbLockMode.ForUpdateSkipLocked:
                    // MySql before 8.0.1 (DbCapabilities.SkipLocked): neither SKIP LOCKED nor NOWAIT
                    if (!MariaDb && !Caps.SkipLocked && Caps.ServerVersion != null)
                        throw Unsupported("Lock(DbLockMode.ForUpdateSkipLocked)", "MySql 8.0.1 (SKIP LOCKED)");
                    w.Append("FOR UPDATE SKIP LOCKED");
                    return;
                case DbLockMode.ForUpdateNoWait:
                    if (!MariaDb && !Caps.SkipLocked && Caps.ServerVersion != null)
                        throw Unsupported("Lock(DbLockMode.ForUpdateNoWait)", "MySql 8.0.1 (NOWAIT)");
                    w.Append("FOR UPDATE NOWAIT");
                    return;
                case DbLockMode.ForShare:
                    w.Append(OldShareLock ? "LOCK IN SHARE MODE" : "FOR SHARE");
                    return;
            }
        }

        static void Call(ref DbSqlWriter w, String name, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            w.Append(name);
            w.Append('(');
            for (var i = 0; i < args.Length; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                writeArg(ref w, args[i]);
            }
            w.Append(')');
        }

        /// <summary>
        /// Sql.Match -> MATCH(`a`,`b`) AGAINST (@p IN BOOLEAN MODE), Year -> YEAR(x), Now -> UTC_TIMESTAMP(6) (never NOW(), session time zone),
        /// Avg -> AVG(CAST(x AS DOUBLE)), Length -> CHAR_LENGTH (characters), Date -> CAST(x AS DATE)
        /// </summary>
        public override bool Function(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            switch (function)
            {
                case DbSqlFunction.Count:
                    if (args.Length == 0)
                        w.Append("COUNT(*)");
                    else
                        Call(ref w, "COUNT", args, writeArg);
                    return true;
                case DbSqlFunction.CountDistinct:
                    w.Append("COUNT(DISTINCT ");
                    writeArg(ref w, args[0]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.Sum:
                    Call(ref w, "SUM", args, writeArg);
                    return true;
                case DbSqlFunction.Min:
                    Call(ref w, "MIN", args, writeArg);
                    return true;
                case DbSqlFunction.Max:
                    Call(ref w, "MAX", args, writeArg);
                    return true;
                case DbSqlFunction.Avg:
                    if (NoCastDouble)
                    {
                        // MySql before 8.0.17 has no CAST(x AS DOUBLE): times a DOUBLE literal (the same DOUBLE average, NULL stays NULL)
                        w.Append("AVG((");
                        writeArg(ref w, args[0]);
                        w.Append(") * 1E0)");
                        return true;
                    }
                    w.Append("AVG(CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS DOUBLE))");
                    return true;
                case DbSqlFunction.AnyValue:
                    Call(ref w, MariaDb ? "MAX" : "ANY_VALUE", args, writeArg);
                    return true;
                case DbSqlFunction.Between:
                    writeArg(ref w, args[0]);
                    w.Append(" BETWEEN ");
                    writeArg(ref w, args[1]);
                    w.Append(" AND ");
                    writeArg(ref w, args[2]);
                    return true;
                case DbSqlFunction.Match:
                case DbSqlFunction.MatchPrefixes:
                case DbSqlFunction.MatchRank:
                    w.Append("MATCH(");
                    for (var i = 1; i < args.Length; ++i)
                    {
                        if (i > 1)
                            w.Append(", ");
                        writeArg(ref w, args[i]);
                    }
                    w.Append(") AGAINST (");
                    writeArg(ref w, args[0]);
                    w.Append(" IN BOOLEAN MODE)");
                    return true;
                case DbSqlFunction.Now:
                    w.Append("UTC_TIMESTAMP(6)");
                    return true;
                case DbSqlFunction.Coalesce:
                    Call(ref w, "COALESCE", args, writeArg);
                    return true;
                case DbSqlFunction.Greatest:
                    Call(ref w, "GREATEST", args, writeArg);
                    return true;
                case DbSqlFunction.Least:
                    Call(ref w, "LEAST", args, writeArg);
                    return true;
                case DbSqlFunction.Year:
                    Call(ref w, "YEAR", args, writeArg);
                    return true;
                case DbSqlFunction.Quarter:
                    Call(ref w, "QUARTER", args, writeArg);
                    return true;
                case DbSqlFunction.Month:
                    Call(ref w, "MONTH", args, writeArg);
                    return true;
                case DbSqlFunction.Day:
                    Call(ref w, "DAY", args, writeArg);
                    return true;
                case DbSqlFunction.Hour:
                    Call(ref w, "HOUR", args, writeArg);
                    return true;
                case DbSqlFunction.Minute:
                    Call(ref w, "MINUTE", args, writeArg);
                    return true;
                case DbSqlFunction.Second:
                    Call(ref w, "SECOND", args, writeArg);
                    return true;
                case DbSqlFunction.Date:
                    w.Append("CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS DATE)");
                    return true;
                case DbSqlFunction.Length:
                    Call(ref w, "CHAR_LENGTH", args, writeArg);
                    return true;
                case DbSqlFunction.Lower:
                case DbSqlFunction.Upper:
                    // Unicode simple case mapping, one meaning everywhere: the explicit collation sits around the argument only (index use)
                    w.Append(function == DbSqlFunction.Lower ? "LOWER(" : "UPPER(");
                    OrdinalArg(ref w, args[0], writeArg);
                    w.Append(')');
                    return true;
                case DbSqlFunction.Trim:
                    Call(ref w, "TRIM", args, writeArg);
                    return true;
                case DbSqlFunction.Substring:
                    Call(ref w, "SUBSTRING", args, writeArg);
                    return true;
                case DbSqlFunction.New:
                    if (args[0].Node is DbColumnNode c)
                    {
                        if (ValuesUpsert)
                        {
                            w.Append("VALUES(");
                            QuoteIdentifier(ref w, c.Column.Name.AsSpan());
                            w.Append(')');
                        }
                        else
                        {
                            w.Append("new.");
                            QuoteIdentifier(ref w, c.Column.Name.AsSpan());
                        }
                        return true;
                    }
                    return false;
                case DbSqlFunction.Like:
                case DbSqlFunction.Regex:
                    return Predicate(ref w, function, args, writeArg);
            }
            return LibraryFunction(ref w, function, args, writeArg) || base.Function(ref w, function, args, writeArg);
        }

        /// <summary> x COLLATE utf8mb4_0900_bin / utf8mb4_nopad_bin on MariaDB (CONVERT(x USING utf8mb4) first for latin1 / utf8mb3 columns), nothing when x has an explicit collation already </summary>
        internal override void OrdinalArg(ref DbSqlWriter w, in DbExprArg a, DbExprWriter writeArg)
        {
            var n = a.Node;
            if (n is DbFunctionNode f && f.Function == DbSqlFunction.Ordinal && f.TemplateText == null)
                n = f.Args[0];
            if (HasCollation(n))
            {
                writeArg(ref w, new DbExprArg(n));
                return;
            }
            // single byte columns (adopted latin1 / utf8mb3, and ascii: declared [DbText(Ascii)] or adopted) can't take a utf8mb4 collation
            if (n is DbColumnNode c && (!c.Type.Unicode || (c.Type.Text & DbTextOptions.Ascii) != 0))
            {
                w.Append("CONVERT(");
                writeArg(ref w, new DbExprArg(n));
                w.Append(" USING utf8mb4)");
            }
            else
                Primary(ref w, new DbExprArg(n));
            w.Append(BinCollate);
        }

        /// <summary> CALL `db`.`name`(?, ...) (the result sets after the first and the status result are read and discarded) </summary>
        internal override void CallRoutine(ref DbSqlWriter w, String schema, String name, int count, char marker)
        {
            w.Append("CALL ");
            RoutineCall(ref w, schema, name, count, marker);
        }

        /// <summary> DIV b (integer division truncating toward zero) </summary>
        internal override void IntDivideTail(ref DbSqlWriter w, in DbExprArg b, DbExprWriter writeArg)
        {
            w.Append("DIV ");
            Primary(ref w, b);
        }

        /// <summary> TRUNCATE (MySql has no TRUNC) </summary>
        internal override String FunctionName(DbSqlFunction f) => f == DbSqlFunction.Truncate ? null : base.FunctionName(f);

        static void SignedCast(ref DbSqlWriter w, DbDialect d, in DbExprArg a, String op, in DbExprArg b)
        {
            w.Append("CAST(");
            d.Primary(ref w, a);
            w.Append(op);
            d.Primary(ref w, b);
            w.Append(" AS SIGNED)");
        }

        static void Micros(ref DbSqlWriter w, in DbExprArg from, in DbExprArg to, DbExprWriter writeArg)
        {
            w.Append("TIMESTAMPDIFF(MICROSECOND, ");
            if (from.Node == null)
                w.Append("'1970-01-01 00:00:00'");
            else
                writeArg(ref w, from);
            w.Append(", ");
            writeArg(ref w, to);
            w.Append(')');
        }

        /// <summary>
        /// Whole seconds between two DATETIMEs, floored, in exact integer math: (u - MOD(MOD(u, 1000000) + 1000000, 1000000)) DIV 1000000 with
        /// u = TIMESTAMPDIFF(MICROSECOND, from, to) (u / 1000000 is a DECIMAL with div_precision_increment digits: 0.9999995 rounds up)
        /// </summary>
        static void FloorSeconds(ref DbSqlWriter w, in DbExprArg from, in DbExprArg to, DbExprWriter writeArg)
        {
            w.Append("((");
            Micros(ref w, from, to, writeArg);
            w.Append(" - MOD(MOD(");
            Micros(ref w, from, to, writeArg);
            w.Append(", 1000000) + 1000000, 1000000)) DIV 1000000)");
        }

        static readonly String[] UnitFormats =["%Y-%m-%d %H:%i:00", "%Y-%m-%d %H:00:00", null, null, "%Y-%m-01", "%Y-01-01"];

        /// <summary>
        /// The MySql spelling of the Sql.* library primitives (_docs/10_Functions.md): ordinal searches through LOCATE / REPLACE on
        /// the COLLATE utf8mb4_0900_bin argument, signed bit operators (MySql's are unsigned 64 bit), UTC date math (DATETIME holds UTC)
        /// </summary>
        bool LibraryFunction(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            switch (function)
            {
                case DbSqlFunction.NullSafeEqual:
                    WriteOperand(ref w, args[0].Node, 5);
                    w.Append(" <=> ");
                    WriteOperand(ref w, args[1].Node, 5);
                    return true;
                case DbSqlFunction.NullSafeNotEqual:
                    w.Append("NOT (");
                    WriteOperand(ref w, args[0].Node, 5);
                    w.Append(" <=> ");
                    WriteOperand(ref w, args[1].Node, 5);
                    w.Append(')');
                    return true;
                case DbSqlFunction.TrimSpaces:
                    Call(ref w, "TRIM", args, writeArg);
                    return true;
                case DbSqlFunction.Position:
                    w.Append("(LOCATE(");
                    writeArg(ref w, args[1]);
                    w.Append(", ");
                    writeArg(ref w, args[0]);
                    w.Append(") - 1)");
                    return true;
                case DbSqlFunction.Contains:
                    w.Append("LOCATE(");
                    writeArg(ref w, args[1]);
                    w.Append(", ");
                    writeArg(ref w, args[0]);
                    w.Append(") > 0");
                    return true;
                case DbSqlFunction.SplitPart:
                    // s, sep, index, CHAR_LENGTH(sep): '' outside 0 .. number of separators
                    w.Append("CASE WHEN ");
                    Primary(ref w, args[2]);
                    w.Append(" < 0 OR ");
                    Primary(ref w, args[2]);
                    w.Append(" > (CHAR_LENGTH(");
                    writeArg(ref w, args[0]);
                    w.Append(") - CHAR_LENGTH(REPLACE(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(", ''))) DIV ");
                    Primary(ref w, args[3]);
                    w.Append(" THEN '' ELSE SUBSTRING_INDEX(SUBSTRING_INDEX(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(", ");
                    Primary(ref w, args[2]);
                    w.Append(" + 1), ");
                    writeArg(ref w, args[1]);
                    w.Append(", -1) END");
                    return true;
                case DbSqlFunction.FormatFixed:
                    w.Append("CAST(CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS DECIMAL(65, ");
                    w.Append((int)((DbLiteralNode)args[1].Node).Value);
                    w.Append(")) AS CHAR)");
                    return true;
                case DbSqlFunction.TryParseInt:
                case DbSqlFunction.TryParseLong:
                    if (NoRegexFunctions)
                    {
                        // MySql before 8.0.4 (no REGEXP_SUBSTR): the whole value must match; Henry Spencer's $ is the end of the string only
                        w.Append("CASE WHEN ");
                        writeArg(ref w, args[0]);
                        w.Append(function == DbSqlFunction.TryParseInt ? " REGEXP '^-?[0-9]{1,9}$' THEN CAST(" : " REGEXP '^-?[0-9]{1,18}$' THEN CAST(");
                        writeArg(ref w, args[0]);
                        w.Append(" AS SIGNED) END");
                        return true;
                    }
                    // no $ anchor: ICU's $ also matches before a final line break
                    w.Append("CASE WHEN CHAR_LENGTH(REGEXP_SUBSTR(");
                    writeArg(ref w, args[0]);
                    w.Append(function == DbSqlFunction.TryParseInt ? ", '^-?[0-9]{1,9}')) = CHAR_LENGTH(" : ", '^-?[0-9]{1,18}')) = CHAR_LENGTH(");
                    writeArg(ref w, args[0]);
                    w.Append(") THEN CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS SIGNED) END");
                    return true;
                case DbSqlFunction.Sha256Hex:
                    w.Append("SHA2(CONVERT(");
                    writeArg(ref w, args[0]);
                    w.Append(" USING utf8mb4), 256)");
                    return true;
                case DbSqlFunction.Truncate:
                    w.Append("TRUNCATE(");
                    writeArg(ref w, args[0]);
                    w.Append(", 0)");
                    return true;
                case DbSqlFunction.BitAnd:
                    SignedCast(ref w, this, args[0], " & ", args[1]);
                    return true;
                case DbSqlFunction.BitOr:
                    SignedCast(ref w, this, args[0], " | ", args[1]);
                    return true;
                case DbSqlFunction.BitXor:
                    SignedCast(ref w, this, args[0], " ^ ", args[1]);
                    return true;
                case DbSqlFunction.ShiftLeft:
                    SignedCast(ref w, this, args[0], " << ", args[1]);
                    return true;
                case DbSqlFunction.BitNot:
                    w.Append("CAST(~");
                    Primary(ref w, args[0]);
                    w.Append(" AS SIGNED)");
                    return true;
                case DbSqlFunction.ShiftRight:
                    // arithmetic shift: MySql shifts unsigned, a negative value shifts its complement
                    w.Append("CASE WHEN ");
                    Primary(ref w, args[0]);
                    w.Append(" < 0 THEN CAST(~(~");
                    Primary(ref w, args[0]);
                    w.Append(" >> ");
                    Primary(ref w, args[1]);
                    w.Append(") AS SIGNED) ELSE ");
                    SignedCast(ref w, this, args[0], " >> ", args[1]);
                    w.Append(" END");
                    return true;
                case DbSqlFunction.TruncateTime:
                    {
                        var unit = (DbTimeUnit)((DbLiteralNode)args[1].Node).Value;
                        switch (unit)
                        {
                            case DbTimeUnit.Day:
                                w.Append("CAST(DATE(");
                                writeArg(ref w, args[0]);
                                w.Append(") AS DATETIME(6))");
                                return true;
                            case DbTimeUnit.IsoWeek:
                                w.Append("CAST(DATE(");
                                writeArg(ref w, args[0]);
                                w.Append(") - INTERVAL WEEKDAY(");
                                writeArg(ref w, args[0]);
                                w.Append(") DAY AS DATETIME(6))");
                                return true;
                        }
                        w.Append("CAST(DATE_FORMAT(");
                        writeArg(ref w, args[0]);
                        w.Append(", '");
                        w.Append(UnitFormats[(int)unit]);
                        w.Append("') AS DATETIME(6))");
                        return true;
                    }
                case DbSqlFunction.AddSeconds:
                case DbSqlFunction.AddHours:
                case DbSqlFunction.AddDays:
                case DbSqlFunction.AddMonths:
                    w.Append('(');
                    Primary(ref w, args[0]);
                    w.Append(" + INTERVAL ");
                    Primary(ref w, args[1]);
                    w.Append(function switch
                    {
                        DbSqlFunction.AddSeconds => " SECOND)",
                        DbSqlFunction.AddHours => " HOUR)",
                        DbSqlFunction.AddDays => " DAY)",
                        _ => " MONTH)",
                    });
                    return true;
                case DbSqlFunction.DiffSeconds:
                    FloorSeconds(ref w, args[0], args[1], writeArg);
                    return true;
                case DbSqlFunction.UnixSeconds:
                    FloorSeconds(ref w, default, args[0], writeArg);
                    return true;
                case DbSqlFunction.DatePart:
                    {
                        var part = (DbDatePart)((DbLiteralNode)args[1].Node).Value;
                        if (part == DbDatePart.IsoDayOfWeek)
                        {
                            w.Append("(WEEKDAY(");
                            writeArg(ref w, args[0]);
                            w.Append(") + 1)");
                            return true;
                        }
                        w.Append(part switch
                        {
                            DbDatePart.Year => "YEAR(",
                            DbDatePart.Month => "MONTH(",
                            DbDatePart.Day => "DAY(",
                            DbDatePart.Hour => "HOUR(",
                            DbDatePart.Minute => "MINUTE(",
                            DbDatePart.Second => "SECOND(",
                            _ => "DAYOFYEAR(",
                        });
                        writeArg(ref w, args[0]);
                        w.Append(')');
                        return true;
                    }
                case DbSqlFunction.ToDateOnly:
                    Call(ref w, "DATE", args, writeArg);
                    return true;
                case DbSqlFunction.StoredValue:
                    {
                        // a [DbRoundtrip] column where SQL needs its value
                        var c = (DbColumnNode)args[0].Node;
                        if (c.Column.Stored == DbStoredForm.CharCode)
                        {
                            // the UTF-16 code unit (big endian bytes) as text
                            w.Append("CONVERT(CONVERT(UNHEX(LPAD(HEX(");
                            writeArg(ref w, args[0]);
                            w.Append("), 4, '0')) USING utf16) USING utf8mb4)");
                            return true;
                        }
                        if ((Nullable.GetUnderlyingType(c.Column.Member.Type) ?? c.Column.Member.Type) == typeof(TimeOnly))
                            TicksToTime(ref w, args[0], writeArg);
                        else
                            TicksToDateTime(ref w, args[0], writeArg);
                        return true;
                    }
                case DbSqlFunction.TicksToDateTime:
                    TicksToDateTime(ref w, args[0], writeArg);
                    return true;
                case DbSqlFunction.TicksToTime:
                    TicksToTime(ref w, args[0], writeArg);
                    return true;
                case DbSqlFunction.DateTimeToTicks:
                    w.Append("((TIMESTAMPDIFF(MICROSECOND, CAST('1970-01-01' AS DATETIME(6)), ");
                    writeArg(ref w, args[0]);
                    w.Append(") + 62135596800000000) * 10)");
                    return true;
                case DbSqlFunction.TimeToTicks:
                    w.Append("((HOUR(");
                    writeArg(ref w, args[0]);
                    w.Append(") * 3600 + MINUTE(");
                    writeArg(ref w, args[0]);
                    w.Append(") * 60 + SECOND(");
                    writeArg(ref w, args[0]);
                    w.Append(")) * 10000000 + MICROSECOND(");
                    writeArg(ref w, args[0]);
                    w.Append(") * 10)");
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Ticks (100 ns since 0001-01-01 UTC) as a DATETIME(6): microseconds since 1970 added to 1970-01-01 (floored: ticks are never negative)
        /// </summary>
        void TicksToDateTime(ref DbSqlWriter w, in DbExprArg ticks, DbExprWriter writeArg)
        {
            w.Append("TIMESTAMPADD(MICROSECOND, ");
            Primary(ref w, ticks);
            w.Append(" DIV 10 - 62135596800000000, CAST('1970-01-01' AS DATETIME(6)))");
        }

        /// <summary>
        /// Ticks since midnight as a TIME(6) (microseconds, floored)
        /// </summary>
        void TicksToTime(ref DbSqlWriter w, in DbExprArg ticks, DbExprWriter writeArg)
        {
            w.Append("CAST(TIMESTAMPADD(MICROSECOND, ");
            Primary(ref w, ticks);
            w.Append(" DIV 10, CAST('2000-01-01' AS DATETIME(6))) AS TIME(6))");
        }

        /// <summary> a DIV b for integer operands (C# truncation), a / b otherwise (division by zero is NULL in a SELECT: a documented deviation) </summary>
        public override void Divide(ref DbSqlWriter w, in DbExprArg a, in DbExprArg b, bool integer, DbExprWriter writeArg)
        {
            WriteOperand(ref w, a.Node, 8);
            w.Append(integer ? " DIV " : " / ");
            WriteOperand(ref w, b.Node, 9);
        }

        /// <summary> `c` / `c` DESC (MySql sorts NULLs first ascending, last descending: the portable rule) </summary>
        public override void OrderTerm(ref DbSqlWriter w, in DbExprArg term, bool descending, DbExprWriter writeArg)
        {
            writeArg(ref w, term);
            if (descending)
                w.Append(" DESC");
        }

        /// <summary> CAST(x AS SIGNED / UNSIGNED / DECIMAL(p,s) / DOUBLE / CHAR / BINARY / DATE / DATETIME(n) / JSON) </summary>
        public override void CastTo(ref DbSqlWriter w, in DbExprArg value, in DbColumnType type, DbExprWriter writeArg)
        {
            if (NoCastDouble && (type.Kind == DbTypeKind.Float32 || type.Kind == DbTypeKind.Float64))
            {
                // MySql before 8.0.17 has no CAST(x AS DOUBLE): times a DOUBLE literal converts to DOUBLE (strings by their numeric prefix, as CAST does)
                w.Append("((");
                writeArg(ref w, value);
                w.Append(") * 1E0)");
                return;
            }
            w.Append("CAST(");
            writeArg(ref w, value);
            w.Append(" AS ");
            switch (type.Kind)
            {
                case DbTypeKind.Bool:
                case DbTypeKind.Int8:
                case DbTypeKind.Int16:
                case DbTypeKind.Int32:
                case DbTypeKind.Int64:
                case DbTypeKind.TimeSpan:
                    w.Append("SIGNED");
                    break;
                case DbTypeKind.UInt8:
                case DbTypeKind.UInt16:
                case DbTypeKind.UInt32:
                case DbTypeKind.UInt64:
                    w.Append("UNSIGNED");
                    break;
                case DbTypeKind.Decimal:
                    w.Append("DECIMAL(");
                    w.Append(type.Precision == 0 ? 19 : type.Precision);
                    w.Append(',');
                    w.Append(type.Precision == 0 ? 4 : type.Scale);
                    w.Append(')');
                    break;
                case DbTypeKind.Float32:
                case DbTypeKind.Float64:
                    w.Append("DOUBLE");
                    break;
                case DbTypeKind.Binary:
                case DbTypeKind.FixedBinary:
                case DbTypeKind.Blob:
                case DbTypeKind.Guid:
                    w.Append("BINARY");
                    break;
                case DbTypeKind.Date:
                    w.Append("DATE");
                    break;
                case DbTypeKind.DateTime:
                case DbTypeKind.LocalDateTime:
                case DbTypeKind.DateTimeOffset:
                    w.Append("DATETIME(");
                    w.Append(type.Precision == 0 ? 6 : type.Precision);
                    w.Append(')');
                    break;
                case DbTypeKind.Time:
                    w.Append("TIME(6)");
                    break;
                case DbTypeKind.Json:
                    w.Append("JSON");
                    break;
                default:
                    w.Append("CHAR");
                    break;
            }
            w.Append(')');
        }

        /// <summary> CONCAT(COALESCE(a, ''), COALESCE(b, '')) (never CONCAT_WS: it drops separators next to NULLs) </summary>
        public override void Concat(ref DbSqlWriter w, ReadOnlySpan<DbExprArg> parts, DbExprWriter writeArg)
        {
            w.Append("CONCAT(");
            for (var i = 0; i < parts.Length; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                w.Append("COALESCE(");
                writeArg(ref w, parts[i]);
                w.Append(", '')");
            }
            w.Append(')');
        }

        /// <summary> `Enabled` / NOT `Enabled` </summary>
        public override void BoolPredicate(ref DbSqlWriter w, in DbExprArg value, bool negate, DbExprWriter writeArg)
        {
            if (negate)
                w.Append("NOT ");
            writeArg(ref w, value);
        }

        /// <summary> LIKE, REGEXP_LIKE(v, p, 'c' / 'i') (ICU, case sensitivity explicit; MariaDB: v REGEXP CONCAT('(?i)' / '(?-i)', p), PCRE), MATCH ... AGAINST (boolean mode), BETWEEN </summary>
        public override bool Predicate(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            switch (function)
            {
                case DbSqlFunction.Like:
                    writeArg(ref w, args[0]);
                    w.Append(" LIKE ");
                    writeArg(ref w, args[1]);
                    return true;
                case DbSqlFunction.Regex:
                    if (MariaDb)
                    {
                        w.Append('(');
                        writeArg(ref w, args[0]);
                        w.Append(args.Length > 2 && args[2].Node is DbLiteralNode { Value: true } ? " REGEXP CONCAT('(?i)', " : " REGEXP CONCAT('(?-i)', ");
                        writeArg(ref w, args[1]);
                        w.Append("))");
                        return true;
                    }
                    w.Append("REGEXP_LIKE(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(args.Length > 2 && args[2].Node is DbLiteralNode { Value: true } ? ", 'i')" : ", 'c')");
                    return true;
                case DbSqlFunction.Match:
                case DbSqlFunction.MatchPrefixes:
                case DbSqlFunction.Between:
                    return Function(ref w, function, args, writeArg);
            }
            return LibraryFunction(ref w, function, args, writeArg) || base.Function(ref w, function, args, writeArg);
        }

        /// <summary> SET SESSION sql_mode = '...', time_zone = '+00:00', innodb_lock_wait_timeout = DbParams.LockWaitSeconds </summary>
        public override void SessionPrologue(ref DbSqlWriter w, DbParams p)
        {
            w.Append("SET SESSION sql_mode = '");
            w.Append(SqlMode);
            w.Append("', time_zone = '+00:00', innodb_lock_wait_timeout = ");
            w.Append(p?.LockWaitSeconds ?? LockWait);
            if (SnapshotConflicts)
                w.Append(", innodb_snapshot_isolation = ON");
        }

        /// <summary>
        /// SET TRANSACTION ISOLATION LEVEL x; START TRANSACTION (Snapshot: REPEATABLE READ + START TRANSACTION WITH CONSISTENT SNAPSHOT, Locked: READ
        /// COMMITTED with locking reads, Serializable: SERIALIZABLE)
        /// </summary>
        public override void BeginTransaction(ref DbSqlWriter w, DbTxMode mode)
        {
            w.Append("SET TRANSACTION ISOLATION LEVEL ");
            w.Append(mode switch
            {
                DbTxMode.Snapshot => "REPEATABLE READ",
                DbTxMode.Serializable => "SERIALIZABLE",
                _ => "READ COMMITTED",
            });
            w.StatementEnd();
            w.Append(mode == DbTxMode.Snapshot ? "START TRANSACTION WITH CONSISTENT SNAPSHOT" : "START TRANSACTION");
        }

        /// <summary> SET SESSION name = value </summary>
        public override void SetSession(ref DbSqlWriter w, String name, String value)
        {
            ValidateIdentifier(name, "session setting");
            w.Append("SET SESSION ");
            w.Append(name);
            w.Append(" = ");
            SessionValue(ref w, value);
        }

        /// <summary> SELECT ROW_COUNT(), LAST_INSERT_ID(): MySqlConnector reports neither per MySqlBatchCommand (found rows semantics, as the single statements) </summary>
        internal override String BatchProbe => "SELECT ROW_COUNT(), LAST_INSERT_ID()";

        /// <summary>
        /// The results are collected in the user variable @swdb_r. It is written as an executable comment of MySql 8+: the connector takes every
        /// other @name as a missing parameter (AllowUserVariables is off, so a forgotten parameter of raw SQL is an error instead of a NULL) and
        /// skips comments. MariaDB doesn't execute comments of MySql 5.7+ versions: its own executable comment (/*M!100000 ... */) there.
        /// </summary>
        internal override DbBatchCollect BatchCollect => MariaDb ? CollectMaria : OldBatchCollect ? Collect57 : Collect;

        /// <summary>
        /// MySql before 8.0 skips the /*!80000 */ comments: the variable is written as a comment of every MySql 5.x (/*!50000 */)
        /// </summary>
        static readonly DbBatchCollect Collect57 = new()
        {
            First = "SET /*!50000 @swdb_r */=CONCAT_WS(',',?,ROW_COUNT(),LAST_INSERT_ID())",
            Next = "SET /*!50000 @swdb_r */=CONCAT_WS(',',/*!50000 @swdb_r */,ROW_COUNT(),LAST_INSERT_ID())",
            Last = "SELECT CONCAT_WS(',',/*!50000 @swdb_r */,ROW_COUNT(),LAST_INSERT_ID())",
            Only = "SELECT CONCAT_WS(',',?,ROW_COUNT(),LAST_INSERT_ID())",
            Read = "SELECT /*!50000 @swdb_r */",
        };

        static readonly DbBatchCollect CollectMaria = new()
        {
            First = "SET /*M!100000 @swdb_r */=CONCAT_WS(',',?,ROW_COUNT(),LAST_INSERT_ID())",
            Next = "SET /*M!100000 @swdb_r */=CONCAT_WS(',',/*M!100000 @swdb_r */,ROW_COUNT(),LAST_INSERT_ID())",
            Last = "SELECT CONCAT_WS(',',/*M!100000 @swdb_r */,ROW_COUNT(),LAST_INSERT_ID())",
            Only = "SELECT CONCAT_WS(',',?,ROW_COUNT(),LAST_INSERT_ID())",
            Read = "SELECT /*M!100000 @swdb_r */",
        };

        static readonly DbBatchCollect Collect = new()
        {
            First = "SET /*!80000 @swdb_r */=CONCAT_WS(',',?,ROW_COUNT(),LAST_INSERT_ID())",
            Next = "SET /*!80000 @swdb_r */=CONCAT_WS(',',/*!80000 @swdb_r */,ROW_COUNT(),LAST_INSERT_ID())",
            Last = "SELECT CONCAT_WS(',',/*!80000 @swdb_r */,ROW_COUNT(),LAST_INSERT_ID())",
            Only = "SELECT CONCAT_WS(',',?,ROW_COUNT(),LAST_INSERT_ID())",
            Read = "SELECT /*!80000 @swdb_r */",
        };

        /// <summary>
        /// AUTO_INCREMENT values of a session strictly increase in every innodb_autoinc_lock_mode (2 only lets other sessions take ids in between),
        /// LAST_INSERT_ID() is the first id of a multi row INSERT
        /// </summary>
        internal override bool ProvesIdentities => true;

        /// <summary>
        /// Text columns read from the row's UTF-8 bytes through a <see cref="DbTextCache"/> (see <see cref="MySqlText"/>)
        /// </summary>
        internal override System.Reflection.MethodInfo TextRead => MySqlText.ReadMethod;

        internal override System.Reflection.MethodInfo Utf8Read => MySqlText.Utf8Method;

        /// <summary>
        /// MySqlConnector's typed getters throw InvalidCastException on NULL (Row.GetColumnReader, GetString = GetValue as string ?? throw,
        /// GetFieldValue&lt;T&gt; of other types = (T)GetValue), MySqlText.Read falls back to GetString
        /// </summary>
        internal override bool NullReadThrows(System.Data.Common.DbDataReader r) => r is MySqlConnector.MySqlDataReader;

        /// <summary> SET SESSION innodb_lock_wait_timeout = n (DbSession.LockWaitSeconds / DbRunOptions.LockWaitSeconds; the prologue restores the default) </summary>
        internal override void LockWaitSetting(ref DbSqlWriter w, int seconds)
        {
            w.Append("SET SESSION innodb_lock_wait_timeout = ");
            w.Append(Math.Max(1, seconds));
        }

        /// <summary>
        /// EXPLAIN / EXPLAIN ANALYZE (MariaDB: EXPLAIN / ANALYZE FORMAT=JSON: one text column, its traditional form is a 10 column table).
        /// MySql: EXPLAIN FORMAT=TREE (8.0.16+, else FORMAT=JSON: the traditional form is a 12 column table), EXPLAIN ANALYZE from 8.0.18 (else a usage error)
        /// </summary>
        internal override void Explain(ref DbSqlWriter w, bool analyze)
        {
            if (MariaDb)
            {
                w.Append(analyze ? "ANALYZE FORMAT=JSON " : "EXPLAIN FORMAT=JSON ");
                return;
            }
            if (analyze && NoExplainAnalyze)
                throw Unsupported("ExplainAsync(analyze: true)", "MySql 8.0.18 (EXPLAIN ANALYZE)");
            // one text column whatever the server's explain_format says (a plain EXPLAIN is the 12 column table on a default server)
            w.Append(analyze ? "EXPLAIN ANALYZE " : NoExplainTree ? "EXPLAIN FORMAT=JSON " : "EXPLAIN FORMAT=TREE ");
        }

        /// <summary>
        /// MySql before 8.0 has no RENAME COLUMN: ALTER TABLE t CHANGE COLUMN `a` `b` {the reported definition} (metadata only when the
        /// definition is unchanged). Only for columns the catalog describes completely (no default, generated expression, comment, date / time
        /// type): else nothing (no fix, the member stays adopted onto the old column)
        /// </summary>
        public override void RenameColumn(ref DbSqlWriter w, DbTableRef table, String from, String to, DbColumnInfo actual)
        {
            if (MariaDb || !Old57)
            {
                RenameColumn(ref w, table, from, to);
                return;
            }
            if (actual == null || String.IsNullOrEmpty(actual.RawType) || actual.Default != null || actual.Computed != null || actual.Comment != null)
                return;
            var raw = actual.RawType;
            if (raw.StartsWith("date", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("time", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("year", StringComparison.OrdinalIgnoreCase))
                return;
            foreach (var ch in raw)
                if (!(Char.IsAsciiLetterOrDigit(ch) || ch == '(' || ch == ')' || ch == ',' || ch == ' '))
                    return;     // enum / set value lists: not restated
            w.Append("ALTER TABLE ");
            w.Table(table);
            w.Append(" CHANGE COLUMN ");
            QuoteIdentifier(ref w, from.AsSpan());
            w.Append(' ');
            QuoteIdentifier(ref w, to.AsSpan());
            w.Append(' ');
            w.Append(raw);
            if (actual.CharSet != null && actual.Collation != null)
            {
                ValidateIdentifier(actual.CharSet, "character set");
                ValidateIdentifier(actual.Collation, "collation");
                w.Append(" CHARACTER SET ");
                w.Append(actual.CharSet);
                w.Append(" COLLATE ");
                w.Append(actual.Collation);
            }
            w.Append(actual.Nullable ? " NULL" : " NOT NULL");
            if (actual.Identity)
                w.Append(" AUTO_INCREMENT");
        }

        /// <summary>
        /// The usage error of a feature the connected server version lacks (thrown before anything is sent)
        /// </summary>
        internal DbUsageException Unsupported(String what, String needs)
            => new DbUsageException(String.Concat(what, " is not supported by MySql ", ServerText, ": it needs ", needs, " or newer"), DbUsageRule.NotSupportedByProvider);

        /// <summary> EXPLAIN FORMAT=JSON (MySql and MariaDB: one row, one JSON text) </summary>
        internal override bool ExplainJson(ref DbSqlWriter w)
        {
            w.Append("EXPLAIN FORMAT=JSON ");
            return true;
        }

        /// <summary> /*+ MAX_EXECUTION_TIME(ms) */ (MySql 5.7.8+, SELECT only); MariaDB has no such hint (it ignores optimizer hint comments): nothing </summary>
        internal override bool SelectTimeLimit(ref DbSqlWriter w, int milliseconds)
        {
            if (MariaDb || milliseconds <= 0)
                return false;
            w.Append("/*+ MAX_EXECUTION_TIME(");
            w.Append(milliseconds);
            w.Append(") */ ");
            return true;
        }

        /// <summary> Nothing: MySql accepts explicit AUTO_INCREMENT values and moves the counter itself </summary>
        public override void ExplicitIdentity(ref DbSqlWriter w, DbTableDef table, bool before) { }

        /// <summary> SAVEPOINT `n` / RELEASE SAVEPOINT `n` / ROLLBACK TO SAVEPOINT `n` </summary>
        public override void Savepoint(ref DbSqlWriter w, String name, DbSavepointOp op)
        {
            w.Append(op switch
            {
                DbSavepointOp.Create => "SAVEPOINT ",
                DbSavepointOp.Release => "RELEASE SAVEPOINT ",
                _ => "ROLLBACK TO SAVEPOINT ",
            });
            QuoteIdentifier(ref w, name.AsSpan());
        }

        sealed class BigEndianGuidComparer : IComparer<Guid>
        {
            public static readonly BigEndianGuidComparer Instance = new();

            public int Compare(Guid x, Guid y)
            {
                Span<byte> a = stackalloc byte[16];
                Span<byte> b = stackalloc byte[16];
                x.TryWriteBytes(a, true, out _);
                y.TryWriteBytes(b, true, out _);
                return a.SequenceCompareTo(b);
            }
        }

        /// <summary> Binary collations sort by code point (ordinal), BINARY(16) guids by their big endian bytes, the rest by their natural order </summary>
        public override IComparer<T> KeyComparer<T>(in DbColumnType type)
        {
            if (typeof(T) == typeof(String))
                return (IComparer<T>)(Object)((type.Text & DbTextOptions.CaseInsensitive) != 0 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (typeof(T) == typeof(Guid) && type.Kind == DbTypeKind.Guid)
                return (IComparer<T>)(Object)BigEndianGuidComparer.Instance;
            return Comparer<T>.Default;
        }

        /// <summary> `t` PARTITION (`p202611`, `p202612`) (names: p&lt;yyyyMM&gt; / p&lt;yyyyMMdd&gt; / p&lt;yyyy&gt;, overflow pmax; an unknown name fails with PartitionMissing) </summary>
        public override void PartitionSelection(ref DbSqlWriter w, DbTableRef table, DbTableDef def, ReadOnlySpan<String> partitions)
        {
            w.Table(table);
            w.Append(" PARTITION (");
            for (var i = 0; i < partitions.Length; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                QuoteIdentifier(ref w, partitions[i].AsSpan());
            }
            w.Append(')');
        }

        /// <summary> CREATE DATABASE IF NOT EXISTS `s` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin (resolved per flavor, see MySqlDbParams.CharSetCollate) </summary>
        public override void CreateSchema(ref DbSqlWriter w, String schema, bool ifNotExists)
        {
            w.Append(ifNotExists ? "CREATE DATABASE IF NOT EXISTS " : "CREATE DATABASE ");
            QuoteIdentifier(ref w, schema.AsSpan());
            w.Append(" CHARACTER SET ");
            w.Append(CharSet);
            w.Append(" COLLATE ");
            w.Append(Collate);
        }

        void Comment(ref DbSqlWriter w, String s) => QuotedString(ref w, s, true);

        void ColumnDefinition(ref DbSqlWriter w, DbColumnDef c)
        {
            QuoteIdentifier(ref w, c.Name.AsSpan());
            w.Append(' ');
            ColumnType(ref w, c.Type);
            if (c.Computed != null)
            {
                w.Append(" GENERATED ALWAYS AS (");
                w.Append(c.Computed);
                w.Append(c.ComputedStored ? ") STORED" : ") VIRTUAL");
            }
            // MariaDb has no NULL / NOT NULL on a generated column (a syntax error): its nullability follows the expression
            if (!(MariaDb && c.Computed != null))
                w.Append(c.Nullable ? " NULL" : " NOT NULL");
            if (c.Identity)
                w.Append(" AUTO_INCREMENT");
            if (c.Computed == null)
            {
                // MySql before 8.0.13: literal defaults only (CURRENT_TIMESTAMP for date times), no (expression) defaults: no UUID_TO_BIN
                // Guid default, no ticks Now default of a [DbRoundtrip] date time
                if (!MariaDb && Old57 && (c.Default != null && c.Default.StartsWith('(') || c.Default == null && c.DefaultKind == DbDefaultKind.NewGuid))
                    throw Unsupported(String.Concat("The server side default of column ", c.Name, " (", c.Default ?? "[DbDefault(NewGuid)]", ")"), "MySql 8.0.13 (expression defaults)");
                if (c.Default != null)
                {
                    w.Append(" DEFAULT ");
                    w.Append(c.Default);
                }
                else
                    switch (c.DefaultKind)
                    {
                        case DbDefaultKind.Now:
                            // UTC_TIMESTAMP: CURRENT_TIMESTAMP follows the time zone of the INSERTING session, and the default is for rows
                            // written by other means (other clients, scripts) whose sessions are not UTC. MySql before 8.0.13 only allows
                            // CURRENT_TIMESTAMP (no expression defaults)
                            w.Append(!MariaDb && Old57 ? " DEFAULT CURRENT_TIMESTAMP(" : " DEFAULT (UTC_TIMESTAMP(");
                            w.Append(c.Type.Precision);
                            w.Append(!MariaDb && Old57 ? ")" : "))");
                            break;
                        case DbDefaultKind.NewGuid:
                            // MariaDB 11.7+: UUID_v4 (random); the 36 character text as the 16 bytes in text order, like UUID_TO_BIN. Older
                            // MariaDB: UUID() (version 1: unique, not random)
                            w.Append(MariaDb ? (NoUuidV4 ? " DEFAULT (UNHEX(REPLACE(UUID(), '-', '')))" : " DEFAULT (UNHEX(REPLACE(UUID_v4(), '-', '')))") : " DEFAULT (UUID_TO_BIN(UUID()))");
                            break;
                        case DbDefaultKind.Empty:
                            w.Append(" DEFAULT ");
                            Literal(ref w, c.ClrDefault ?? (c.Member.UnderlyingType == typeof(String) ? "" : null));
                            break;
                    }
            }
            if (c.Comment != null)
            {
                w.Append(" COMMENT ");
                Comment(ref w, c.Comment);
            }
        }

        void IndexColumns(ref DbSqlWriter w, DbIndexDef ix)
        {
            w.Append('(');
            for (var i = 0; i < ix.Columns.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                var c = ix.Columns[i];
                QuoteIdentifier(ref w, c.Column.AsSpan());
                if (c.PrefixLength > 0)
                {
                    w.Append('(');
                    w.Append(c.PrefixLength);
                    w.Append(')');
                }
                if (c.Descending)
                    w.Append(" DESC");
            }
            w.Append(')');
        }

        void IndexDefinition(ref DbSqlWriter w, DbIndexDef ix)
        {
            w.Append(ix.FullText ? "FULLTEXT KEY " : ix.Unique ? "UNIQUE KEY " : String.Equals(ix.Method, "SPATIAL", StringComparison.OrdinalIgnoreCase) ? "SPATIAL KEY " : "KEY ");
            QuoteIdentifier(ref w, ix.Name.AsSpan());
            w.Append(' ');
            IndexColumns(ref w, ix);
            if (ix.FullText && ix.Parser != null)
            {
                w.Append(" WITH PARSER ");
                w.Append(ix.Parser);
            }
            else if (String.Equals(ix.Method, "HASH", StringComparison.OrdinalIgnoreCase) || String.Equals(ix.Method, "BTREE", StringComparison.OrdinalIgnoreCase))
            {
                w.Append(" USING ");
                w.Append(ix.Method.ToUpperInvariant());
            }
        }

        static bool QuotedOption(String option) => option.Equals("COMPRESSION", StringComparison.OrdinalIgnoreCase) || option.Equals("ENCRYPTION", StringComparison.OrdinalIgnoreCase)
            || option.Equals("DATA DIRECTORY", StringComparison.OrdinalIgnoreCase) || option.Equals("INDEX DIRECTORY", StringComparison.OrdinalIgnoreCase);

        void Option(ref DbSqlWriter w, String option, String value)
        {
            w.Append(option.ToUpperInvariant());
            w.Append('=');
            if (QuotedOption(option) && !value.StartsWith('\''))
                Comment(ref w, value);
            else
                w.Append(value);
        }

        void PartitionBound(ref DbSqlWriter w, Object upper, bool columns)
        {
            w.Append(" VALUES LESS THAN ");
            if (upper == null)
            {
                w.Append(columns ? "(MAXVALUE)" : "MAXVALUE");
                return;
            }
            w.Append('(');
            if (upper is DateTime dt)
            {
                w.Append('\'');
                w.Append(dt.ToString(dt.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                w.Append('\'');
            }
            else
                Literal(ref w, upper);
            w.Append(')');
        }

        void PartitionDefinition(ref DbSqlWriter w, String name, Object upper, String location, bool columns)
        {
            w.Append("PARTITION ");
            QuoteIdentifier(ref w, name.AsSpan());
            PartitionBound(ref w, upper, columns);
            if (location != null)
            {
                w.Append(" DATA DIRECTORY = ");
                Comment(ref w, location);
            }
        }

        static String Location(DbTableDef table, int i)
        {
            var l = table.PartitionLocations;
            return l == null || l.Count == 0 ? null : l[i % l.Count];
        }

        /// <summary>
        /// ByKey: PARTITION BY KEY(`a`, `b`) PARTITIONS 4, with locations (DbTableOptions.PartitionLocations, else MySqlDbParams.Partitions)
        /// PARTITION BY KEY(`a`) PARTITIONS 4 (PARTITION p0 DATA DIRECTORY = '/d0', PARTITION p1 DATA DIRECTORY = '/d1', ...) round robin.
        /// KEY hashes the column values with the server's own function (no expression), the same on MySql 5.7, 8+ and MariaDB.
        /// </summary>
        void PartitionByKey(ref DbSqlWriter w, DbTableDef table, DbKeyPartitioning kp)
        {
            w.Append("PARTITION BY KEY(");
            for (var i = 0; i < kp.Members.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                QuoteIdentifier(ref w, table.ByMember[table.Map.Find(kp.Members[i]).Index].Name.AsSpan());
            }
            w.Append(") PARTITIONS ");
            w.Append(kp.Count.ToString(CultureInfo.InvariantCulture));
            var l = table.PartitionLocations ?? DefaultPartitionLocations;
            if (l == null || l.Count == 0)
                return;
            w.Append(" (");
            for (var i = 0; i < kp.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                w.Append("PARTITION ");
                QuoteIdentifier(ref w, String.Concat("p", i.ToString(CultureInfo.InvariantCulture)).AsSpan());
                w.Append(" DATA DIRECTORY = ");
                Comment(ref w, l[i % l.Count]);
            }
            w.Append(')');
        }

        void PartitionBy(ref DbSqlWriter w, DbTableDef table, DbRangePartitioning rp)
        {
            var col = table.ByMember[table.Map.Find(rp.Member).Index];
            var columns = rp.Interval != null;
            w.Append(columns ? "PARTITION BY RANGE COLUMNS(" : "PARTITION BY RANGE (");
            QuoteIdentifier(ref w, col.Name.AsSpan());
            w.Append(") (");
            var parts = rp.Initial(table.Time.GetUtcNow().UtcDateTime);
            var i = 0;
            for (; i < parts.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                PartitionDefinition(ref w, parts[i].Name, parts[i].UpperBound, Location(table, i), columns);
            }
            if (rp.Overflow)
            {
                if (i > 0)
                    w.Append(", ");
                PartitionDefinition(ref w, "pmax", null, Location(table, i), columns);
            }
            w.Append(')');
        }

        /// <summary>
        /// Only issued for tables the CATALOG reported missing (CREATE TABLE IF NOT EXISTS on an existing table still takes a metadata lock on
        /// the name, which queues behind long readers), on the DDL session with lock_wait_timeout = 3 and retry. IF NOT EXISTS stays as a race guard.
        /// CREATE TABLE IF NOT EXISTS `s`.`t` (
        ///   `Id` BIGINT NOT NULL AUTO_INCREMENT,
        ///   `Time` DATETIME(6) NOT NULL,
        ///   `Name` VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT '',
        ///   PRIMARY KEY (`Id`, `Time`),             (a partitioned table: every unique key, the primary key included, contains the partition column)
        ///   UNIQUE KEY `UX_t_Name_Time` (`Name`, `Time`),          (default names: UX_ / IX_&lt;table&gt;_&lt;members joined by _&gt;)
        ///   KEY `IX_t_UserId_Time` (`UserId`, `Time` DESC),
        ///   FULLTEXT KEY `FullText` (`Title`, `Text`) WITH PARSER ngram
        /// ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_bin ROW_FORMAT=DYNAMIC COMMENT='...'
        /// PARTITION BY RANGE COLUMNS(`Time`) (PARTITION p202611 VALUES LESS THAN ('2026-12-01'), ..., PARTITION pmax VALUES LESS THAN (MAXVALUE))
        ///
        /// Partitioning is part of CREATE TABLE (a later ALTER ... PARTITION BY would be a full rebuild).
        /// </summary>
        public override void CreateTable(ref DbSqlWriter w, DbTableDef table, bool ifNotExists)
        {
            w.Append(ifNotExists ? "CREATE TABLE IF NOT EXISTS " : "CREATE TABLE ");
            w.Table(table.Ref);
            w.Append(" (");
            var first = true;
            foreach (var c in table.Columns)
            {
                if (!first)
                    w.Append(", ");
                first = false;
                ColumnDefinition(ref w, c);
            }
            if (table.PrimaryKey.Count > 0)
            {
                w.Append(", PRIMARY KEY (");
                for (var i = 0; i < table.PrimaryKey.Count; ++i)
                {
                    if (i > 0)
                        w.Append(", ");
                    QuoteIdentifier(ref w, table.PrimaryKey[i].Name.AsSpan());
                }
                w.Append(')');
            }
            if (table.Identity != null && (table.PrimaryKey.Count == 0 || table.PrimaryKey[0] != table.Identity))
            {
                // AUTO_INCREMENT needs an index starting with the column
                var indexed = false;
                foreach (var ix in table.Indices)
                    indexed |= ix.Columns.Count > 0 && ix.Columns[0].Column == table.Identity.Name;
                if (!indexed)
                {
                    w.Append(", KEY ");
                    QuoteIdentifier(ref w, String.Concat("IX_", table.Ref.Name, "_", table.Identity.Name).AsSpan());
                    w.Append(" (");
                    QuoteIdentifier(ref w, table.Identity.Name.AsSpan());
                    w.Append(')');
                }
            }
            foreach (var ix in table.Indices)
            {
                w.Append(", ");
                IndexDefinition(ref w, ix);
            }
            w.Append(") ");
            var opts = table.Options;
            Option(ref w, "ENGINE", opts != null && opts.TryGetValue("ENGINE", out var engine) ? engine : "InnoDB");
            w.Append(" DEFAULT CHARSET=");
            w.Append(CharSet);
            w.Append(" COLLATE=");
            w.Append(Collate);
            if (opts != null)
                foreach (var kv in opts)
                {
                    if (kv.Key.Equals("ENGINE", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("COMMENT", StringComparison.OrdinalIgnoreCase) || kv.Value == null)
                        continue;
                    w.Append(' ');
                    Option(ref w, kv.Key, kv.Value);
                }
            if (table.Comment != null)
            {
                w.Append(" COMMENT=");
                Comment(ref w, table.Comment);
            }
            if (table.Partitioning is DbRangePartitioning rp)
            {
                w.Append(' ');
                PartitionBy(ref w, table, rp);
            }
            else if (table.Partitioning is DbKeyPartitioning kp)
            {
                w.Append(' ');
                PartitionByKey(ref w, table, kp);
            }
        }

        /// <summary> DROP TABLE [IF EXISTS] `s`.`t` </summary>
        public override void DropTable(ref DbSqlWriter w, DbTableRef table, bool ifExists)
        {
            w.Append(ifExists ? "DROP TABLE IF EXISTS " : "DROP TABLE ");
            w.Table(table);
        }

        /// <summary> ALTER TABLE `t` ADD COLUMN `c` ... (ALGORITHM=INSTANT where the server can) </summary>
        public override void AddColumn(ref DbSqlWriter w, DbTableDef table, DbColumnDef column)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" ADD COLUMN ");
            ColumnDefinition(ref w, column);
            if (Caps.InstantAddColumn)
                w.Append(", ALGORITHM=INSTANT");
        }

        /// <summary> ALTER TABLE `t` MODIFY COLUMN `c` ... (keeps position: never FIRST / AFTER, column order is not fixed by rebuilding the table) </summary>
        public override void AlterColumn(ref DbSqlWriter w, DbTableDef table, DbColumnDef column, DbColumnInfo actual)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" MODIFY COLUMN ");
            ColumnDefinition(ref w, column);
        }

        /// <summary> ALTER TABLE `t` DROP COLUMN `c` </summary>
        public override void DropColumn(ref DbSqlWriter w, DbTableDef table, String column)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" DROP COLUMN ");
            QuoteIdentifier(ref w, column.AsSpan());
        }

        /// <summary> ALTER TABLE `t` ADD [UNIQUE|FULLTEXT] INDEX `ix` (...), ALGORITHM=INPLACE, LOCK=NONE </summary>
        public override void CreateIndex(ref DbSqlWriter w, DbTableDef table, DbIndexDef index)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(index.FullText ? " ADD FULLTEXT INDEX " : index.Unique ? " ADD UNIQUE INDEX " : " ADD INDEX ");
            QuoteIdentifier(ref w, index.Name.AsSpan());
            w.Append(' ');
            IndexColumns(ref w, index);
            if (index.FullText && index.Parser != null)
            {
                w.Append(" WITH PARSER ");
                w.Append(index.Parser);
            }
            if (!index.FullText)
                w.Append(", ALGORITHM=INPLACE, LOCK=NONE");
        }

        /// <summary> ALTER TABLE `t` DROP INDEX `ix` </summary>
        public override void DropIndex(ref DbSqlWriter w, DbTableDef table, String index)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" DROP INDEX ");
            QuoteIdentifier(ref w, index.AsSpan());
        }

        /// <summary> ALTER TABLE `t` DROP PRIMARY KEY, ADD PRIMARY KEY (`Id`, `MemberId`) </summary>
        public override void ReplacePrimaryKey(ref DbSqlWriter w, DbTableDef table)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" DROP PRIMARY KEY");
            if (table.PrimaryKey.Count == 0)
                return;
            w.Append(", ADD PRIMARY KEY (");
            for (var i = 0; i < table.PrimaryKey.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                QuoteIdentifier(ref w, table.PrimaryKey[i].Name.AsSpan());
            }
            w.Append(')');
        }

        /// <summary> ALTER TABLE `t` ROW_FORMAT=COMPRESSED, COMPRESSION='lz4' </summary>
        public override void AlterTableOptions(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbOptionDiff> changes)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            var first = true;
            foreach (var c in changes)
            {
                if (c.Expected == null)
                    continue;
                w.Append(first ? " " : ", ");
                first = false;
                if (c.Option.Equals("COMMENT", StringComparison.OrdinalIgnoreCase))
                {
                    w.Append("COMMENT=");
                    Comment(ref w, c.Expected);
                }
                else
                    Option(ref w, c.Option, c.Expected);
            }
        }

        /// <summary>
        /// Create:       ALTER TABLE `t` PARTITION BY RANGE COLUMNS(`Time`) (PARTITION p202611 VALUES LESS THAN ('2026-12-01'), ..., PARTITION pmax VALUES LESS THAN (MAXVALUE))
        /// All partition DDL runs on its own session with SET SESSION lock_wait_timeout = 3 (an ALTER waiting for a metadata lock behind a long
        /// query blocks every new query on the table: fail fast, retry with backoff, report after N attempts) and never inside a transaction.
        /// Add:          (only after SELECT 1 FROM `t` PARTITION (pmax) LIMIT 1 found NO row: reorganizing a non empty pmax copies its rows)
        ///               ALTER TABLE `t` REORGANIZE PARTITION pmax INTO (PARTITION p202701 VALUES LESS THAN ('2027-02-01'), PARTITION pmax VALUES LESS THAN (MAXVALUE))
        ///               (without an overflow partition: ALTER TABLE `t` ADD PARTITION (PARTITION p202701 VALUES LESS THAN ('2027-02-01')))
        /// Drop:         ALTER TABLE `t` DROP PARTITION p202401, p202402
        /// </summary>
        public override void Partition(ref DbSqlWriter w, DbTableDef table, DbPartitionPlan plan)
        {
            if (plan == null || plan.IsEmpty)
                return;
            var rp = table.Partitioning as DbRangePartitioning;
            var columns = rp?.Interval != null;
            var overflow = rp?.Overflow ?? true;
            var adds = new List<DbPartitionOp>();
            var drops = new List<DbPartitionOp>();
            foreach (var op in plan.Ops)
            {
                switch (op.Kind)
                {
                    case DbPartitionOpKind.Create:
                    case DbPartitionOpKind.Repartition:
                        if (rp != null)
                        {
                            if (w.Length > 0)
                                w.StatementEnd();
                            w.Append("ALTER TABLE ");
                            w.Table(table.Ref);
                            w.Append(' ');
                            PartitionBy(ref w, table, rp);
                        }
                        break;
                    case DbPartitionOpKind.Add:
                    case DbPartitionOpKind.SplitOverflow:
                        adds.Add(op);
                        break;
                    case DbPartitionOpKind.Drop:
                    case DbPartitionOpKind.SwitchOut:
                        drops.Add(op);
                        break;
                }
            }
            if (adds.Count > 0)
            {
                if (w.Length > 0)
                    w.StatementEnd();
                w.Append("ALTER TABLE ");
                w.Table(table.Ref);
                w.Append(overflow ? " REORGANIZE PARTITION `pmax` INTO (" : " ADD PARTITION (");
                for (var i = 0; i < adds.Count; ++i)
                {
                    if (i > 0)
                        w.Append(", ");
                    PartitionDefinition(ref w, adds[i].Name, adds[i].UpperBound, adds[i].Location, columns);
                }
                if (overflow)
                {
                    w.Append(", ");
                    PartitionDefinition(ref w, "pmax", null, null, columns);
                }
                w.Append(')');
            }
            if (drops.Count > 0)
            {
                if (w.Length > 0)
                    w.StatementEnd();
                w.Append("ALTER TABLE ");
                w.Table(table.Ref);
                w.Append(" DROP PARTITION ");
                for (var i = 0; i < drops.Count; ++i)
                {
                    if (i > 0)
                        w.Append(", ");
                    QuoteIdentifier(ref w, drops[i].Name.AsSpan());
                }
            }
        }

        /// <summary> OPTIMIZE TABLE `t` / ANALYZE TABLE `t` </summary>
        public override void Maintenance(ref DbSqlWriter w, DbTableRef table, DbMaintenance op)
        {
            w.Append(op == DbMaintenance.Optimize ? "OPTIMIZE TABLE " : "ANALYZE TABLE ");
            w.Table(table);
        }
    }
}
