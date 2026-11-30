using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// Reads table state from the SQL Server catalog views (sys.objects / sys.columns / sys.types / sys.indexes / sys.index_columns /
    /// sys.partition_schemes / sys.partition_functions / sys.partition_range_values / sys.partitions / sys.extended_properties), one command of
    /// 4 statements (4 result sets) for ANY number of tables: one round trip, one statement text.
    /// The schema and the table names are 2 parameters: the names as a JSON array (OPENJSON ... WITH (n sysname '$')), so the name comparison
    /// uses the database collation, exactly the server's identifier rules; rows are mapped back to the REQUESTED spelling with
    /// DbDialect.IdentifierComparer (case insensitive when the database collation is _CI).
    ///
    /// Normalization (the comparison is on DbColumnType, RawType keeps the T-SQL text for messages):
    /// - types through MsSqlTypes.Parse (nvarchar(k) -> String(k / 2 chars): the dialect declares String(n) as nvarchar(2n); varchar with a
    ///   _BIN collation -> Ascii; the collation is kept, _CI -> CaseInsensitive). Alias types (CREATE TYPE x FROM nvarchar(20), sysname) are
    ///   resolved to their system type; user CLR types and table types are Custom with the type name.
    /// - defaults: SQL Server stores the definition text with added parentheses ("((0))", "(N'')", "(sysutcdatetime())"): the outer
    ///   parentheses are removed, an N'..' literal is reported as '..' (as the other readers report text defaults), (NULL) -> no default.
    ///   DbColumnInfo.DefaultName is the constraint name (DF_table_column for defaults the layer created).
    /// - identity (sys.columns.is_identity), computed columns (definition, outer parentheses removed), comments = the MS_Description extended
    ///   property (table: minor_id 0, column: minor_id = column_id), HasTriggers = any sys.triggers row of the table.
    /// - indices: key columns only in key order (INCLUDE columns and the partition column SQL Server adds to a non unique index are not key
    ///   columns), descending keys, filter_definition -> Where (outer parentheses removed), the primary key index is listed with Primary
    ///   (the core skips it like on the other providers), Clustered for the clustered index; Method = sys.indexes.type_desc.
    /// - partitions (heap / clustered index on a partition scheme): the layer's names are derived from the bounds with the rule encoded in the
    ///   partition function name (see MsSqlPartitions): with n boundaries b1..bn (RANGE RIGHT) partition 1 = (-inf, b1) is named after
    ///   Lower(b1), partition k = [b(k-1), bk) after b(k-1), partition n+1 = [bn, +inf) is "pmax" (IsOverflow) only when the function declares
    ///   an overflow, else it isn't reported (it exists physically and stays empty). A function the layer didn't create: p1..pN by number,
    ///   the last one open ended (IsOverflow). UpperBound: datetime2 / datetime / date -> DateTime (Utc), integer -> long.
    ///   DbPartitionState.Expression is the partition column name UNQUOTED (the planner compares it after removing ` and " quotes only).
    /// - statistics (only when asked): rows = sys.partitions.rows of the heap / clustered index, data / index bytes = used pages of
    ///   sys.allocation_units (the same numbers as sys.dm_db_partition_stats, without needing VIEW DATABASE STATE), also per partition;
    ///   DbTableStats.Updated = sys.objects.modify_date (the last schema change: SQL Server keeps no persistent "last data change").
    /// </summary>
    /// <remarks>
    /// Lifetime: stateless, one per provider, thread safe. Runs on the session it is given (DbSession.ReaderAsync: diagnostics, the pooled
    /// connection) and only reads catalog views: no table access, no locks beyond the catalog's own metadata visibility rules.
    /// </remarks>
    public sealed class MsSqlSchemaReader : DbSchemaReader
    {
        #region Statements

        static readonly String M = DbSqlHandler.Marker.ToString();

        /// <summary>
        /// The requested tables / views of the schema (a CTE repeated per statement: no temp table, no write, works on a read only session)
        /// </summary>
        const String TablesCte = "WITH t AS (SELECT o.object_id, o.name, o.type, DATEADD(minute, -DATEPART(TZOFFSET, SYSDATETIMEOFFSET()), o.create_date) AS create_date, DATEADD(minute, -DATEPART(TZOFFSET, SYSDATETIMEOFFSET()), o.modify_date) AS modify_date FROM sys.objects o WHERE o.schema_id = SCHEMA_ID(@s) AND o.type IN ('U', 'V') AND o.name IN (SELECT j.n FROM OPENJSON(@j) WITH (n sysname '$') j)) ";

        /// <summary>
        /// Used bytes of a partition (p = sys.partitions): in row, LOB and row overflow allocation units (container_id = partition_id = hobt_id)
        /// </summary>
        const String PartitionBytes = "(SELECT COALESCE(SUM(CAST(a.used_pages AS bigint)), 0) * 8192 FROM sys.allocation_units a WHERE a.container_id = p.partition_id)";

        const String StatsOn = """
            , (SELECT COALESCE(SUM(p.rows), 0) FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id < 2),
            (SELECT COALESCE(SUM(CAST(a.used_pages AS bigint)), 0) * 8192 FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = p.partition_id WHERE p.object_id = t.object_id AND p.index_id < 2),
            (SELECT COALESCE(SUM(CAST(a.used_pages AS bigint)), 0) * 8192 FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = p.partition_id WHERE p.object_id = t.object_id AND p.index_id > 1)
            """;

        /// <summary>
        /// 0: name, 1: type, 2: create_date, 3: modify_date, 4: comment, 5: has triggers, 6: lock escalation, 7: memory optimized, 8: temporal type,
        /// 9: data space type (FG / PS), 10: data space name, 11: heap / clustered index type, 12: data compression, [13..15: rows, data, index bytes]
        /// </summary>
        const String TablesSql = """
            SELECT t.name, t.type, t.create_date, t.modify_date, CONVERT(nvarchar(4000), ep.value),
                   CASE WHEN EXISTS (SELECT 1 FROM sys.triggers tr WHERE tr.parent_id = t.object_id) THEN 1 ELSE 0 END,
                   tb.lock_escalation_desc, tb.is_memory_optimized, tb.temporal_type, ds.type, ds.name, i.type,
                   (SELECT TOP (1) p.data_compression_desc FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id = i.index_id ORDER BY p.partition_number)
                   {0}
            FROM t
            LEFT JOIN sys.tables tb ON tb.object_id = t.object_id
            LEFT JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id < 2
            LEFT JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
            LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = t.object_id AND ep.minor_id = 0 AND ep.name = N'MS_Description'
            """;

        /// <summary>
        /// 0: table, 1: column, 2: column_id, 3: type name, 4: is_user_defined, 5: is_assembly_type, 6: is_table_type, 7: system type name,
        /// 8: max_length, 9: precision, 10: scale, 11: collation, 12: is_nullable, 13: is_identity, 14: is_computed, 15: computed definition,
        /// 16: is_persisted, 17: default name, 18: default definition, 19: comment
        /// </summary>
        const String ColumnsSql = """
            SELECT t.name, c.name, c.column_id, ut.name, ut.is_user_defined, ut.is_assembly_type, ut.is_table_type, bt.name,
                   c.max_length, c.precision, c.scale, c.collation_name, c.is_nullable, c.is_identity, c.is_computed,
                   cc.definition, cc.is_persisted, dc.name, dc.definition, CONVERT(nvarchar(4000), ep.value)
            FROM t
            JOIN sys.columns c ON c.object_id = t.object_id
            JOIN sys.types ut ON ut.user_type_id = c.user_type_id
            LEFT JOIN sys.types bt ON bt.user_type_id = c.system_type_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
            LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = N'MS_Description'
            ORDER BY t.name, c.column_id
            """;

        /// <summary>
        /// Key columns in key order (columnstore indexes: every column), one row per index column.
        /// 0: table, 1: index, 2: index type, 3: type_desc, 4: is_unique, 5: is_primary_key, 6: filter_definition, 7: column, 8: is_descending_key
        /// </summary>
        const String IndicesSql = """
            SELECT t.name, i.name, i.type, i.type_desc, i.is_unique, i.is_primary_key, i.filter_definition, c.name, ic.is_descending_key
            FROM t
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id > 0 AND i.is_hypothetical = 0
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE ic.key_ordinal > 0 OR i.type IN (5, 6)
            ORDER BY t.name, i.is_primary_key DESC, i.name, i.index_id, ic.key_ordinal, ic.index_column_id
            """;

        /// <summary>
        /// The [DbFullText] indexes the layer created (see MsSqlDialect.FullText.cs): hidden columns in the table's full text index.
        /// 0: table, 1: ["name", "column", ...]
        /// </summary>
        const String FullTextSql = """
            SELECT t.name, CONVERT(nvarchar(4000), ep.value)
            FROM t
            JOIN sys.fulltext_index_columns f ON f.object_id = t.object_id
            JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = f.object_id AND ep.minor_id = f.column_id AND ep.name = N'sw_fulltext'
            ORDER BY t.name, f.column_id
            """;

        /// <summary>
        /// One row per partition of the heap / clustered index of a table on a partition scheme.
        /// 0: table, 1: function, 2: boundary_value_on_right, 3: partition_number, 4: upper boundary (null for the last), 5: partition column,
        /// 6: filegroup, 7: rows, 8: used bytes
        /// </summary>
        const String PartitionsSql = """
            SELECT t.name, pf.name, pf.boundary_value_on_right, p.partition_number, hi.value,
                   (SELECT c.name FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                    WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.partition_ordinal = 1),
                   fg.name, {0}
            FROM t
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id < 2
            JOIN sys.partition_schemes ps ON ps.data_space_id = i.data_space_id
            JOIN sys.partition_functions pf ON pf.function_id = ps.function_id
            JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id
            LEFT JOIN sys.partition_range_values hi ON hi.function_id = pf.function_id AND hi.boundary_id = p.partition_number
            LEFT JOIN sys.destination_data_spaces dd ON dd.partition_scheme_id = ps.data_space_id AND dd.destination_id = p.partition_number
            LEFT JOIN sys.filegroups fg ON fg.data_space_id = dd.data_space_id
            ORDER BY t.name, p.partition_number
            """;

        const String PartitionStatsOn = "p.rows, " + PartitionBytes;
        const String PartitionStatsOff = "CAST(0 AS bigint), CAST(0 AS bigint)";

        /// <summary>
        /// The tables / views of a schema (null = SCHEMA_NAME(), the user's default schema), optionally filtered by LIKE (escape \), Microsoft
        /// shipped objects excluded
        /// </summary>
        const String ListCte = "WITH t AS (SELECT o.object_id, o.name, o.type, DATEADD(minute, -DATEPART(TZOFFSET, SYSDATETIMEOFFSET()), o.create_date) AS create_date, DATEADD(minute, -DATEPART(TZOFFSET, SYSDATETIMEOFFSET()), o.modify_date) AS modify_date FROM sys.objects o WHERE o.schema_id = SCHEMA_ID(@s) AND o.type IN ('U', 'V') AND o.is_ms_shipped = 0 AND (@l IS NULL OR o.name LIKE @l ESCAPE '\\')) ";

        /// <summary>
        /// 0: name, 1: type, 2: comment, 3: heap / clustered index type, 4: memory optimized, 5: temporal type, 6: data space type, 7: modify_date,
        /// [8..10: rows, data, index bytes]
        /// </summary>
        const String ListTablesSql = """
            SELECT t.name, t.type, CONVERT(nvarchar(4000), ep.value), i.type, tb.is_memory_optimized, tb.temporal_type, ds.type, t.modify_date
                   {0}
            FROM t
            LEFT JOIN sys.tables tb ON tb.object_id = t.object_id
            LEFT JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id < 2
            LEFT JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
            LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = t.object_id AND ep.minor_id = 0 AND ep.name = N'MS_Description'
            ORDER BY t.name
            """;

        const String SchemasSql = """
            SELECT s.name, CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128)),
                   CASE WHEN s.name IN (N'sys', N'INFORMATION_SCHEMA', N'guest') OR s.schema_id BETWEEN 16384 AND 16399 THEN 1 ELSE 0 END
            FROM sys.schemas s
            ORDER BY s.name
            """;

        const String DatabasesSql = "SELECT name FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1 ORDER BY name";

        static String ReadShape(bool stats) => String.Concat(
            "DECLARE @s sysname = COALESCE(", M, ", SCHEMA_NAME()), @j nvarchar(max) = ", M, ";\n",
            TablesCte, String.Format(CultureInfo.InvariantCulture, TablesSql, stats ? StatsOn : ""), ";\n",
            TablesCte, ColumnsSql, ";\n",
            TablesCte, IndicesSql, ";\n",
            TablesCte, String.Format(CultureInfo.InvariantCulture, PartitionsSql, stats ? PartitionStatsOn : PartitionStatsOff), ";\n",
            TablesCte, FullTextSql, ";\n");

        static String ListShape(bool stats) => String.Concat(
            "DECLARE @s sysname = COALESCE(", M, ", SCHEMA_NAME()), @l nvarchar(4000) = ", M, ";\n",
            ListCte, String.Format(CultureInfo.InvariantCulture, ListTablesSql, stats ? StatsOn : ""), ";\n",
            ListCte, String.Format(CultureInfo.InvariantCulture, PartitionsSql, stats ? PartitionStatsOn : PartitionStatsOff), ";\n");

        #endregion//Statements

        #region Execution

        /// <summary>
        /// Run a catalog command through the session (DbSession.ReaderAsync(DbSql): diagnostics, the session's connection): shape text with one
        /// DbSqlHandler.Marker per String value
        /// </summary>
        static async ValueTask<TResult> RunAsync<TState, TResult>(DbSession s, String shape, String[] values, TState state,
            Func<DbDataReader, TState, CancellationToken, ValueTask<TResult>> parse, CancellationToken ct)
        {
            var pv = DbParamValues.Rent();
            for (var i = 0; i < values.Length; ++i)
                pv.Set(i, values[i]);
            var st = DbRawSql.Statement(s.Db, s.Dialect, shape.AsSpan(), values.Length, pv, null, DbStatementKind.Raw);
            using var sql = new DbSql(st, pv);
            await using var r = await s.ReaderAsync(sql, ct);
            return await parse(r.Inner, state, ct);
        }

        #endregion//Execution

        #region Field helpers

        static String Str(DbDataReader r, int i)
        {
            if (r.IsDBNull(i))
                return null;
            var v = r.GetValue(i);
            return v as String ?? Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        static long Long(DbDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);

        static int Int(DbDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToInt32(r.GetValue(i), CultureInfo.InvariantCulture);

        static bool Bool(DbDataReader r, int i) => !r.IsDBNull(i) && Convert.ToBoolean(r.GetValue(i), CultureInfo.InvariantCulture);

        static DateTime? Time(DbDataReader r, int i)
        {
            if (r.IsDBNull(i))
                return null;
            // sys.objects dates are server local time: converted to UTC in the statement (with the server's current offset)
            return r.GetValue(i) is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
        }

        static String Empty(String s) => String.IsNullOrEmpty(s) ? null : s;

        #endregion//Field helpers

        #region Normalization

        /// <summary>
        /// True if s[0] is a '(' whose matching ')' is the last character (quotes and [identifiers] respected)
        /// </summary>
        static bool Wrapped(String s)
        {
            if (s.Length < 2 || s[0] != '(' || s[^1] != ')')
                return false;
            var depth = 0;
            for (var i = 0; i < s.Length; ++i)
            {
                var c = s[i];
                if (c == '\'')
                {
                    // skip the literal ('' is an escaped quote)
                    for (++i; i < s.Length; ++i)
                        if (s[i] == '\'')
                        {
                            if (i + 1 < s.Length && s[i + 1] == '\'')
                                ++i;
                            else
                                break;
                        }
                    continue;
                }
                if (c == '[')
                {
                    for (++i; i < s.Length; ++i)
                        if (s[i] == ']')
                        {
                            if (i + 1 < s.Length && s[i + 1] == ']')
                                ++i;
                            else
                                break;
                        }
                    continue;
                }
                if (c == '(')
                    ++depth;
                else if (c == ')')
                {
                    --depth;
                    if (depth == 0)
                        return i == s.Length - 1;
                }
            }
            return false;
        }

        /// <summary>
        /// An expression as the catalog stores it without the parentheses SQL Server adds around it: "((0))" -> "0", "([a]=(1))" -> "[a]=(1)"
        /// </summary>
        internal static String Unwrap(String expr)
        {
            if (expr == null)
                return null;
            var s = expr.Trim();
            while (Wrapped(s))
                s = s.Substring(1, s.Length - 2).Trim();
            return s;
        }

        /// <summary>
        /// A default definition as provider literal text like the other readers report it: "((0))" -> "0", "(N'abc')" -> "'abc'",
        /// "(sysutcdatetime())" -> "sysutcdatetime()", "(NULL)" -> null
        /// </summary>
        internal static String NormalizeDefault(String definition)
        {
            var s = Unwrap(definition);
            if (s == null || s.Length == 0 || String.Equals(s, "NULL", StringComparison.OrdinalIgnoreCase))
                return null;
            if (s.Length >= 3 && (s[0] == 'N' || s[0] == 'n') && s[1] == '\'' && s[^1] == '\'' && IsSingleLiteral(s, 1))
                return s.Substring(1);
            return s;
        }

        /// <summary>
        /// True if s[start..] is exactly one quoted literal
        /// </summary>
        static bool IsSingleLiteral(String s, int start)
        {
            for (var i = start + 1; i < s.Length; ++i)
                if (s[i] == '\'')
                {
                    if (i + 1 < s.Length && s[i + 1] == '\'')
                    {
                        ++i;
                        continue;
                    }
                    return i == s.Length - 1;
                }
            return false;
        }

        /// <summary>
        /// A partition boundary (sql_variant) as the planner's bound: date / time types -> DateTime Utc, integers -> long, else null
        /// </summary>
        static Object Bound(Object v) => v switch
        {
            null => null,
            DateTime d => DateTime.SpecifyKind(d, DateTimeKind.Utc),
            DateTimeOffset o => o.UtcDateTime,
            DateOnly d => DateTime.SpecifyKind(d.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc),
            long l => l,
            int i => (long)i,
            short s => (long)s,
            byte b => (long)b,
            decimal m when m == decimal.Truncate(m) && m >= long.MinValue && m <= long.MaxValue => (long)m,
            _ => null,
        };

        static String BoundText(Object v) => v switch
        {
            null => null,
            DateTime d => d.ToString(d.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
            _ => Convert.ToString(v, CultureInfo.InvariantCulture),
        };

        #endregion//Normalization

        #region Rows

        sealed class RawColumn
        {
            public String Name;
            public int Ordinal;
            public String TypeName;
            public String UserType;
            public int MaxLength;
            public int Precision;
            public int Scale;
            public String Collation;
            public bool Nullable;
            public bool Identity;
            public String Computed;
            public String DefaultName;
            public String Default;
            public String Comment;
        }

        sealed class RawIndex
        {
            public String Name;
            public int Type;
            public String TypeDesc;
            public bool Unique;
            public bool Primary;
            public bool FullText;
            public String Where;
            public readonly List<DbIndexColumn> Columns = new();
        }

        sealed class RawPartition
        {
            public String Function;
            public bool Right;
            public int Number;
            public Object Upper;
            public String Column;
            public String Filegroup;
            public long Rows;
            public long Bytes;
        }

        sealed class TableRows
        {
            public String Name;
            public String Type;
            public DateTime? Created;
            public String Comment;
            public bool Triggers;
            public bool Temporal;
            public bool Clustered;
            public bool Columnstore;
            public Dictionary<String, String> Options;
            public DbTableStats Stats;
            public readonly List<RawColumn> Columns = new();
            public readonly List<RawIndex> Indices = new();
            public readonly List<RawPartition> Partitions = new();
        }

        sealed class ReadState
        {
            /// <summary>
            /// Requested name -> rows (null until the table row was read), keyed with the server's identifier comparer
            /// </summary>
            public Dictionary<String, TableRows> Tables;
            /// <summary>
            /// Catalog / requested name -> requested name
            /// </summary>
            public Dictionary<String, String> Requested;
            public bool Stats;
        }

        #endregion//Rows

        #region ReadAsync

        /// <summary>
        /// Read tables, missing tables are absent from the result (keyed by the REQUESTED name, matched with the dialect's identifier comparer).
        /// One command of 5 catalog statements for any number of tables.
        /// </summary>
        public override async ValueTask<IReadOnlyDictionary<String, DbTableInfo>> ReadAsync(DbSession s, String schema, IReadOnlyCollection<String> tables, bool stats, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(tables);
            var d = s.Dialect;
            var cmp = d.IdentifierComparer ?? StringComparer.Ordinal;
            var result = new Dictionary<String, DbTableInfo>(tables.Count, cmp);
            var names = new List<String>(tables.Count);
            var byName = new Dictionary<String, TableRows>(tables.Count, cmp);
            var requested = new Dictionary<String, String>(tables.Count, cmp);
            foreach (var n in tables)
                if (n != null && requested.TryAdd(n, n))
                {
                    names.Add(n);
                    byName[n] = null;
                }
            if (names.Count == 0)
                return result;
            var state = new ReadState { Tables = byName, Requested = requested, Stats = stats };
            await RunAsync(s, ReadShape(stats), [Empty(schema), JsonSerializer.Serialize(names)], state, ParseReadAsync, ct);
            foreach (var kv in byName)
                if (kv.Value != null)
                    result[kv.Key] = Build(d, schema, kv.Key, kv.Value);
            return result;
        }

        static TableRows Find(ReadState st, String catalogName)
        {
            if (catalogName == null || !st.Tables.TryGetValue(catalogName, out var t))
                return null;
            return t;
        }

        static async ValueTask<bool> ParseReadAsync(DbDataReader r, ReadState st, CancellationToken ct)
        {
            // tables
            while (await r.ReadAsync(ct))
            {
                var cat = Str(r, 0);
                if (cat == null || !st.Requested.TryGetValue(cat, out var requested))
                    continue;
                var t = TableRow(r, requested, st.Stats);
                st.Tables[requested] = t;
            }
            // columns
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var t = Find(st, Str(r, 0));
                if (t != null && !MsSqlDialect.IsFullTextColumn(Str(r, 1)))
                    t.Columns.Add(Column(r));
            }
            // indices (one row per key column)
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var t = Find(st, Str(r, 0));
                if (t == null || MsSqlDialect.IsFullTextColumn(Str(r, 7)))
                    continue;
                var name = Str(r, 1);
                var ixs = t.Indices;
                var ix = ixs.Count > 0 && String.Equals(ixs[^1].Name, name, StringComparison.Ordinal) ? ixs[^1] : null;
                if (ix == null)
                {
                    ix = new RawIndex
                    {
                        Name = name,
                        Type = Int(r, 2),
                        TypeDesc = Str(r, 3),
                        Unique = Bool(r, 4),
                        Primary = Bool(r, 5),
                        Where = Empty(Unwrap(Str(r, 6))),
                    };
                    ixs.Add(ix);
                }
                ix.Columns.Add(new DbIndexColumn(Str(r, 7), Bool(r, 8), 0));
            }
            // partitions
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var t = Find(st, Str(r, 0));
                if (t != null)
                    t.Partitions.Add(Partition(r));
            }
            // full text indexes
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var t = Find(st, Str(r, 0));
                var def = t == null ? null : JsonSerializer.Deserialize<String[]>(Str(r, 1) ?? "[]");
                if (def == null || def.Length < 2)
                    continue;
                var ix = new RawIndex { Name = def[0], TypeDesc = "FULLTEXT", FullText = true };
                for (var i = 1; i < def.Length; ++i)
                    ix.Columns.Add(new DbIndexColumn(def[i], false, 0));
                t.Indices.Add(ix);
            }
            return true;
        }

        static TableRows TableRow(DbDataReader r, String name, bool stats)
        {
            var type = Str(r, 1)?.Trim();
            var ixType = r.IsDBNull(11) ? -1 : Int(r, 11);
            var t = new TableRows
            {
                Name = name,
                Type = type,
                Created = Time(r, 2),
                Comment = Empty(Str(r, 4)),
                Triggers = Bool(r, 5),
                Temporal = Int(r, 8) == 2,
                Clustered = ixType == 1 || ixType == 5,
                Columnstore = ixType == 5,
            };
            if (type == "U")
            {
                var o = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
                var dc = Str(r, 12);
                if (dc != null)
                    o["DATA_COMPRESSION"] = dc;
                var le = Str(r, 6);
                if (le != null)
                    o["LOCK_ESCALATION"] = le;
                if (Bool(r, 7))
                    o["MEMORY_OPTIMIZED"] = "ON";
                if (t.Temporal)
                    o["SYSTEM_VERSIONING"] = "ON";
                var dsType = Str(r, 9)?.Trim();
                var ds = Str(r, 10);
                if (ds != null)
                    o[dsType == "PS" ? "PARTITION_SCHEME" : "FILEGROUP"] = ds;
                o["STORAGE"] = ixType switch { 0 => "HEAP", 1 => "CLUSTERED", 5 => "CLUSTERED COLUMNSTORE", _ => "OTHER" };
                t.Options = o;
                if (stats)
                    t.Stats = new DbTableStats { ApproxRows = Long(r, 13), DataBytes = Long(r, 14), IndexBytes = Long(r, 15), Updated = Time(r, 3) };
            }
            else
                t.Options = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
            return t;
        }

        static RawColumn Column(DbDataReader r)
        {
            var typeName = Str(r, 3);
            var userDefined = Bool(r, 4);
            var assembly = Bool(r, 5);
            var tableType = Bool(r, 6);
            var system = Str(r, 7);
            String userType = null;
            if (userDefined && (assembly || tableType))
                userType = typeName;
            else if (!assembly && system != null)
                // alias types (CREATE TYPE x FROM ..., sysname) -> the system type; system CLR types (hierarchyid, geometry ...) keep their name
                typeName = system;
            var computed = Bool(r, 14);
            return new RawColumn
            {
                Name = Str(r, 1),
                Ordinal = Int(r, 2),
                TypeName = typeName,
                UserType = userType,
                MaxLength = Int(r, 8),
                Precision = Int(r, 9),
                Scale = Int(r, 10),
                Collation = Str(r, 11),
                Nullable = Bool(r, 12),
                Identity = Bool(r, 13),
                Computed = computed ? Unwrap(Str(r, 15)) : null,
                DefaultName = Str(r, 17),
                Default = computed ? null : NormalizeDefault(Str(r, 18)),
                Comment = Empty(Str(r, 19)),
            };
        }

        static RawPartition Partition(DbDataReader r) => new RawPartition
        {
            Function = Str(r, 1),
            Right = Bool(r, 2),
            Number = Int(r, 3),
            Upper = r.IsDBNull(4) ? null : r.GetValue(4),
            Column = Str(r, 5),
            Filegroup = Str(r, 6),
            Rows = Long(r, 7),
            Bytes = Long(r, 8),
        };

        /// <summary>
        /// The partitions of one table as the layer names them (see the class remarks), in partition number order
        /// </summary>
        static List<DbPartitionInfo> Partitions(List<RawPartition> raw)
        {
            var list = new List<DbPartitionInfo>(raw.Count);
            if (raw.Count == 0)
                return list;
            var f = raw[0];
            DbTimeInterval? interval = null;
            long step = 0;
            var overflow = false;
            // the layer's naming rule: a function it created (pf_<table>_<unit>[_o], RANGE RIGHT)
            var layer = f.Right && MsSqlPartitions.TryParse(f.Function, out interval, out step, out overflow);
            Object previous = null;
            for (var i = 0; i < raw.Count; ++i)
            {
                var p = raw[i];
                var upper = Bound(p.Upper);
                var last = p.Upper == null;
                if (!layer)
                {
                    list.Add(new DbPartitionInfo
                    {
                        Name = String.Concat("p", p.Number.ToString(CultureInfo.InvariantCulture)),
                        Bound = last ? "MAXVALUE" : BoundText(p.Upper),
                        UpperBound = upper,
                        IsOverflow = last,
                        ApproxRows = p.Rows,
                        DataBytes = p.Bytes,
                        Location = Location(p.Filegroup),
                    });
                    continue;
                }
                if (last)
                {
                    // [bn, +inf): the overflow partition when declared, else it isn't a partition of the layer (stays empty)
                    if (overflow)
                        list.Add(new DbPartitionInfo
                        {
                            Name = "pmax",
                            Bound = "MAXVALUE",
                            IsOverflow = true,
                            ApproxRows = p.Rows,
                            DataBytes = p.Bytes,
                            Location = Location(p.Filegroup),
                        });
                    continue;
                }
                var lower = previous ?? MsSqlPartitions.Lower(upper, interval, step);
                list.Add(new DbPartitionInfo
                {
                    Name = MsSqlPartitions.Name(lower, interval) ?? String.Concat("p", p.Number.ToString(CultureInfo.InvariantCulture)),
                    Bound = BoundText(p.Upper),
                    UpperBound = upper,
                    ApproxRows = p.Rows,
                    DataBytes = p.Bytes,
                    Location = Location(p.Filegroup),
                });
                previous = upper;
            }
            return list;
        }

        static String Location(String filegroup) => filegroup == null || String.Equals(filegroup, "PRIMARY", StringComparison.OrdinalIgnoreCase) ? null : filegroup;

        static DbTableInfo Build(DbDialect d, String schema, String requested, TableRows t)
        {
            List<String> pk = null;
            var indices = new DbIndexInfo[t.Indices.Count];
            for (var i = 0; i < indices.Length; ++i)
            {
                var ix = t.Indices[i];
                if (ix.Primary && pk == null)
                {
                    pk = new List<String>(ix.Columns.Count);
                    foreach (var c in ix.Columns)
                        pk.Add(c.Column);
                }
                indices[i] = new DbIndexInfo
                {
                    Name = ix.Name,
                    Columns = ix.Columns.ToArray(),
                    Unique = ix.Unique,
                    FullText = ix.FullText,
                    Primary = ix.Primary,
                    Clustered = ix.Type == 1 || ix.Type == 5,
                    Method = ix.TypeDesc,
                    Where = ix.Where,
                };
            }
            var pkSet = pk == null ? null : new HashSet<String>(pk, StringComparer.OrdinalIgnoreCase);
            var cols = new DbColumnInfo[t.Columns.Count];
            for (var i = 0; i < cols.Length; ++i)
            {
                var c = t.Columns[i];
                var type = MsSqlTypes.Parse(c.TypeName, c.MaxLength, c.Precision, c.Scale, c.Collation, c.UserType);
                cols[i] = new DbColumnInfo
                {
                    Name = c.Name,
                    Ordinal = c.Ordinal,
                    RawType = c.UserType ?? MsSqlTypes.Describe(c.TypeName, c.MaxLength, c.Precision, c.Scale),
                    Type = type,
                    Nullable = c.Nullable,
                    Identity = c.Identity,
                    PrimaryKey = pkSet != null && pkSet.Contains(c.Name),
                    Default = c.Default,
                    DefaultName = c.DefaultName,
                    Computed = c.Computed,
                    Collation = c.Collation,
                    // the character set of the text type: UTF-16 for n(var)char / ntext, UTF-8 for a _UTF8 collation, else the code page of the collation
                    CharSet = c.Collation == null ? null : c.TypeName is "nvarchar" or "nchar" or "ntext" ? "UTF-16" : c.Collation.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase) ? "UTF-8" : "code page",
                    Comment = c.Comment,
                    ClrType = MsSqlTypes.ClrOf(type),
                };
            }
            DbPartitionState part = null;
            if (t.Partitions.Count > 0)
                part = new DbPartitionState { Kind = DbPartitionKind.Range, Expression = t.Partitions[0].Column, Partitions = Partitions(t.Partitions) };
            var view = t.Type == "V";
            return new DbTableInfo
            {
                Ref = DbTableRef.Create(d, Empty(schema), requested),
                Kind = Kind(t.Type, part != null, t.Temporal, t.Clustered),
                Columns = cols,
                PrimaryKey = pk == null ? Array.Empty<String>() : pk.ToArray(),
                Indices = indices,
                Partitioning = part,
                Options = t.Options,
                Comment = t.Comment,
                Created = t.Created,
                Stats = view ? null : t.Stats,
                HasTriggers = t.Triggers,
            };
        }

        static DbTableKind Kind(String type, bool partitioned, bool temporal, bool clustered)
        {
            if (type == "V")
                // an indexed view (clustered index) is materialized
                return clustered ? DbTableKind.MaterializedView : DbTableKind.View;
            if (type != "U")
                return DbTableKind.Other;
            if (temporal)
                return DbTableKind.SystemVersioned;
            return partitioned ? DbTableKind.PartitionedTable : DbTableKind.Table;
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
        /// Tables and views of a schema (null = the user's default schema; LIKE pattern on the name with the portable escape \), with one
        /// Kind = Partition entry per partition of a partitioned table (Parent = the table, Ref.Name = the layer's partition name) after its table:
        /// DbCatalog drops them unless includePartitions. Statistics only when asked (per partition too). One command, 2 statements.
        /// </summary>
        public override ValueTask<IReadOnlyList<DbTableSummary>> ListTablesAsync(DbSession s, String schema, String likePattern, bool stats, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            return RunAsync(s, ListShape(stats), [Empty(schema), likePattern], new ListState { Schema = Empty(schema), Stats = stats, Dialect = s.Dialect }, ParseListAsync, ct);
        }

        static async ValueTask<IReadOnlyList<DbTableSummary>> ParseListAsync(DbDataReader r, ListState st, CancellationToken ct)
        {
            var tables = new List<(String Name, DbTableKind Kind, String Engine, String Comment, DbTableStats Stats)>();
            while (await r.ReadAsync(ct))
            {
                var type = Str(r, 1)?.Trim();
                var ixType = r.IsDBNull(3) ? -1 : Int(r, 3);
                var view = type == "V";
                String engine = null;
                if (!view)
                    engine = Bool(r, 4) ? "memory_optimized" : ixType switch { 0 => "heap", 1 => "clustered", 5 => "columnstore", _ => null };
                var partitioned = String.Equals(Str(r, 6)?.Trim(), "PS", StringComparison.Ordinal);
                var stats = st.Stats && !view ? new DbTableStats { ApproxRows = Long(r, 8), DataBytes = Long(r, 9), IndexBytes = Long(r, 10), Updated = Time(r, 7) } : null;
                tables.Add((Str(r, 0), Kind(type, partitioned, Int(r, 5) == 2, ixType == 1 || ixType == 5), engine, Empty(Str(r, 2)), stats));
            }
            var cmp = st.Dialect.IdentifierComparer ?? StringComparer.Ordinal;
            var raw = new Dictionary<String, List<RawPartition>>(cmp);
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var table = Str(r, 0);
                if (!raw.TryGetValue(table, out var l))
                    raw[table] = l = new List<RawPartition>();
                l.Add(Partition(r));
            }
            var result = new List<DbTableSummary>(tables.Count);
            foreach (var t in tables)
            {
                var parts = raw.TryGetValue(t.Name, out var rl) ? Partitions(rl) : null;
                result.Add(new DbTableSummary
                {
                    Ref = DbTableRef.Create(st.Dialect, st.Schema, t.Name),
                    Kind = t.Kind,
                    Engine = t.Engine,
                    Comment = t.Comment,
                    Partitions = parts?.Count ?? 0,
                    Stats = t.Stats,
                });
                if (parts == null)
                    continue;
                foreach (var p in parts)
                    result.Add(new DbTableSummary
                    {
                        Ref = DbTableRef.Create(st.Dialect, st.Schema, p.Name),
                        Kind = DbTableKind.Partition,
                        Engine = t.Engine,
                        Parent = t.Name,
                        Stats = st.Stats ? new DbTableStats { ApproxRows = p.ApproxRows, DataBytes = p.DataBytes } : null,
                    });
            }
            return result;
        }

        #endregion//ListTablesAsync

        #region Schemas

        /// <summary>
        /// The schemas of the database (sys.schemas: the ones the user can see) with the database collation; IsSystem for sys,
        /// INFORMATION_SCHEMA, guest and the fixed role schemas (db_owner ... db_denydatareader, schema_id 16384..16399)
        /// </summary>
        public override ValueTask<IReadOnlyList<DbSchemaSummary>> ListSchemasAsync(DbSession s, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            return RunAsync(s, SchemasSql, [], 0, ParseSchemasAsync, ct);
        }

        static async ValueTask<IReadOnlyList<DbSchemaSummary>> ParseSchemasAsync(DbDataReader r, int _, CancellationToken ct)
        {
            var l = new List<DbSchemaSummary>();
            while (await r.ReadAsync(ct))
                l.Add(new DbSchemaSummary { Name = Str(r, 0), Collation = Str(r, 1), CharSet = "UTF-8", IsSystem = Int(r, 2) != 0 });
            return l;
        }

        /// <summary>
        /// The online databases of the server the login can access (sys.databases, HAS_DBACCESS)
        /// </summary>
        public override ValueTask<IReadOnlyList<String>> ListDatabasesAsync(DbSession s, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            return RunAsync(s, DatabasesSql, [], 0, ParseDatabasesAsync, ct);
        }

        static async ValueTask<IReadOnlyList<String>> ParseDatabasesAsync(DbDataReader r, int _, CancellationToken ct)
        {
            var l = new List<String>();
            while (await r.ReadAsync(ct))
                l.Add(Str(r, 0));
            return l;
        }

        #endregion//Schemas

#if DEBUG
        /// <summary>
        /// Debug only: what this reader reads
        /// </summary>
        public override String ToString() => "SQL Server catalog reader (sys.objects / columns / types / indexes / partition_* / extended_properties / fulltext_index_columns, one command of 5 statements per read)";
#endif//DEBUG
    }
}
