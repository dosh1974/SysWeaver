using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;

namespace SysWeaver.Db.PostgreSql
{
    /// <summary>
    /// Reads table state from pg_catalog (more precise than information_schema: identity, generated columns, partition bounds, index methods).
    /// Tables are passed as a text[] parameter ($2), one statement text for any number of tables, all 4 queries in one NpgsqlBatch.
    /// Normalization: format_type() text -> DbColumnType ("character varying(64)" -> String(64), "timestamp with time zone" -> DateTime, ...),
    /// the collation name is kept ("C" is the code point order the dialect writes), a nondeterministic collation -> CaseInsensitive.
    /// </summary>
    /// <remarks>
    /// Lifetime: stateless, one per provider, thread safe. It runs on the connection of the session it is given and only reads catalog views:
    /// no table access, no locks. Statistics (row estimates from the last ANALYZE, sizes) are selected only when asked for.
    /// </remarks>
    public sealed class PostgreSqlSchemaReader : DbSchemaReader
    {
        /// <summary>
        /// The statistics columns of a table (c = pg_class alias): estimated rows (reltuples of the last ANALYZE, 0 when never analyzed, as on MySql; a partitioned
        /// table sums its leaf partitions), table size (heap + toast) and index size in bytes
        /// </summary>
        const String StatsOn = """
            CASE WHEN c.relkind = 'p' THEN (SELECT COALESCE(SUM(GREATEST(l.reltuples, 0)), 0)::bigint FROM pg_partition_tree(c.oid) pt JOIN pg_class l ON l.oid = pt.relid WHERE pt.isleaf)
                 ELSE GREATEST(c.reltuples, 0)::bigint END,
            CASE WHEN c.relkind = 'p' THEN (SELECT COALESCE(SUM(pg_table_size(pt.relid)), 0)::bigint FROM pg_partition_tree(c.oid) pt WHERE pt.isleaf)
                 WHEN c.relkind IN ('r', 'm') THEN pg_table_size(c.oid) ELSE 0 END,
            CASE WHEN c.relkind = 'p' THEN (SELECT COALESCE(SUM(pg_indexes_size(pt.relid)), 0)::bigint FROM pg_partition_tree(c.oid) pt WHERE pt.isleaf)
                 WHEN c.relkind IN ('r', 'm') THEN pg_indexes_size(c.oid) ELSE 0 END
            """;

        const String StatsOff = "0::bigint, 0::bigint, 0::bigint";

        const String TablesSql = """
            SELECT c.relname::text, c.relkind::text, c.relispartition, obj_description(c.oid, 'pg_class'), c.reloptions, ts.spcname::text, c.relpersistence::text,
                   EXISTS (SELECT 1 FROM pg_trigger tg WHERE tg.tgrelid = c.oid AND NOT tg.tgisinternal),
                   CASE WHEN c.relkind = 'p' THEN pg_get_partkeydef(c.oid) END,
                   {0}
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_tablespace ts ON ts.oid = c.reltablespace
            WHERE n.nspname = $1::name AND c.relname = ANY($2::name[]) AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
            """;

        const String ColumnsSql = """
            SELECT c.relname::text, a.attname::text, a.attnum::int, format_type(a.atttypid, a.atttypmod), a.attnotnull, a.attidentity::text, a.attgenerated::text,
                   pg_get_expr(d.adbin, d.adrelid), co.collname::text, co.collisdeterministic, col_description(c.oid, a.attnum)
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            LEFT JOIN pg_collation co ON co.oid = a.attcollation AND a.attcollation <> 0
            WHERE n.nspname = $1::name AND c.relname = ANY($2::name[]) AND a.attnum > 0 AND NOT a.attisdropped AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
            ORDER BY c.relname, a.attnum
            """;

        /// <summary>
        /// Key columns only (INCLUDE columns are not part of the key): a plain column by its catalog name, an expression by its definition text;
        /// descending = bit 0 of indoption. Invalid indexes (a failed CREATE INDEX CONCURRENTLY) are ignored: they do not exist for the layer.
        /// </summary>
        const String IndicesSql = """
            SELECT t.relname::text, i.relname::text, x.indisunique, x.indisprimary, am.amname::text,
                   array(SELECT CASE WHEN x.indkey[k] > 0 THEN (SELECT a.attname::text FROM pg_attribute a WHERE a.attrelid = x.indrelid AND a.attnum = x.indkey[k])
                                     ELSE pg_get_indexdef(x.indexrelid, k + 1, true) END
                         FROM generate_series(0, x.indnkeyatts - 1) k ORDER BY k),
                   array(SELECT (x.indoption[k] & 1)::int FROM generate_series(0, x.indnkeyatts - 1) k ORDER BY k),
                   pg_get_expr(x.indpred, x.indrelid)
            FROM pg_index x
            JOIN pg_class t ON t.oid = x.indrelid
            JOIN pg_class i ON i.oid = x.indexrelid
            JOIN pg_am am ON am.oid = i.relam
            JOIN pg_namespace n ON n.oid = t.relnamespace
            WHERE n.nspname = $1::name AND t.relname = ANY($2::name[]) AND x.indisvalid
            ORDER BY t.relname, x.indisprimary DESC, i.relname
            """;

        const String PartitionsSql = """
            SELECT p.relname::text, c.relname::text, pg_get_expr(c.relpartbound, c.oid), ts.spcname::text,
                   {0}
            FROM pg_inherits i
            JOIN pg_class c ON c.oid = i.inhrelid
            JOIN pg_class p ON p.oid = i.inhparent
            JOIN pg_namespace n ON n.oid = p.relnamespace
            LEFT JOIN pg_tablespace ts ON ts.oid = c.reltablespace
            WHERE n.nspname = $1::name AND p.relname = ANY($2::name[]) AND p.relkind = 'p'
            ORDER BY p.relname, c.relname
            """;

        const String ListTablesSql = """
            SELECT c.relname::text, c.relkind::text, c.relispartition, am.amname::text, obj_description(c.oid, 'pg_class'),
                   (SELECT count(*)::int FROM pg_inherits ch WHERE ch.inhparent = c.oid), pc.relname::text,
                   {0}
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_am am ON am.oid = c.relam
            LEFT JOIN pg_inherits ih ON ih.inhrelid = c.oid AND c.relispartition
            LEFT JOIN pg_class pc ON pc.oid = ih.inhparent
            WHERE n.nspname = COALESCE($1::text, current_schema())::name AND c.relkind IN ('r', 'p', 'v', 'm', 'f'){1}
            ORDER BY c.relname
            """;

        const String SchemasSql = """
            SELECT n.nspname::text, pg_encoding_to_char(d.encoding), d.datcollate,
                   n.nspname LIKE 'pg\_%' OR n.nspname = 'information_schema'
            FROM pg_namespace n
            CROSS JOIN pg_database d
            WHERE d.datname = current_database() AND has_schema_privilege(n.oid, 'USAGE')
            ORDER BY n.nspname
            """;

        const String DatabasesSql = "SELECT datname::text FROM pg_database WHERE datallowconn AND NOT datistemplate ORDER BY datname";

        static String Fill(String sql, bool stats) => String.Format(CultureInfo.InvariantCulture, sql, stats ? StatsOn : StatsOff);

        static NpgsqlBatchCommand Command(String sql, String schema, IReadOnlyCollection<String> tables)
        {
            var c = new NpgsqlBatchCommand(sql);
            c.Parameters.Add(new NpgsqlParameter<String> { TypedValue = schema, NpgsqlDbType = NpgsqlDbType.Text });
            var a = new String[tables.Count];
            var n = 0;
            foreach (var t in tables)
                a[n++] = t;
            c.Parameters.Add(new NpgsqlParameter<String[]> { TypedValue = a, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            return c;
        }

        static String Str(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

        sealed class ColumnRow
        {
            public String Name;
            public int Ordinal;
            public String RawType;
            public DbColumnType Type;
            public bool Nullable;
            public bool Identity;
            public String Default;
            public String Computed;
            public String Collation;
            public String Comment;
        }

        sealed class Building
        {
            public String Name;
            public DbTableKind Kind;
            public String Comment;
            public Dictionary<String, String> Options;
            public bool Triggers;
            public String PartKey;
            public DbTableStats Stats;
            public readonly List<ColumnRow> Columns = new();
            public readonly List<DbIndexInfo> Indices = new();
            public readonly List<DbPartitionInfo> Partitions = new();
        }

        /// <summary>
        /// Read tables, missing tables are absent from the result. One batch of 4 catalog queries for any number of tables.
        /// </summary>
        public override async ValueTask<IReadOnlyDictionary<String, DbTableInfo>> ReadAsync(DbSession s, String schema, IReadOnlyCollection<String> tables, bool stats, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(tables);
            var result = new Dictionary<String, DbTableInfo>(StringComparer.Ordinal);
            if (tables.Count == 0)
                return result;
            var dialect = s.Dialect;
            var by = new Dictionary<String, Building>(StringComparer.Ordinal);
            await using var batch = new NpgsqlBatch((NpgsqlConnection)s.Connection)
            {
                BatchCommands =
                {
                    Command(Fill(TablesSql, stats), schema, tables),
                    Command(ColumnsSql, schema, tables),
                    Command(IndicesSql, schema, tables),
                    Command(Fill(PartitionsSql, stats), schema, tables),
                }
            };
            await using var r = await batch.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var b = new Building
                {
                    Name = r.GetString(0),
                    Kind = Kind(r.GetString(1), r.GetBoolean(2)),
                    Comment = Str(r, 3),
                    Triggers = r.GetBoolean(7),
                    PartKey = Str(r, 8),
                    Options = Options(r.IsDBNull(4) ? null : r.GetFieldValue<String[]>(4), Str(r, 5), r.GetString(6)),
                };
                if (stats)
                    b.Stats = new DbTableStats { ApproxRows = r.GetInt64(9), DataBytes = r.GetInt64(10), IndexBytes = r.GetInt64(11) };
                by[b.Name] = b;
            }
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!by.TryGetValue(r.GetString(0), out var b))
                    continue;
                b.Columns.Add(Column(r, b.Columns.Count));
            }
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!by.TryGetValue(r.GetString(0), out var b))
                    continue;
                b.Indices.Add(Index(r, b.Name));
            }
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!by.TryGetValue(r.GetString(0), out var b))
                    continue;
                b.Partitions.Add(Partition(r, stats, b.Name));
            }
            foreach (var b in by.Values)
                result[b.Name] = Build(dialect, schema, b);
            return result;
        }

        static DbTableKind Kind(String relkind, bool isPartition) => relkind switch
        {
            "r" => isPartition ? DbTableKind.Partition : DbTableKind.Table,
            "p" => DbTableKind.PartitionedTable,
            "v" => DbTableKind.View,
            "m" => DbTableKind.MaterializedView,
            _ => DbTableKind.Other,
        };

        /// <summary>
        /// reloptions ("fillfactor=70") as name / value, plus the tablespace and "unlogged"
        /// </summary>
        static Dictionary<String, String> Options(String[] reloptions, String tablespace, String persistence)
        {
            var o = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
            if (reloptions != null)
                foreach (var x in reloptions)
                {
                    var i = x.IndexOf('=');
                    if (i > 0)
                        o[x.Substring(0, i)] = x.Substring(i + 1);
                }
            if (tablespace != null)
                o["tablespace"] = tablespace;
            if (persistence == "u")
                o["unlogged"] = "true";
            return o;
        }

        static ColumnRow Column(NpgsqlDataReader r, int ordinal)
        {
            var raw = r.GetString(3);
            var identityKind = r.GetString(5);
            var generated = r.GetString(6);
            var expr = Str(r, 7);
            var collation = Str(r, 8);
            if (collation == "default")
                collation = null;
            var serial = expr != null && expr.StartsWith("nextval(", StringComparison.Ordinal);
            var computed = generated.Length > 0 && generated[0] != '\0';
            return new ColumnRow
            {
                Name = r.GetString(1),
                Ordinal = ordinal,
                RawType = raw,
                Type = PostgreSqlTypes.Parse(raw, collation, r.IsDBNull(9) || r.GetBoolean(9)),
                Nullable = !r.GetBoolean(4),
                Identity = (identityKind.Length > 0 && identityKind[0] != '\0') || serial,
                Default = computed || serial ? null : Default(expr),
                Computed = computed ? expr : null,
                Collation = collation,
                Comment = Str(r, 10),
            };
        }

        static readonly Regex Literal = new(@"^('(?:[^']|'')*')::[a-z][a-z ]*(?:\(\d+(?:,\d+)?\))?(?:\[\])?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// A default expression as the catalog prints it ("'abc'::character varying" -> "'abc'", "0", "now()", "false")
        /// </summary>
        internal static String Default(String expr)
        {
            if (expr == null)
                return null;
            var m = Literal.Match(expr);
            return m.Success ? m.Groups[1].Value : expr;
        }

        static DbIndexInfo Index(NpgsqlDataReader r, String table)
        {
            // the logical (per table) name: without the table_ prefix PostgreSqlDialect.PhysicalIndexName adds
            var name = r.GetString(1);
            if (name.Length > table.Length + 1 && name.StartsWith(table, StringComparison.Ordinal) && name[table.Length] == '_')
                name = name.Substring(table.Length + 1);
            var cols = r.GetFieldValue<String[]>(5);
            var desc = r.GetFieldValue<int[]>(6);
            var list = new DbIndexColumn[cols.Length];
            var fullText = false;
            for (var i = 0; i < cols.Length; ++i)
            {
                list[i] = new DbIndexColumn(cols[i], i < desc.Length && desc[i] != 0, 0);
                fullText |= cols[i].Contains("to_tsvector", StringComparison.OrdinalIgnoreCase);
            }
            var method = r.GetString(4);
            fullText &= method == "gin" || method == "gist";
            if (fullText)
            {
                // to_tsvector('simple'::regconfig, ((COALESCE("Title", ''::character varying))::text || ' '::text) || ...): the columns
                // inside, in order (what MySql reports for a FULLTEXT index), so searches can name them
                var names = new List<DbIndexColumn>();
                foreach (var c in cols)
                    foreach (Match m in TsColumn.Matches(c))
                    {
                        var n = m.Groups[1].Success ? m.Groups[1].Value.Replace("\"\"", "\"") : m.Groups[2].Value;
                        if (!names.Exists(x => x.Column == n))
                            names.Add(new DbIndexColumn(n, false, 0));
                    }
                if (names.Count > 0)
                    list = names.ToArray();
            }
            return new DbIndexInfo
            {
                Name = name,
                Unique = r.GetBoolean(2),
                Primary = r.GetBoolean(3),
                Method = method,
                Columns = list,
                FullText = fullText,
                Where = Str(r, 7),
            };
        }

        /// <summary>
        /// A column inside a to_tsvector expression: the argument of COALESCE (how the dialect writes it), a quoted or a plain identifier
        /// </summary>
        static readonly Regex TsColumn = new(@"COALESCE\(\s*(?:""((?:[^""]|"""")+)""|([A-Za-z_][A-Za-z0-9_$]*))", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        static readonly Regex RangeBound =new(@"^FOR VALUES FROM \((.*)\) TO \((.*)\)$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        static readonly Regex ListBound = new(@"^FOR VALUES IN \((.*)\)$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        static readonly Regex HashBound = new(@"^FOR VALUES WITH \((.*)\)$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

        static DbPartitionInfo Partition(NpgsqlDataReader r, bool stats, String table)
        {
            // the child table is named table_partition (DbTableRefs.Child): the partition name is the part after the prefix, like a MySql partition
            var name = r.GetString(1);
            if (name.Length > table.Length + 1 && name.StartsWith(table, StringComparison.Ordinal) && name[table.Length] == '_')
                name = name.Substring(table.Length + 1);
            var bound = Str(r, 2) ?? "";
            var text = bound;
            Object upper = null;
            Match m;
            if ((m = RangeBound.Match(bound)).Success)
            {
                text = m.Groups[2].Value;
                upper = ParseBound(text);
            }
            else if ((m = ListBound.Match(bound)).Success)
                text = m.Groups[1].Value;
            else if ((m = HashBound.Match(bound)).Success)
                text = m.Groups[1].Value;
            return new DbPartitionInfo
            {
                Name = name,
                Bound = text,
                UpperBound = upper,
                IsOverflow = bound == "DEFAULT",
                Location = Str(r, 3),
                ApproxRows = stats ? r.GetInt64(4) : 0,
                DataBytes = stats ? r.GetInt64(5) : 0,
            };
        }

        /// <summary>
        /// The upper bound of a single column range as a DateTime (UTC) or long; null for MAXVALUE, several columns or anything else
        /// </summary>
        internal static Object ParseBound(String text)
        {
            var t = text.Trim();
            if (t.Length > 1 && t[0] == '\'' && t[^1] == '\'')
            {
                t = t.Substring(1, t.Length - 2);
                if (DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d))
                    return d;
                return null;
            }
            return long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null;
        }

        static DbTableInfo Build(DbDialect dialect, String schema, Building b)
        {
            var key = new List<String>();
            foreach (var x in b.Indices)
                if (x.Primary)
                    foreach (var c in x.Columns)
                        key.Add(c.Column);
            var cols = new DbColumnInfo[b.Columns.Count];
            for (var i = 0; i < cols.Length; ++i)
            {
                var c = b.Columns[i];
                cols[i] = new DbColumnInfo
                {
                    Name = c.Name,
                    Ordinal = c.Ordinal,
                    RawType = c.RawType,
                    Type = c.Type,
                    Nullable = c.Nullable,
                    Identity = c.Identity,
                    PrimaryKey = key.Contains(c.Name),
                    Default = c.Default,
                    Computed = c.Computed,
                    Collation = c.Collation,
                    Comment = c.Comment,
                    ClrType = PostgreSqlTypes.ClrOf(c.Type),
                };
            }
            return new DbTableInfo
            {
                Ref = DbTableRef.Create(dialect, schema, b.Name),
                Kind = b.Kind,
                Columns = cols,
                PrimaryKey = key,
                Indices = b.Indices,
                Partitioning = b.PartKey == null ? null : PartitionState(b.PartKey, b.Partitions),
                Options = b.Options,
                Comment = b.Comment,
                Stats = b.Stats,
                HasTriggers = b.Triggers,
            };
        }

        /// <summary>
        /// "RANGE (\"Time\")" -> kind + expression, the range partitions ordered by their upper bound (overflow last)
        /// </summary>
        static DbPartitionState PartitionState(String partKey, List<DbPartitionInfo> parts)
        {
            var kind = partKey.StartsWith("HASH", StringComparison.Ordinal) ? DbPartitionKind.Hash : partKey.StartsWith("LIST", StringComparison.Ordinal) ? DbPartitionKind.List : DbPartitionKind.Range;
            var a = partKey.IndexOf('(');
            var expr = a >= 0 && partKey.EndsWith(')') ? partKey.Substring(a + 1, partKey.Length - a - 2) : partKey;
            if (kind == DbPartitionKind.Range)
                parts.Sort(static (x, y) =>
                {
                    if (x.IsOverflow != y.IsOverflow)
                        return x.IsOverflow ? 1 : -1;
                    if (x.UpperBound is DateTime dx && y.UpperBound is DateTime dy)
                        return dx.CompareTo(dy);
                    if (x.UpperBound is long lx && y.UpperBound is long ly)
                        return lx.CompareTo(ly);
                    return String.CompareOrdinal(x.Name, y.Name);
                });
            return new DbPartitionState { Kind = kind, Expression = expr, Partitions = parts };
        }

        /// <summary>
        /// List the tables of a schema (null = the current schema), optionally filtered by a LIKE pattern
        /// </summary>
        public override async ValueTask<IReadOnlyList<DbTableSummary>> ListTablesAsync(DbSession s, String schema, String likePattern, bool stats, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            var dialect = s.Dialect;
            var list = new List<DbTableSummary>();
            await using var cmd = ((NpgsqlConnection)s.Connection).CreateCommand();
            cmd.CommandText = String.Format(CultureInfo.InvariantCulture, ListTablesSql, stats ? StatsOn : StatsOff, likePattern == null ? "" : " AND c.relname LIKE $2");
            cmd.Parameters.Add(new NpgsqlParameter<String> { TypedValue = schema, NpgsqlDbType = NpgsqlDbType.Text });
            if (likePattern != null)
                cmd.Parameters.Add(new NpgsqlParameter<String> { TypedValue = likePattern, NpgsqlDbType = NpgsqlDbType.Text });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var kind = Kind(r.GetString(1), r.GetBoolean(2));
                list.Add(new DbTableSummary
                {
                    Ref = DbTableRef.Create(dialect, schema, r.GetString(0)),
                    Kind = kind,
                    Engine = Str(r, 3) ?? (kind == DbTableKind.View ? null : "heap"),
                    Comment = Str(r, 4),
                    Partitions = r.GetInt32(5),
                    Parent = Str(r, 6),
                    Stats = stats ? new DbTableStats { ApproxRows = r.GetInt64(7), DataBytes = r.GetInt64(8), IndexBytes = r.GetInt64(9) } : null,
                });
            }
            return list;
        }

        /// <summary>
        /// The schemas the connected user may use (system schemas flagged), with the database encoding and collation
        /// </summary>
        public override async ValueTask<IReadOnlyList<DbSchemaSummary>> ListSchemasAsync(DbSession s, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            var list = new List<DbSchemaSummary>();
            await using var cmd = ((NpgsqlConnection)s.Connection).CreateCommand();
            cmd.CommandText = SchemasSql;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new DbSchemaSummary { Name = r.GetString(0), CharSet = Str(r, 1), Collation = Str(r, 2), IsSystem = r.GetBoolean(3) });
            return list;
        }

        /// <summary>
        /// The databases of the server a user can connect to (no templates)
        /// </summary>
        public override async ValueTask<IReadOnlyList<String>> ListDatabasesAsync(DbSession s, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            var list = new List<String>();
            await using var cmd = ((NpgsqlConnection)s.Connection).CreateCommand();
            cmd.CommandText = DatabasesSql;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(r.GetString(0));
            return list;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the catalogs this reader queries
        /// </summary>
        public override String ToString() => "PostgreSql schema reader (pg_class / pg_attribute / pg_index / pg_inherits, one batch of 4 queries per read)";
#endif//DEBUG
    }
}
