using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// Reads table state from information_schema with ONE command of a few statements for ANY number of tables (hundreds of
    /// tables at once): TABLES, COLUMNS, STATISTICS, PARTITIONS, TRIGGERS (+ CHECK_CONSTRAINTS on MariaDB, for JSON columns), one round trip, one
    /// result set each.
    /// Table names are passed as parameters of a bucketed IN list (a power of two up to 1024 names, the last name repeated, so a schema read has
    /// a handful of statement texts, never one per count; above 1024 names the read is split into chunks of 1024). Parameters are coercible, so
    /// the comparison uses the catalog column's own collation: exactly the server's identifier rules (information_schema names are EXPLICIT
    /// utf8mb3_tolower_ci with lower_case_table_names != 0, a JSON_TABLE join would need a COLLATE that both sides can't agree on).
    ///
    /// Normalization (so the comparison is on DbColumnType, never on raw type strings; RawType keeps the server text for messages):
    /// - int(11) display widths are ignored (deprecated since 8.0.17); tinyint(1) -> Bool (the layer's own bool type, legacy small ints are
    ///   read as value != 0), tinyint(n != 1) -> Int8 / UInt8
    /// - bit(1) -> Bool with Custom "bit(1)" (bound as BIT, read as UInt64 through MySqlBitBoolConverter), bit(n) -> Custom "bit(n)"
    /// - Custom carries the MySql variant a neutral kind can't express, for the compat rules: "timestamp" (DateTime, converted through the session
    ///   time zone, ends in 2038), "mediumint" / "mediumint unsigned" (Int32 / UInt32 kinds with a 24 bit range); enum(...) is Kind Enum with the
    ///   COLUMN_TYPE text as Custom; set(...), year, geometry, vector ... are Kind Custom with the COLUMN_TYPE text
    /// - char(n) / varchar(n) -> FixedString / String (Length in characters), tinytext .. longtext -> Text (Length in characters, longtext
    ///   int.MaxValue = unbounded), binary(n) / varbinary(n) -> FixedBinary / Binary, tinyblob .. longblob -> Blob (Length in bytes)
    /// - BINARY(16) is reported as FixedBinary(16) and CHAR(36) / CHAR(32) as FixedString: a Guid member adopts all three (the converters of
    ///   MySqlDialect.GetConverter), byte[16] / string members keep working on them
    /// - MariaDB JSON = LONGTEXT + CHECK (json_valid(col)) -> Json
    /// - COLUMN_DEFAULT: MariaDB returns quoted literals / 'NULL', MySql unquoted -> both normalized to provider literal text ('text' quoted
    ///   with '' doubling, numbers / bit literals / expressions as the server shows them, NULL -> null)
    /// - collation -> DbTextOptions (ascii_* -> Ascii, *_ci -> CaseInsensitive, *_bin / *_cs -> None = case sensitive); the collation itself is
    ///   DbColumnInfo.Collation (DbColumnType.Collation stays null: the core compares text options, a PAD SPACE / accent insensitive collation
    ///   is read from DbColumnInfo.Collation)
    ///
    /// Statistics (TABLE_ROWS, DATA_LENGTH, INDEX_LENGTH, partition row counts / sizes) are selected ONLY when stats are requested. Then the reader
    /// sets information_schema_stats_expiry = 31536000 first, through DbSession.SetSessionAsync (recorded and reverted on dispose): with the
    /// default (86400) an expired entry makes the catalog query open and sample the table itself, a large expiry serves the cached values (never 0,
    /// which forces a refresh of every table).
    /// Names: with lower_case_table_names != 0 the server folds names, so the reader compares schema and table names OrdinalIgnoreCase when
    /// mapping rows back to the requested names (else Ordinal): DbDialect.IdentifierComparer of the session.
    /// innodb_stats_on_metadata=ON is checked at init and logged as a warning (it makes ANY metadata read refresh statistics).
    /// "Is this table empty?" (WhenEmpty fixes) is never answered from estimates (InnoDB TABLE_ROWS can be 0 for a big table):
    /// it's an exact probe, SELECT 1 FROM t LIMIT 1, run only when a fix actually depends on it (by the core, not here).
    /// </summary>
    /// <remarks>
    /// Stateless and thread safe: the flavor (MariaDB: a profile with InsertReturning, as MySqlDialect decides it) and the identifier comparer come
    /// from the dialect of the session that runs the read. DATA DIRECTORY isn't in information_schema: DbPartitionInfo.Location is the
    /// partition's tablespace (null for the default file per table tablespace).
    /// </remarks>
    public sealed class MySqlSchemaReader : DbSchemaReader
    {
        /// <summary>
        /// Most names per statement (bucketed IN list), more names are read in chunks
        /// </summary>
        internal const int MaxNamesPerRead = 1024;

        /// <summary>
        /// System schemas (ListSchemasAsync IsSystem)
        /// </summary>
        static bool IsSystemSchema(String name) => String.Equals(name, "information_schema", StringComparison.OrdinalIgnoreCase)
            || String.Equals(name, "mysql", StringComparison.OrdinalIgnoreCase) || String.Equals(name, "performance_schema", StringComparison.OrdinalIgnoreCase)
            || String.Equals(name, "sys", StringComparison.OrdinalIgnoreCase);

        #region Statement shapes

        /// <summary>
        /// A catalog statement being built: shape text (one DbSqlHandler.Marker per parameter) + the String values in order
        /// </summary>
        internal sealed class Query
        {
            public readonly StringBuilder Shape = new StringBuilder(2048);
            public readonly List<String> Values = new List<String>();

            public Query Text(String s)
            {
                Shape.Append(s);
                return this;
            }

            public Query Param(String value)
            {
                Shape.Append(DbSqlHandler.Marker);
                Values.Add(value);
                return this;
            }

            /// <summary>
            /// IN (?, ?, ...) bucketed to a power of two (the last value repeated): bounded statement texts
            /// </summary>
            public Query In(List<String> names, int start, int count)
            {
                var bucket = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)count);
                Shape.Append("IN (");
                for (var i = 0; i < bucket; ++i)
                {
                    if (i > 0)
                        Shape.Append(", ");
                    Param(names[start + Math.Min(i, count - 1)]);
                }
                Shape.Append(')');
                return this;
            }

            /// <summary>
            /// Ends a statement (several statements run as one command, one result set each)
            /// </summary>
            public Query End()
            {
                Shape.Append(";\n");
                return this;
            }

#if DEBUG
            public override String ToString() => String.Concat(Shape.ToString(), " (", Values.Count.ToString(), " params)");
#endif//DEBUG
        }

        static void TablesSql(Query q, String schema, List<String> names, int start, int count, bool stats)
        {
            q.Text("SELECT t.TABLE_NAME, t.TABLE_TYPE, t.ENGINE, t.ROW_FORMAT, t.TABLE_COLLATION, t.CREATE_OPTIONS, t.TABLE_COMMENT, t.CREATE_TIME");
            if (stats)
                q.Text(", t.TABLE_ROWS, t.DATA_LENGTH, t.INDEX_LENGTH, t.UPDATE_TIME");
            q.Text(" FROM information_schema.TABLES t WHERE t.TABLE_SCHEMA = ").Param(schema).Text(" AND t.TABLE_NAME ").In(names, start, count).End();
        }

        static void ColumnsSql(Query q, String schema, List<String> names, int start, int count)
        {
            q.Text("SELECT c.TABLE_NAME, c.COLUMN_NAME, c.ORDINAL_POSITION, c.COLUMN_DEFAULT, c.IS_NULLABLE, c.DATA_TYPE, c.COLUMN_TYPE, c.CHARACTER_MAXIMUM_LENGTH, c.NUMERIC_PRECISION, c.NUMERIC_SCALE, c.DATETIME_PRECISION, c.CHARACTER_SET_NAME, c.COLLATION_NAME, c.EXTRA, c.GENERATION_EXPRESSION, c.COLUMN_COMMENT");
            q.Text(" FROM information_schema.COLUMNS c WHERE c.TABLE_SCHEMA = ").Param(schema).Text(" AND c.TABLE_NAME ").In(names, start, count);
            q.Text(" ORDER BY c.TABLE_NAME, c.ORDINAL_POSITION").End();
        }

        static void IndicesSql(Query q, String schema, List<String> names, int start, int count, bool noExpressions)
        {
            // MariaDB and MySql before 8.0.13 have no functional indexes (and no STATISTICS.EXPRESSION column)
            q.Text(noExpressions
                ? "SELECT s.TABLE_NAME, s.INDEX_NAME, s.NON_UNIQUE, s.SEQ_IN_INDEX, s.COLUMN_NAME, s.COLLATION, s.SUB_PART, s.INDEX_TYPE, NULL"
                : "SELECT s.TABLE_NAME, s.INDEX_NAME, s.NON_UNIQUE, s.SEQ_IN_INDEX, s.COLUMN_NAME, s.COLLATION, s.SUB_PART, s.INDEX_TYPE, s.EXPRESSION");
            q.Text(" FROM information_schema.STATISTICS s WHERE s.TABLE_SCHEMA = ").Param(schema).Text(" AND s.TABLE_NAME ").In(names, start, count);
            q.Text(" ORDER BY s.TABLE_NAME, s.INDEX_NAME, s.SEQ_IN_INDEX").End();
        }

        static void PartitionsSql(Query q, String schema, List<String> names, int start, int count, bool stats)
        {
            q.Text("SELECT p.TABLE_NAME, p.PARTITION_NAME, p.SUBPARTITION_NAME, p.PARTITION_ORDINAL_POSITION, p.PARTITION_METHOD, p.PARTITION_EXPRESSION, p.PARTITION_DESCRIPTION, p.TABLESPACE_NAME");
            if (stats)
                q.Text(", p.TABLE_ROWS, p.DATA_LENGTH");
            q.Text(" FROM information_schema.PARTITIONS p WHERE p.TABLE_SCHEMA = ").Param(schema).Text(" AND p.TABLE_NAME ").In(names, start, count);
            q.Text(" AND p.PARTITION_NAME IS NOT NULL ORDER BY p.TABLE_NAME, p.PARTITION_ORDINAL_POSITION, p.SUBPARTITION_ORDINAL_POSITION").End();
        }

        static void TriggersSql(Query q, String schema, List<String> names, int start, int count)
        {
            q.Text("SELECT DISTINCT g.EVENT_OBJECT_TABLE FROM information_schema.TRIGGERS g WHERE g.EVENT_OBJECT_SCHEMA = ").Param(schema);
            q.Text(" AND g.EVENT_OBJECT_TABLE ").In(names, start, count).End();
        }

        static void ChecksSql(Query q, String schema, List<String> names, int start, int count)
        {
            // MariaDB only (its CHECK_CONSTRAINTS has TABLE_NAME): JSON columns are LONGTEXT + CHECK (json_valid(`col`))
            q.Text("SELECT k.TABLE_NAME, k.CHECK_CLAUSE FROM information_schema.CHECK_CONSTRAINTS k WHERE k.CONSTRAINT_SCHEMA = ").Param(schema);
            q.Text(" AND k.TABLE_NAME ").In(names, start, count).End();
        }

        #endregion//Statement shapes

        #region Execution

        /// <summary>
        /// Run a catalog query: through the session (DbSession.ReaderAsync(DbSql): diagnostics, statement cache, the session's connection), or
        /// directly on a connection (init, tests) when s is null
        /// </summary>
        static async ValueTask<TResult> RunAsync<TState, TResult>(DbSession s, DbConnection con, DbDialect d, Query q, TState state,
            Func<DbDataReader, TState, CancellationToken, ValueTask<TResult>> parse, CancellationToken ct)
        {
            var shape = q.Shape.ToString();
            var count = q.Values.Count;
            if (s != null)
            {
                var values = DbParamValues.Rent();
                for (var i = 0; i < count; ++i)
                    values.Set(i, q.Values[i]);
                var st = DbRawSql.Statement(s.Db, d, shape.AsSpan(), count, values, null, DbStatementKind.Raw);
                using var sql = new DbSql(st, values);
                await using var r = await s.ReaderAsync(sql, ct);
                return await parse(r.Inner, state, ct);
            }
            var pv = DbParamValues.Rent();
            try
            {
                for (var i = 0; i < count; ++i)
                    pv.Set(i, q.Values[i]);
                var text = DbRawSql.Statement(null, d, shape.AsSpan(), count, pv, null, DbStatementKind.Raw).Text;
                await using var cmd = (MySqlCommand)con.CreateCommand();
                cmd.CommandText = text;
                for (var i = 0; i < count; ++i)
                    cmd.Parameters.Add(new MySqlParameter(d.Placeholder(i), MySqlDbType.VarChar) { Value = (Object)q.Values[i] ?? DBNull.Value });
                await using var r = await cmd.ExecuteReaderAsync(ct);
                return await parse(r, state, ct);
            }
            finally
            {
                DbParamValues.Return(pv);
            }
        }

        // MariaDB and MySql before 8.0.3 have no information_schema_stats_expiry (their information_schema reads the engine statistics directly)
        static ValueTask SetStatsExpiryAsync(DbSession s, DbDialect d, CancellationToken ct) => s == null || d is MySqlDialect { HasStatsExpiry: false } ? ValueTask.CompletedTask : s.SetSessionAsync("information_schema_stats_expiry", "31536000", ct);

        #endregion//Execution

        #region Field helpers

        /// <summary>
        /// MySql before 8.0.30 and older MariaDB name the 3 byte UTF-8 character set "utf8": utf8mb3 (it is no full Unicode, the adoption
        /// rules treat a plain "UTF8" as the full PostgreSql encoding)
        /// </summary>
        internal static String Utf8mb3(String charSet) => String.Equals(charSet, "utf8", StringComparison.OrdinalIgnoreCase) ? "utf8mb3" : charSet;

        static String Str(DbDataReader r, int i)
        {
            if (r.IsDBNull(i))
                return null;
            var v = r.GetValue(i);
            if (v is String s)
                return s;
            if (v is byte[] b)
                return Encoding.UTF8.GetString(b);
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        static long Long(DbDataReader r, int i)
        {
            if (r.IsDBNull(i))
                return 0;
            var v = r.GetValue(i);
            if (v is String s)
                return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0;
            if (v is UInt64 u)
                return u > long.MaxValue ? long.MaxValue : (long)u;
            return Convert.ToInt64(v, CultureInfo.InvariantCulture);
        }

        static long? NLong(DbDataReader r, int i) => r.IsDBNull(i) ? null : Long(r, i);

        static DateTime? Time(DbDataReader r, int i)
        {
            if (r.IsDBNull(i))
                return null;
            var v = r.GetValue(i);
            if (v is DateTime d)
                return DateTime.SpecifyKind(d, DateTimeKind.Utc);
            return null;
        }

        static String Empty(String s) => String.IsNullOrEmpty(s) ? null : s;

        #endregion//Field helpers

        #region ReadAsync

        /// <summary>
        /// Rows of one table while reading
        /// </summary>
        sealed class TableRows
        {
            public String Name;
            public String CatalogName;
            public String Type;
            public String Engine;
            public String RowFormat;
            public String Collation;
            public String CreateOptions;
            public String Comment;
            public DateTime? Created;
            public DbTableStats Stats;
            public readonly List<DbColumnInfo> Columns = new();
            public readonly List<RawColumn> RawColumns = new();
            public readonly List<RawIndex> Indices = new();
            public readonly List<RawPartition> Partitions = new();
            public String PartitionMethod;
            public String PartitionExpression;
            public bool HasTriggers;
            public List<String> Checks;
        }

        sealed class RawColumn
        {
            public String Name;
            public int Ordinal;
            public String Default;
            public bool Nullable;
            public String DataType;
            public String ColumnType;
            public long? CharLength;
            public long? NumPrecision;
            public long? NumScale;
            public long? TimePrecision;
            public String CharSet;
            public String Collation;
            public String Extra;
            public String Generation;
            public String Comment;
        }

        sealed class RawIndex
        {
            public String Name;
            public bool Unique;
            public String Type;
            public readonly List<DbIndexColumn> Columns = new();
        }

        sealed class RawPartition
        {
            public String Name;
            public String Bound;
            public String Tablespace;
            public long Rows;
            public long Bytes;
        }

        sealed class ReadState
        {
            /// <summary>
            /// Requested name -> rows (null until the table row was read), keyed with the server's identifier comparer
            /// </summary>
            public Dictionary<String, TableRows> Tables;
            /// <summary>
            /// Requested name -> requested name: finds the requested spelling of a catalog name (the server may have folded it)
            /// </summary>
            public Dictionary<String, String> Requested;
            public bool Stats;
            public bool MariaDb;
        }

        /// <summary>
        /// Reads the tables with one command (TABLES, COLUMNS, STATISTICS, PARTITIONS, TRIGGERS, + CHECK_CONSTRAINTS on MariaDB) and builds a
        /// DbTableInfo per existing table, keyed by the REQUESTED name (matched with the session's DbDialect.IdentifierComparer). Missing tables
        /// are absent. More than 1024 names are read in chunks.
        /// </summary>
        public override ValueTask<IReadOnlyDictionary<String, DbTableInfo>> ReadAsync(DbSession s, String schema, IReadOnlyCollection<String> tables, bool stats, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            return ReadCoreAsync(s, null, s.Dialect, schema, tables, stats, ct);
        }

        /// <summary>
        /// ReadAsync directly on a connection (init and provider tests), without a session (and without the stats expiry setting)
        /// </summary>
        internal ValueTask<IReadOnlyDictionary<String, DbTableInfo>> ReadAsync(DbConnection con, DbDialect d, String schema, IReadOnlyCollection<String> tables, bool stats, CancellationToken ct)
            => ReadCoreAsync(null, con, d, schema, tables, stats, ct);

        async ValueTask<IReadOnlyDictionary<String, DbTableInfo>> ReadCoreAsync(DbSession s, DbConnection con, DbDialect d, String schema, IReadOnlyCollection<String> tables, bool stats, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(schema);
            ArgumentNullException.ThrowIfNull(tables);
            var cmp = d.IdentifierComparer ?? StringComparer.Ordinal;
            var result = new Dictionary<String, DbTableInfo>(tables.Count, cmp);
            if (tables.Count == 0)
                return result;
            var names = new List<String>(tables.Count);
            var seen = new HashSet<String>(cmp);
            foreach (var n in tables)
                if (n != null && seen.Add(n))
                    names.Add(n);
            if (names.Count == 0)
                return result;
            if (stats)
                await SetStatsExpiryAsync(s, d, ct);
            var mariaDb = d is MySqlDialect md ? md.IsMariaDb : d.Caps.InsertReturning;
            for (var start = 0; start < names.Count; start += MaxNamesPerRead)
            {
                var count = Math.Min(MaxNamesPerRead, names.Count - start);
                var q = new Query();
                TablesSql(q, schema, names, start, count, stats);
                ColumnsSql(q, schema, names, start, count);
                IndicesSql(q, schema, names, start, count, !(d is MySqlDialect { HasIndexExpressions: true }));
                PartitionsSql(q, schema, names, start, count, stats);
                TriggersSql(q, schema, names, start, count);
                if (mariaDb)
                    ChecksSql(q, schema, names, start, count);
                var byName = new Dictionary<String, TableRows>(count, cmp);
                var requested = new Dictionary<String, String>(count, cmp);
                for (var i = 0; i < count; ++i)
                {
                    var n = names[start + i];
                    byName[n] = null;
                    requested[n] = n;
                }
                var state = new ReadState { Tables = byName, Requested = requested, Stats = stats, MariaDb = mariaDb };
                await RunAsync(s, con, d, q, state, ParseReadAsync, ct);
                foreach (var kv in byName)
                    if (kv.Value != null)
                        result[kv.Key] = Build(d, schema, kv.Key, kv.Value);
            }
            return result;
        }

        static TableRows Find(ReadState st, String catalogName)
        {
            // the catalog spelling of a requested name (lower_case_table_names folds it): matched with the dialect's comparer
            if (catalogName == null || !st.Tables.TryGetValue(catalogName, out var t) || t == null)
                return null;
            return t;
        }

        static async ValueTask<bool> ParseReadAsync(DbDataReader r, ReadState st, CancellationToken ct)
        {
            // TABLES
            while (await r.ReadAsync(ct))
            {
                var cat = Str(r, 0);
                if (cat == null)
                    continue;
                if (!st.Requested.TryGetValue(cat, out var requested))
                    continue;
                var t = new TableRows
                {
                    Name = requested,
                    CatalogName = cat,
                    Type = Str(r, 1),
                    Engine = Str(r, 2),
                    RowFormat = Str(r, 3),
                    Collation = Str(r, 4),
                    CreateOptions = Str(r, 5),
                    Comment = Str(r, 6),
                    Created = Time(r, 7),
                };
                if (st.Stats)
                    t.Stats = new DbTableStats { ApproxRows = Long(r, 8), DataBytes = Long(r, 9), IndexBytes = Long(r, 10), Updated = Time(r, 11) };
                st.Tables[requested] = t;
            }
            // COLUMNS
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var t = Find(st, Str(r, 0));
                if (t == null)
                    continue;
                t.RawColumns.Add(new RawColumn
                {
                    Name = Str(r, 1),
                    Ordinal = (int)Long(r, 2),
                    Default = Str(r, 3),
                    Nullable = String.Equals(Str(r, 4), "YES", StringComparison.OrdinalIgnoreCase),
                    DataType = Str(r, 5)?.ToLowerInvariant(),
                    ColumnType = Str(r, 6),
                    CharLength = NLong(r, 7),
                    NumPrecision = NLong(r, 8),
                    NumScale = NLong(r, 9),
                    TimePrecision = NLong(r, 10),
                    CharSet = Utf8mb3(Str(r, 11)),
                    Collation = Str(r, 12),
                    Extra = Str(r, 13),
                    Generation = Str(r, 14),
                    Comment = Str(r, 15),
                });
            }
            // STATISTICS
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var t = Find(st, Str(r, 0));
                if (t == null)
                    continue;
                var name = Str(r, 1);
                RawIndex ix = null;
                var ixs = t.Indices;
                for (var i = ixs.Count - 1; i >= 0; --i)
                    if (String.Equals(ixs[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        ix = ixs[i];
                        break;
                    }
                if (ix == null)
                {
                    ix = new RawIndex { Name = name, Unique = Long(r, 2) == 0, Type = Str(r, 7) };
                    ixs.Add(ix);
                }
                var col = Str(r, 4);
                if (col == null)
                {
                    // functional key part (8.0.13+): the expression, parenthesized as in CREATE INDEX (the server usually shows it parenthesized)
                    var e = Str(r, 8);
                    col = e == null ? null : e.StartsWith('(') ? e : String.Concat("(", e, ")");
                }
                ix.Columns.Add(new DbIndexColumn(col, String.Equals(Str(r, 5), "D", StringComparison.OrdinalIgnoreCase), (int)Long(r, 6)));
            }
            // PARTITIONS
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var t = Find(st, Str(r, 0));
                if (t == null)
                    continue;
                var pname = Str(r, 1);
                t.PartitionMethod ??= Str(r, 4);
                t.PartitionExpression ??= Str(r, 5);
                var parts = t.Partitions;
                RawPartition p = parts.Count > 0 && String.Equals(parts[parts.Count - 1].Name, pname, StringComparison.OrdinalIgnoreCase) ? parts[parts.Count - 1] : null;
                if (p == null)
                {
                    p = new RawPartition { Name = pname, Bound = Str(r, 6), Tablespace = Str(r, 7) };
                    parts.Add(p);
                }
                if (st.Stats)
                {
                    // sub partitions: one row each, summed per partition
                    p.Rows += Long(r, 8);
                    p.Bytes += Long(r, 9);
                }
            }
            // TRIGGERS
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var t = Find(st, Str(r, 0));
                if (t != null)
                    t.HasTriggers = true;
            }
            // CHECK_CONSTRAINTS (MariaDB)
            if (st.MariaDb && await r.NextResultAsync(ct))
                while (await r.ReadAsync(ct))
                {
                    var t = Find(st, Str(r, 0));
                    var c = Str(r, 1);
                    if (t != null && c != null)
                        (t.Checks ??= new List<String>()).Add(c);
                }
            return true;
        }

        static DbTableInfo Build(DbDialect d, String schema, String requested, TableRows t)
        {
            var isView = String.Equals(t.Type, "VIEW", StringComparison.OrdinalIgnoreCase);
            // primary key (STATISTICS order is by index name, then key part)
            List<String> pk = null;
            var indices = new List<DbIndexInfo>(t.Indices.Count);
            var innoDb = String.Equals(t.Engine, "InnoDB", StringComparison.OrdinalIgnoreCase);
            foreach (var ix in t.Indices)
            {
                var primary = String.Equals(ix.Name, "PRIMARY", StringComparison.OrdinalIgnoreCase);
                if (primary)
                {
                    pk = new List<String>(ix.Columns.Count);
                    foreach (var c in ix.Columns)
                        pk.Add(c.Column);
                }
                indices.Add(new DbIndexInfo
                {
                    Name = ix.Name,
                    Columns = ix.Columns.ToArray(),
                    Unique = ix.Unique,
                    Primary = primary,
                    FullText = String.Equals(ix.Type, "FULLTEXT", StringComparison.OrdinalIgnoreCase),
                    Clustered = primary && innoDb,
                    Method = ix.Type,
                });
            }
            var pkSet = pk == null ? null : new HashSet<String>(pk, StringComparer.OrdinalIgnoreCase);
            // columns
            var cols = new DbColumnInfo[t.RawColumns.Count];
            for (var i = 0; i < cols.Length; ++i)
            {
                var c = t.RawColumns[i];
                var type = MySqlTypes.Parse(c.DataType, c.ColumnType, c.CharLength, c.NumPrecision, c.NumScale, c.TimePrecision, c.CharSet, c.Collation);
                if (t.Checks != null && (c.DataType == "longtext" || c.DataType == "text") && IsJsonValidCheck(t.Checks, c.Name))
                    type = new DbColumnType(DbTypeKind.Json);
                var extra = c.Extra ?? "";
                cols[i] = new DbColumnInfo
                {
                    Name = c.Name,
                    Ordinal = c.Ordinal,
                    RawType = c.ColumnType,
                    Type = type,
                    Nullable = c.Nullable,
                    Identity = extra.IndexOf("auto_increment", StringComparison.OrdinalIgnoreCase) >= 0,
                    PrimaryKey = pkSet != null && pkSet.Contains(c.Name),
                    Default = MySqlTypes.NormalizeDefault(c.Default, c.DataType, extra, d is MySqlDialect md ? md.IsMariaDb : d.Caps.InsertReturning),
                    Computed = Empty(c.Generation),
                    CharSet = c.CharSet,
                    Collation = c.Collation,
                    Comment = Empty(c.Comment),
                    ClrType = MySqlTypes.ClrTypeOf(type),
                };
            }
            // partitions
            DbPartitionState part = null;
            if (t.Partitions.Count > 0)
            {
                var kind = PartitionKind(t.PartitionMethod);
                var ps = new DbPartitionInfo[t.Partitions.Count];
                for (var i = 0; i < ps.Length; ++i)
                {
                    var p = t.Partitions[i];
                    ps[i] = new DbPartitionInfo
                    {
                        Name = p.Name,
                        Bound = p.Bound,
                        UpperBound = kind == DbPartitionKind.Range ? ParseBound(p.Bound) : null,
                        IsOverflow = IsOverflowBound(p.Bound),
                        ApproxRows = p.Rows,
                        DataBytes = p.Bytes,
                        Location = Location(p.Tablespace),
                    };
                }
                part = new DbPartitionState { Kind = kind, Expression = t.PartitionExpression, Partitions = ps };
            }
            var options = Options(t);
            return new DbTableInfo
            {
                Ref = DbTableRef.Create(d, schema, requested),
                Kind = TableKind(t.Type, part != null || HasOption(t.CreateOptions, "partitioned")),
                Columns = cols,
                PrimaryKey = pk == null ? Array.Empty<String>() : pk.ToArray(),
                Indices = indices.ToArray(),
                Partitioning = part,
                Options = options,
                Comment = isView ? null : Empty(t.Comment),
                Created = t.Created,
                Stats = isView ? null : t.Stats,
                HasTriggers = t.HasTriggers,
            };
        }

        static bool IsJsonValidCheck(List<String> checks, String column)
        {
            foreach (var c in checks)
                if (c.IndexOf("json_valid", StringComparison.OrdinalIgnoreCase) >= 0 && c.IndexOf(String.Concat("`", column, "`"), StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        static DbTableKind TableKind(String type, bool partitioned)
        {
            if (String.Equals(type, "VIEW", StringComparison.OrdinalIgnoreCase) || String.Equals(type, "SYSTEM VIEW", StringComparison.OrdinalIgnoreCase))
                return DbTableKind.View;
            if (String.Equals(type, "SYSTEM VERSIONED", StringComparison.OrdinalIgnoreCase))
                return DbTableKind.SystemVersioned;
            if (String.Equals(type, "BASE TABLE", StringComparison.OrdinalIgnoreCase))
                return partitioned ? DbTableKind.PartitionedTable : DbTableKind.Table;
            return DbTableKind.Other;
        }

        static DbPartitionKind PartitionKind(String method)
        {
            if (method == null)
                return DbPartitionKind.Range;
            if (method.StartsWith("RANGE", StringComparison.OrdinalIgnoreCase))
                return DbPartitionKind.Range;
            if (method.StartsWith("LIST", StringComparison.OrdinalIgnoreCase))
                return DbPartitionKind.List;
            if (method.IndexOf("KEY", StringComparison.OrdinalIgnoreCase) >= 0)
                return DbPartitionKind.Key;
            return DbPartitionKind.Hash;
        }

        static bool IsOverflowBound(String bound)
        {
            if (String.IsNullOrEmpty(bound))
                return false;
            if (String.Equals(bound, "DEFAULT", StringComparison.OrdinalIgnoreCase))
                return true;
            // RANGE COLUMNS with several columns: MAXVALUE,MAXVALUE
            foreach (var p in bound.Split(','))
                if (!String.Equals(p.Trim(), "MAXVALUE", StringComparison.OrdinalIgnoreCase))
                    return false;
            return true;
        }

        /// <summary>
        /// A range upper bound: an integer (RANGE / RANGE COLUMNS on integers) -> long, a quoted date / datetime (RANGE COLUMNS) -> DateTime Utc,
        /// MAXVALUE / anything else -> null
        /// </summary>
        internal static Object ParseBound(String bound)
        {
            if (String.IsNullOrEmpty(bound) || bound.IndexOf(',') >= 0)
                return null;
            var b = bound.Trim();
            if (long.TryParse(b, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
                return l;
            if (b.Length >= 2 && b[0] == '\'' && b[b.Length - 1] == '\'')
            {
                var s = b.Substring(1, b.Length - 2);
                if (DateTime.TryParseExact(s, new[] { "yyyy-MM-dd HH:mm:ss.FFFFFF", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd" }, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                    return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            }
            return null;
        }

        static String Location(String tablespace)
        {
            if (String.IsNullOrEmpty(tablespace) || String.Equals(tablespace, "innodb_file_per_table", StringComparison.OrdinalIgnoreCase)
                || String.Equals(tablespace, "innodb_system", StringComparison.OrdinalIgnoreCase))
                return null;
            return tablespace;
        }

        static bool HasOption(String createOptions, String flag)
        {
            if (String.IsNullOrEmpty(createOptions))
                return false;
            foreach (var o in createOptions.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (String.Equals(o, flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>
        /// ENGINE, ROW_FORMAT, COLLATE, CHARSET and the CREATE_OPTIONS tokens (KEY_BLOCK_SIZE=8 -> KEY_BLOCK_SIZE: 8, flags like partitioned -> "1"),
        /// keys upper case, compared case insensitively
        /// </summary>
        static IReadOnlyDictionary<String, String> Options(TableRows t)
        {
            var o = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
            if (t.Engine != null)
                o["ENGINE"] = t.Engine;
            if (t.RowFormat != null)
                o["ROW_FORMAT"] = t.RowFormat;
            if (t.Collation != null)
            {
                o["COLLATE"] = t.Collation;
                var i = t.Collation.IndexOf('_');
                if (i > 0)
                    o["CHARSET"] = t.Collation.Substring(0, i);
            }
            if (!String.IsNullOrEmpty(t.CreateOptions))
                foreach (var tok in t.CreateOptions.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = tok.IndexOf('=');
                    if (eq > 0)
                        o[tok.Substring(0, eq).ToUpperInvariant()] = tok.Substring(eq + 1).Trim('"', '\'');
                    else
                        o[tok.ToUpperInvariant()] = "1";
                }
            return o;
        }

        #endregion//ReadAsync

        #region ListTablesAsync

        sealed class ListState
        {
            public String Schema;
            public bool Stats;
            public DbDialect Dialect;
        }

        /// <summary>
        /// Tables and views of a schema (LIKE pattern on the table name, default escape \), with one Kind = Partition entry per partition of a
        /// partitioned table (Parent = the table, Ref.Name = the partition name) after its table: DbCatalog drops them unless includePartitions.
        /// Statistics only when asked (estimates, per partition too).
        /// </summary>
        public override ValueTask<IReadOnlyList<DbTableSummary>> ListTablesAsync(DbSession s, String schema, String likePattern, bool stats, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            return ListTablesCoreAsync(s, null, s.Dialect, schema, likePattern, stats, ct);
        }

        /// <summary>
        /// ListTablesAsync directly on a connection (provider tests), without a session
        /// </summary>
        internal ValueTask<IReadOnlyList<DbTableSummary>> ListTablesAsync(DbConnection con, DbDialect d, String schema, String likePattern, bool stats, CancellationToken ct)
            => ListTablesCoreAsync(null, con, d, schema, likePattern, stats, ct);

        async ValueTask<IReadOnlyList<DbTableSummary>> ListTablesCoreAsync(DbSession s, DbConnection con, DbDialect d, String schema, String likePattern, bool stats, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(schema);
            if (stats)
                await SetStatsExpiryAsync(s, d, ct);
            var q = new Query();
            q.Text("SELECT t.TABLE_NAME, t.TABLE_TYPE, t.ENGINE, t.TABLE_COMMENT, t.CREATE_OPTIONS");
            if (stats)
                q.Text(", t.TABLE_ROWS, t.DATA_LENGTH, t.INDEX_LENGTH, t.UPDATE_TIME");
            q.Text(" FROM information_schema.TABLES t WHERE t.TABLE_SCHEMA = ").Param(schema);
            if (likePattern != null)
                q.Text(" AND t.TABLE_NAME LIKE ").Param(likePattern);
            q.Text(" ORDER BY t.TABLE_NAME").End();
            q.Text("SELECT p.TABLE_NAME, p.PARTITION_NAME");
            if (stats)
                q.Text(", SUM(p.TABLE_ROWS), SUM(p.DATA_LENGTH), SUM(p.INDEX_LENGTH), MAX(p.UPDATE_TIME)");
            q.Text(" FROM information_schema.PARTITIONS p WHERE p.TABLE_SCHEMA = ").Param(schema);
            if (likePattern != null)
                q.Text(" AND p.TABLE_NAME LIKE ").Param(likePattern);
            q.Text(" AND p.PARTITION_NAME IS NOT NULL GROUP BY p.TABLE_NAME, p.PARTITION_NAME, p.PARTITION_ORDINAL_POSITION ORDER BY p.TABLE_NAME, p.PARTITION_ORDINAL_POSITION").End();
            return await RunAsync(s, con, d, q, new ListState { Schema = schema, Stats = stats, Dialect = d }, ParseListAsync, ct);
        }

        static async ValueTask<IReadOnlyList<DbTableSummary>> ParseListAsync(DbDataReader r, ListState st, CancellationToken ct)
        {
            var tables = new List<(String Name, String Type, String Engine, String Comment, bool Partitioned, DbTableStats Stats)>();
            while (await r.ReadAsync(ct))
            {
                DbTableStats stats = null;
                var type = Str(r, 1);
                var view = String.Equals(type, "VIEW", StringComparison.OrdinalIgnoreCase);
                if (st.Stats && !view)
                    stats = new DbTableStats { ApproxRows = Long(r, 5), DataBytes = Long(r, 6), IndexBytes = Long(r, 7), Updated = Time(r, 8) };
                tables.Add((Str(r, 0), type, Str(r, 2), view ? null : Empty(Str(r, 3)), HasOption(Str(r, 4), "partitioned"), stats));
            }
            var cmp = st.Dialect.IdentifierComparer ?? StringComparer.Ordinal;
            var parts = new Dictionary<String, List<(String Name, DbTableStats Stats)>>(cmp);
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var table = Str(r, 0);
                if (!parts.TryGetValue(table, out var l))
                    parts[table] = l = new List<(String, DbTableStats)>();
                l.Add((Str(r, 1), st.Stats ? new DbTableStats { ApproxRows = Long(r, 2), DataBytes = Long(r, 3), IndexBytes = Long(r, 4), Updated = Time(r, 5) } : null));
            }
            var result = new List<DbTableSummary>(tables.Count);
            foreach (var t in tables)
            {
                parts.TryGetValue(t.Name, out var pl);
                result.Add(new DbTableSummary
                {
                    Ref = DbTableRef.Create(st.Dialect, st.Schema, t.Name),
                    Kind = TableKind(t.Type, t.Partitioned || pl != null),
                    Engine = t.Engine,
                    Comment = t.Comment,
                    Partitions = pl?.Count ?? 0,
                    Stats = t.Stats,
                });
                if (pl == null)
                    continue;
                foreach (var p in pl)
                    result.Add(new DbTableSummary
                    {
                        Ref = DbTableRef.Create(st.Dialect, st.Schema, p.Name),
                        Kind = DbTableKind.Partition,
                        Engine = t.Engine,
                        Parent = t.Name,
                        Stats = p.Stats,
                    });
            }
            return result;
        }

        #endregion//ListTablesAsync

        #region Schemas

        /// <summary>
        /// Every schema visible to the user with its default character set / collation; IsSystem for information_schema, mysql,
        /// performance_schema and sys (DbCatalog filters them unless includeSystem)
        /// </summary>
        public override ValueTask<IReadOnlyList<DbSchemaSummary>> ListSchemasAsync(DbSession s, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            return ListSchemasCoreAsync(s, null, s.Dialect, ct);
        }

        /// <summary>
        /// ListSchemasAsync directly on a connection (provider tests), without a session
        /// </summary>
        internal ValueTask<IReadOnlyList<DbSchemaSummary>> ListSchemasAsync(DbConnection con, DbDialect d, CancellationToken ct) => ListSchemasCoreAsync(null, con, d, ct);

        static ValueTask<IReadOnlyList<DbSchemaSummary>> ListSchemasCoreAsync(DbSession s, DbConnection con, DbDialect d, CancellationToken ct)
        {
            var q = new Query();
            q.Text("SELECT SCHEMA_NAME, DEFAULT_CHARACTER_SET_NAME, DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA ORDER BY SCHEMA_NAME");
            return RunAsync(s, con, d, q, 0, ParseSchemasAsync, ct);
        }

        static async ValueTask<IReadOnlyList<DbSchemaSummary>> ParseSchemasAsync(DbDataReader r, int _, CancellationToken ct)
        {
            var l = new List<DbSchemaSummary>();
            while (await r.ReadAsync(ct))
            {
                var n = Str(r, 0);
                l.Add(new DbSchemaSummary { Name = n, CharSet = Str(r, 1), Collation = Str(r, 2), IsSystem = IsSystemSchema(n) });
            }
            return l;
        }

        /// <summary>
        /// A MySql database IS a schema: the names of ListSchemasAsync (system schemas included)
        /// </summary>
        public override async ValueTask<IReadOnlyList<String>> ListDatabasesAsync(DbSession s, CancellationToken ct)
        {
            var schemas = await ListSchemasAsync(s, ct);
            var names = new String[schemas.Count];
            for (var i = 0; i < names.Length; ++i)
                names[i] = schemas[i].Name;
            return names;
        }

        #endregion//Schemas

#if DEBUG
        /// <summary>
        /// Debug only: what this reader reads
        /// </summary>
        public override String ToString() => "MySql information_schema reader (TABLES, COLUMNS, STATISTICS, PARTITIONS, TRIGGERS)";
#endif//DEBUG
    }


    /// <summary>
    /// MySql / MariaDB catalog types -> DbColumnType / CLR types, and default normalization (see MySqlSchemaReader)
    /// </summary>
    internal static class MySqlTypes
    {
        static DbTextOptions TextOf(String charset, String collation)
        {
            var o = DbTextOptions.None;
            if ((charset != null && charset.StartsWith("ascii", StringComparison.OrdinalIgnoreCase)) || (collation != null && collation.StartsWith("ascii", StringComparison.OrdinalIgnoreCase)))
                o |= DbTextOptions.Ascii;
            if (collation != null && collation.EndsWith("_ci", StringComparison.OrdinalIgnoreCase))
                o |= DbTextOptions.CaseInsensitive;
            return o;
        }

        static int Len(long? l) => l == null ? 0 : l.Value >= int.MaxValue ? int.MaxValue : (int)l.Value;

        /// <summary>
        /// The normalized type of a catalog column
        /// </summary>
        /// <param name="dataType">DATA_TYPE (lower case base type)</param>
        /// <param name="columnType">COLUMN_TYPE (full text: unsigned, display width, enum labels)</param>
        /// <param name="charLength">CHARACTER_MAXIMUM_LENGTH (characters for text, bytes for binary)</param>
        /// <param name="precision">NUMERIC_PRECISION (bits for BIT)</param>
        /// <param name="scale">NUMERIC_SCALE</param>
        /// <param name="timePrecision">DATETIME_PRECISION</param>
        /// <param name="charset">CHARACTER_SET_NAME</param>
        /// <param name="collation">COLLATION_NAME</param>
        public static DbColumnType Parse(String dataType, String columnType, long? charLength, long? precision, long? scale, long? timePrecision, String charset, String collation)
        {
            var ct = columnType ?? dataType ?? "";
            var unsigned = ct.IndexOf("unsigned", StringComparison.OrdinalIgnoreCase) >= 0;
            switch (dataType)
            {
                case "tinyint":
                    if (!unsigned && ct.StartsWith("tinyint(1)", StringComparison.OrdinalIgnoreCase))
                        return new DbColumnType(DbTypeKind.Bool);
                    return new DbColumnType(unsigned ? DbTypeKind.UInt8 : DbTypeKind.Int8);
                case "bool":
                case "boolean":
                    return new DbColumnType(DbTypeKind.Bool);
                case "smallint":
                    return new DbColumnType(unsigned ? DbTypeKind.UInt16 : DbTypeKind.Int16);
                case "mediumint":
                    return new DbColumnType(unsigned ? DbTypeKind.UInt32 : DbTypeKind.Int32, Custom: unsigned ? "mediumint unsigned" : "mediumint");
                case "int":
                case "integer":
                    return new DbColumnType(unsigned ? DbTypeKind.UInt32 : DbTypeKind.Int32);
                case "bigint":
                    return new DbColumnType(unsigned ? DbTypeKind.UInt64 : DbTypeKind.Int64);
                case "decimal":
                case "numeric":
                case "fixed":
                    return new DbColumnType(DbTypeKind.Decimal, 0, (byte)Math.Clamp(precision ?? 10, 0, 255), (byte)Math.Clamp(scale ?? 0, 0, 255));
                case "float":
                    return new DbColumnType(DbTypeKind.Float32);
                case "double":
                case "real":
                case "double precision":
                    return new DbColumnType(DbTypeKind.Float64);
                case "bit":
                    {
                        var n = precision ?? 1;
                        if (n == 1)
                            return new DbColumnType(DbTypeKind.Bool, Custom: "bit(1)");
                        return new DbColumnType(DbTypeKind.Custom, Custom: String.Concat("bit(", n.ToString(CultureInfo.InvariantCulture), ")"));
                    }
                // Unicode stays true: MySql has no VARCHAR / NVARCHAR split, the character set is DbColumnInfo.CharSet (utf8mb3 / latin1 are Lossy)
                case "char":
                    return new DbColumnType(DbTypeKind.FixedString, Len(charLength), Text: TextOf(charset, collation));
                case "varchar":
                    return new DbColumnType(DbTypeKind.String, Len(charLength), Text: TextOf(charset, collation));
                case "tinytext":
                case "text":
                case "mediumtext":
                    return new DbColumnType(DbTypeKind.Text, TextChars(dataType, charLength, charset), Text: TextOf(charset, collation));
                case "longtext":
                    return new DbColumnType(DbTypeKind.Text, int.MaxValue, Text: TextOf(charset, collation));
                case "binary":
                    return new DbColumnType(DbTypeKind.FixedBinary, Len(charLength));
                case "varbinary":
                    return new DbColumnType(DbTypeKind.Binary, Len(charLength));
                case "tinyblob":
                    return new DbColumnType(DbTypeKind.Blob, 255);
                case "blob":
                    return new DbColumnType(DbTypeKind.Blob, 65535);
                case "mediumblob":
                    return new DbColumnType(DbTypeKind.Blob, 16777215);
                case "longblob":
                    return new DbColumnType(DbTypeKind.Blob, int.MaxValue);
                case "date":
                    return new DbColumnType(DbTypeKind.Date);
                case "time":
                    return new DbColumnType(DbTypeKind.Time, 0, (byte)(timePrecision ?? 0));
                case "datetime":
                    return new DbColumnType(DbTypeKind.DateTime, 0, (byte)(timePrecision ?? 0));
                case "timestamp":
                    return new DbColumnType(DbTypeKind.DateTime, 0, (byte)(timePrecision ?? 0), Custom: "timestamp");
                case "json":
                    return new DbColumnType(DbTypeKind.Json);
                case "enum":
                    return new DbColumnType(DbTypeKind.Enum, Text: TextOf(charset, collation), Custom: ct);
            }
            // set(...), year, geometry, point, vector ...: no neutral kind (Incompatible without a converter)
            return new DbColumnType(DbTypeKind.Custom, Custom: ct);
        }

        /// <summary>
        /// TEXT family length in characters: the byte limit of the type divided by the bytes per character of the charset
        /// </summary>
        static int TextChars(String dataType, long? charLength, String charset)
        {
            long bytes = dataType switch
            {
                "tinytext" => 255,
                "text" => 65535,
                _ => 16777215,
            };
            var per = BytesPerChar(charset);
            var chars = bytes / per;
            // CHARACTER_MAXIMUM_LENGTH reports the byte limit on MySql; when a server reports characters, trust the smaller value
            if (charLength != null && charLength.Value > 0 && charLength.Value < chars)
                chars = charLength.Value;
            return (int)chars;
        }

        static int BytesPerChar(String charset)
        {
            if (charset == null)
                return 4;
            if (charset.StartsWith("utf8mb4", StringComparison.OrdinalIgnoreCase) || charset.StartsWith("utf32", StringComparison.OrdinalIgnoreCase) || charset.StartsWith("utf16", StringComparison.OrdinalIgnoreCase))
                return 4;
            if (charset.StartsWith("utf8", StringComparison.OrdinalIgnoreCase))
                return 3;
            if (charset.StartsWith("ucs2", StringComparison.OrdinalIgnoreCase))
                return 2;
            if (charset.StartsWith("gb18030", StringComparison.OrdinalIgnoreCase))
                return 4;
            if (charset.StartsWith("big5", StringComparison.OrdinalIgnoreCase) || charset.StartsWith("gbk", StringComparison.OrdinalIgnoreCase) || charset.StartsWith("sjis", StringComparison.OrdinalIgnoreCase)
                || charset.StartsWith("cp932", StringComparison.OrdinalIgnoreCase) || charset.StartsWith("euckr", StringComparison.OrdinalIgnoreCase))
                return 2;
            if (charset.StartsWith("ujis", StringComparison.OrdinalIgnoreCase) || charset.StartsWith("eucjpms", StringComparison.OrdinalIgnoreCase))
                return 3;
            return 1;
        }

        /// <summary>
        /// The natural CLR type to read a column of this type as (dynamic tables, TableData): what MySqlConnector returns natively with the
        /// layer's connection settings (GuidFormat=None: BINARY(16) is byte[], TreatTinyAsBoolean: TINYINT(1) is bool, BIT is UInt64)
        /// </summary>
        public static Type ClrTypeOf(in DbColumnType t)
        {
            switch (t.Kind)
            {
                case DbTypeKind.Bool: return MySqlConverters.IsBit(t) ? typeof(UInt64) : typeof(bool);
                case DbTypeKind.Int8: return typeof(sbyte);
                case DbTypeKind.UInt8: return typeof(byte);
                case DbTypeKind.Int16: return typeof(short);
                case DbTypeKind.UInt16: return typeof(ushort);
                case DbTypeKind.Int32: return typeof(int);
                case DbTypeKind.UInt32: return typeof(uint);
                case DbTypeKind.Int64:
                case DbTypeKind.TimeSpan:
                    return typeof(long);
                case DbTypeKind.UInt64: return typeof(ulong);
                case DbTypeKind.Float32: return typeof(float);
                case DbTypeKind.Float64: return typeof(double);
                case DbTypeKind.Decimal: return typeof(decimal);
                case DbTypeKind.String:
                case DbTypeKind.FixedString:
                case DbTypeKind.Text:
                case DbTypeKind.Enum:
                case DbTypeKind.Json:
                case DbTypeKind.Array:
                    return typeof(String);
                case DbTypeKind.Binary:
                case DbTypeKind.FixedBinary:
                case DbTypeKind.Blob:
                case DbTypeKind.Guid:
                    return typeof(byte[]);
                case DbTypeKind.DateTime:
                case DbTypeKind.LocalDateTime:
                case DbTypeKind.DateTimeOffset:
                    return typeof(DateTime);
                case DbTypeKind.Date: return typeof(DateOnly);
                case DbTypeKind.Time: return typeof(TimeSpan);
            }
            var c = t.Custom;
            if (c != null)
            {
                if (c.StartsWith("bit", StringComparison.OrdinalIgnoreCase))
                    return typeof(UInt64);
                if (c.StartsWith("year", StringComparison.OrdinalIgnoreCase))
                    return typeof(int);
                if (c.StartsWith("set", StringComparison.OrdinalIgnoreCase))
                    return typeof(String);
            }
            return typeof(byte[]);
        }

        static bool IsNumeric(String dataType) => dataType switch
        {
            "tinyint" or "smallint" or "mediumint" or "int" or "integer" or "bigint" or "decimal" or "numeric" or "fixed" or "float" or "double" or "real" or "bit" or "year" or "bool" or "boolean" => true,
            _ => false,
        };

        /// <summary>
        /// COLUMN_DEFAULT as provider literal text: MariaDB already returns literal text ('x', NULL as the word NULL), MySql returns the raw value
        /// (text literals are quoted here, numbers / bit literals and expressions (EXTRA DEFAULT_GENERATED) are kept as shown)
        /// </summary>
        public static String NormalizeDefault(String value, String dataType, String extra, bool mariaDb)
        {
            if (value == null)
                return null;
            if (mariaDb)
                return String.Equals(value, "NULL", StringComparison.OrdinalIgnoreCase) ? null : value;
            if (extra != null && extra.IndexOf("DEFAULT_GENERATED", StringComparison.OrdinalIgnoreCase) >= 0)
                return value;
            if (IsNumeric(dataType))
                return value;
            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && (dataType == "binary" || dataType == "varbinary"))
                return value;
            return String.Concat("'", value.Replace("'", "''"), "'");
        }
    }
}
