using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db.Sqlite
{
    /// <summary>
    /// Reads SQLite tables back (schema = the attached database file):
    /// - "s".sqlite_schema: the CREATE TABLE / CREATE INDEX texts (collations, AUTOINCREMENT, generated column expressions and partial index
    ///   conditions are read from them)
    /// - pragma_table_xinfo: columns (declared type, NOT NULL, default, primary key position, generated)
    /// - pragma_index_list / pragma_index_xinfo: indexes (expression keys have no column: [DbJsonIndex] indexes are matched by name)
    /// Declared types map back to the layer's kinds (see SqliteDialect.ColumnType); index names lose the "table_" prefix the dialect adds.
    /// No comments, no partitions, no table options. Statistics: the row count only (SELECT COUNT(*), when asked).
    /// </summary>
    public sealed class SqliteSchemaReader : DbSchemaReader
    {
        static SQLiteConnection Con(DbSession s) => (SQLiteConnection)s.Connection;

        static String Q(String name) => String.Concat("\"", name.Replace("\"", "\"\""), "\"");

        static String Lit(String s) => String.Concat("'", s.Replace("'", "''"), "'");

        static async ValueTask<List<Object[]>> RowsAsync(SQLiteConnection c, String sql, CancellationToken ct)
        {
            var rows = new List<Object[]>();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var row = new Object[r.FieldCount];
                for (var i = 0; i < row.Length; ++i)
                    row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
                rows.Add(row);
            }
            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            return rows;
        }

        static bool IsText(DbTypeKind k) => k is DbTypeKind.String or DbTypeKind.FixedString or DbTypeKind.Text;

        static String Str(Object o) => o == null ? null : Convert.ToString(o, CultureInfo.InvariantCulture);

        static long Int(Object o) => o == null ? 0 : Convert.ToInt64(o, CultureInfo.InvariantCulture);

        static String SchemaOf(DbSession s, String schema) => schema ?? s.Db.Params?.Schema ?? "main";

        /// <summary>
        /// Read tables, missing tables are absent from the result
        /// </summary>
        public override async ValueTask<IReadOnlyDictionary<String, DbTableInfo>> ReadAsync(DbSession s, String schema, IReadOnlyCollection<String> tables, bool stats, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(tables);
            var result = new Dictionary<String, DbTableInfo>(StringComparer.OrdinalIgnoreCase);
            if (tables.Count == 0)
                return result;
            var sch = SchemaOf(s, schema);
            var c = Con(s);
            if (!await AttachedAsync(c, sch, ct))
                return result;
            var want = new HashSet<String>(tables, StringComparer.OrdinalIgnoreCase);
            var objects = await RowsAsync(c, String.Concat("SELECT type, name, tbl_name, sql FROM ", Q(sch), ".sqlite_schema WHERE type IN ('table', 'index', 'view', 'trigger')"), ct);
            var sqlOf = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
            var triggers = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            var views = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in objects)
            {
                var type = Str(o[0]);
                if (type == "trigger")
                {
                    // (the triggers of the layer's full text indexes are part of the index)
                    if (!Str(o[1]).StartsWith(SqliteDialect.FullTextTable(Str(o[2]), ""), StringComparison.OrdinalIgnoreCase))
                        triggers.Add(Str(o[2]));
                    continue;
                }
                if (type == "view")
                    views.Add(Str(o[1]));
                sqlOf[String.Concat(type, ":", Str(o[1]))] = Str(o[3]);
            }
            foreach (var t in tables)
            {
                var isView = views.Contains(t);
                if (!isView && !sqlOf.TryGetValue("table:" + t, out _))
                    continue;
                var info = await ReadTableAsync(s, c, sch, t, isView, sqlOf, triggers.Contains(t), stats, ct);
                if (info != null)
                    result[t] = info;
            }
            return result;
        }

        static async ValueTask<bool> AttachedAsync(SQLiteConnection c, String schema, CancellationToken ct)
        {
            foreach (var r in await RowsAsync(c, "SELECT name FROM pragma_database_list", ct))
                if (String.Equals(Str(r[0]), schema, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        async ValueTask<DbTableInfo> ReadTableAsync(DbSession s, SQLiteConnection c, String schema, String table, bool isView, Dictionary<String, String> sqlOf, bool triggers, bool stats, CancellationToken ct)
        {
            var dialect = s.Dialect;
            sqlOf.TryGetValue("table:" + table, out var createSql);
            var defs = ColumnDefinitions(createSql);
            var autoIncrement = createSql != null && createSql.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase);
            var rows = await RowsAsync(c, String.Concat("SELECT cid, name, type, \"notnull\", dflt_value, pk, hidden FROM pragma_table_xinfo(", Lit(table), ", ", Lit(schema), ")"), ct);
            if (rows.Count == 0)
                return null;
            var pkCount = 0;
            foreach (var r in rows)
                if (Int(r[5]) > 0)
                    ++pkCount;
            var cols = new List<DbColumnInfo>();
            var key = new SortedList<long, String>();
            foreach (var r in rows)
            {
                var name = Str(r[1]);
                var raw = Str(r[2]) ?? "";
                defs.TryGetValue(name, out var def);
                var collation = Collation(def);
                var type = TypeOf(raw, collation);
                var pk = Int(r[5]);
                if (pk > 0)
                    key.Add(pk, name);
                var hidden = Int(r[6]);
                var identity = pk > 0 && pkCount == 1 && String.Equals(raw, "INTEGER", StringComparison.OrdinalIgnoreCase);
                cols.Add(new DbColumnInfo
                {
                    Name = name,
                    Ordinal = (int)Int(r[0]) + 1,
                    RawType = raw,
                    Type = identity ? new DbColumnType(DbTypeKind.Int64) : type,
                    // (a rowid primary key is never NULL)
                    Nullable = Int(r[3]) == 0 && !identity,
                    Identity = identity && autoIncrement,
                    PrimaryKey = pk > 0,
                    Default = Str(r[4]),
                    Computed = hidden == 2 || hidden == 3 ? Generated(def) : null,
                    CharSet = IsText(type.Kind) ? "UTF-8" : null,
                    Collation = collation ?? (IsText(type.Kind) ? "BINARY" : null),
                    ClrType = ClrOf(type),
                });
            }
            var indices = new List<DbIndexInfo>();
            if (key.Count > 0)
            {
                var kc = new List<DbIndexColumn>();
                foreach (var k in key.Values)
                    kc.Add(new DbIndexColumn(k, false, 0));
                indices.Add(new DbIndexInfo { Name = "PRIMARY", Columns = kc, Unique = true, Primary = true, Clustered = true });
            }
            foreach (var ix in await RowsAsync(c, String.Concat("SELECT name, \"unique\", origin, partial FROM pragma_index_list(", Lit(table), ", ", Lit(schema), ")"), ct))
            {
                var name = Str(ix[0]);
                if (Str(ix[2]) == "pk")
                    continue;
                var ixCols = new List<DbIndexColumn>();
                var expression = false;
                foreach (var x in await RowsAsync(c, String.Concat("SELECT seqno, cid, name, \"desc\", key FROM pragma_index_xinfo(", Lit(name), ", ", Lit(schema), ") ORDER BY seqno"), ct))
                {
                    if (Int(x[4]) == 0)
                        continue;
                    if (Int(x[1]) < 0)
                    {
                        expression = true;
                        continue;
                    }
                    ixCols.Add(new DbIndexColumn(Str(x[2]), Int(x[3]) != 0, 0));
                }
                sqlOf.TryGetValue("index:" + name, out var ixSql);
                indices.Add(new DbIndexInfo
                {
                    Name = LogicalIndexName(table, name),
                    Columns = expression ? Array.Empty<DbIndexColumn>() : ixCols,
                    Unique = Int(ix[1]) != 0,
                    Where = Int(ix[3]) != 0 ? PartialWhere(ixSql) : null,
                });
            }
            // full text indexes: the FTS5 tables "{table}_ft_{index}" over this table (SqliteDialect.FullText.cs)
            var ftPrefix = SqliteDialect.FullTextTable(table, "");
            foreach (var kv in sqlOf)
            {
                if (!kv.Key.StartsWith("table:", StringComparison.Ordinal))
                    continue;
                var name = kv.Key.Substring(6);
                if (!name.StartsWith(ftPrefix, StringComparison.OrdinalIgnoreCase) || FullTextColumns(kv.Value) is not { } ftCols)
                    continue;
                indices.Add(new DbIndexInfo { Name = name.Substring(ftPrefix.Length), Columns = ftCols, FullText = true });
            }
            DbTableStats st = null;
            if (stats && !isView)
            {
                var n = await RowsAsync(c, String.Concat("SELECT COUNT(*) FROM ", Q(schema), ".", Q(table)), ct);
                st = new DbTableStats { ApproxRows = n.Count > 0 ? Int(n[0][0]) : 0 };
            }
            return new DbTableInfo
            {
                Ref = DbTableRef.Create(dialect, schema, table),
                Kind = isView ? DbTableKind.View : DbTableKind.Table,
                Columns = cols,
                PrimaryKey = new List<String>(key.Values),
                Indices = indices,
                Options = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase),
                Stats = st,
                HasTriggers = triggers,
            };
        }

        /// <summary>
        /// The indexed columns of an FTS5 table (CREATE VIRTUAL TABLE ... USING fts5("a", "b", content='t', ...): the arguments without '='),
        /// null for any other table
        /// </summary>
        internal static List<DbIndexColumn> FullTextColumns(String sql)
        {
            if (sql == null || !sql.StartsWith("CREATE VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase))
                return null;
            var i = sql.IndexOf("fts5(", StringComparison.OrdinalIgnoreCase);
            if (i < 0)
                return null;
            var l = new List<DbIndexColumn>();
            foreach (var kv in ColumnDefinitions(String.Concat("x (", sql.Substring(i + 5))))
                if (kv.Value.IndexOf('=') < 0 && kv.Key.IndexOf('=') < 0)
                    l.Add(new DbIndexColumn(kv.Key, false, 0));
            return l;
        }

        /// <summary>
        /// The virtual tables of a schema and their shadow tables (FTS5 indexes: not tables of the application)
        /// </summary>
        static async ValueTask<HashSet<String>> VirtualAsync(SQLiteConnection c, String schema, CancellationToken ct)
        {
            var v = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in await RowsAsync(c, String.Concat("SELECT name FROM ", Q(schema), ".sqlite_schema WHERE type = 'table' AND sql LIKE 'CREATE VIRTUAL TABLE%'"), ct))
                v.Add(Str(r[0]));
            return v;
        }

        static bool IsVirtual(HashSet<String> virtuals, String name)
        {
            if (virtuals.Contains(name))
                return true;
            foreach (var v in virtuals)
                if (name.Length > v.Length && name.StartsWith(v, StringComparison.OrdinalIgnoreCase) && name[v.Length] == '_')
                    return true;
            return false;
        }

        /// <summary>
        /// The layer's index name of a physical one (SqliteDialect.PhysicalIndexName adds "table_")
        /// </summary>
        internal static String LogicalIndexName(String table, String name)
            => name.Length > table.Length + 1 && name.StartsWith(table, StringComparison.OrdinalIgnoreCase) && name[table.Length] == '_' && !name.Substring(table.Length + 1).Contains(table, StringComparison.OrdinalIgnoreCase)
                ? name.Substring(table.Length + 1) : name;

        static readonly Regex Where = new(@"\)\s*WHERE\s+(.*)$", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static String PartialWhere(String sql)
        {
            if (sql == null)
                return null;
            var m = Where.Match(sql);
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        static readonly Regex CollateRx = new(@"\bCOLLATE\s+(""[^""]+""|\w+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static String Collation(String def)
        {
            if (def == null)
                return null;
            var m = CollateRx.Match(def);
            return m.Success ? m.Groups[1].Value.Trim('"') : null;
        }

        static readonly Regex GeneratedRx = new(@"\bAS\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// The expression of a generated column definition (the text between the parentheses of AS (...))
        /// </summary>
        static String Generated(String def)
        {
            if (def == null)
                return "";
            var m = GeneratedRx.Match(def);
            if (!m.Success)
                return "";
            var start = m.Index + m.Length;
            var depth = 1;
            var quote = '\0';
            for (var i = start; i < def.Length; ++i)
            {
                var ch = def[i];
                if (quote != '\0')
                {
                    if (ch == quote)
                        quote = '\0';
                    continue;
                }
                if (ch == '\'' || ch == '"')
                    quote = ch;
                else if (ch == '(')
                    ++depth;
                else if (ch == ')' && --depth == 0)
                    return def.Substring(start, i - start).Trim();
            }
            return def.Substring(start).Trim();
        }

        /// <summary>
        /// The column definitions of a CREATE TABLE text by column name (the text after the name): top level commas inside the outer parentheses
        /// </summary>
        internal static Dictionary<String, String> ColumnDefinitions(String sql)
        {
            var d = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
            if (sql == null)
                return d;
            var open = sql.IndexOf('(');
            if (open < 0)
                return d;
            var parts = new List<String>();
            var depth = 0;
            var quote = '\0';
            var start = open + 1;
            for (var i = start; i < sql.Length; ++i)
            {
                var ch = sql[i];
                if (quote != '\0')
                {
                    if (ch == quote)
                        quote = '\0';
                    continue;
                }
                if (ch == '\'' || ch == '"' || ch == '`')
                    quote = ch;
                else if (ch == '[')
                    quote = ']';
                else if (ch == '(')
                    ++depth;
                else if (ch == ')')
                {
                    if (depth == 0)
                    {
                        parts.Add(sql.Substring(start, i - start));
                        break;
                    }
                    --depth;
                }
                else if (ch == ',' && depth == 0)
                {
                    parts.Add(sql.Substring(start, i - start));
                    start = i + 1;
                }
            }
            foreach (var p0 in parts)
            {
                var p = p0.Trim();
                if (p.Length == 0)
                    continue;
                String name;
                String rest;
                if (p[0] == '"' || p[0] == '`' || p[0] == '[')
                {
                    var close = p[0] == '[' ? ']' : p[0];
                    var sb = new System.Text.StringBuilder();
                    var i = 1;
                    for (; i < p.Length; ++i)
                    {
                        if (p[i] == close)
                        {
                            if (i + 1 < p.Length && p[i + 1] == close && close != ']')
                            {
                                sb.Append(close);
                                ++i;
                                continue;
                            }
                            break;
                        }
                        sb.Append(p[i]);
                    }
                    name = sb.ToString();
                    rest = i + 1 < p.Length ? p.Substring(i + 1) : "";
                }
                else
                {
                    var sp = 0;
                    while (sp < p.Length && !char.IsWhiteSpace(p[sp]))
                        ++sp;
                    name = p.Substring(0, sp);
                    rest = p.Substring(sp);
                    var upper = name.ToUpperInvariant();
                    if (upper is "PRIMARY" or "UNIQUE" or "CHECK" or "FOREIGN" or "CONSTRAINT")
                        continue;
                }
                d.TryAdd(name, rest);
            }
            return d;
        }

        static readonly Regex Sized = new(@"^([A-Z ]+?)\s*\(\s*(\d+)\s*(?:,\s*(\d+)\s*)?\)$", RegexOptions.CultureInvariant);

        /// <summary>
        /// A declared type as the layer's type (the names SqliteDialect.ColumnType writes; other names by SQLite's affinity rules)
        /// </summary>
        internal static DbColumnType TypeOf(String declared, String collation)
        {
            var t = (declared ?? "").Trim().ToUpperInvariant();
            var text = String.Equals(collation, SqliteFunctions.CaseInsensitive, StringComparison.OrdinalIgnoreCase) || String.Equals(collation, "NOCASE", StringComparison.OrdinalIgnoreCase)
                ? DbTextOptions.CaseInsensitive : DbTextOptions.None;
            int n = 0, m = 0;
            var baseName = t;
            var sm = Sized.Match(t);
            if (sm.Success)
            {
                baseName = sm.Groups[1].Value.Trim();
                n = int.Parse(sm.Groups[2].Value, CultureInfo.InvariantCulture);
                if (sm.Groups[3].Success)
                    m = int.Parse(sm.Groups[3].Value, CultureInfo.InvariantCulture);
            }
            switch (baseName)
            {
                case "BOOLEAN":
                case "BOOL":
                    return new DbColumnType(DbTypeKind.Bool);
                case "TINYINT":
                    return new DbColumnType(DbTypeKind.Int8);
                case "UNSIGNED TINYINT":
                    return new DbColumnType(DbTypeKind.UInt8);
                case "SMALLINT":
                    return new DbColumnType(DbTypeKind.Int16);
                case "UNSIGNED SMALLINT":
                    return new DbColumnType(DbTypeKind.UInt16);
                case "INT":
                case "MEDIUMINT":
                    return new DbColumnType(DbTypeKind.Int32);
                case "UNSIGNED INT":
                    return new DbColumnType(DbTypeKind.UInt32);
                case "BIGINT":
                case "INTEGER":
                    return new DbColumnType(DbTypeKind.Int64);
                case "DATETIME BIGINT":
                    return new DbColumnType(DbTypeKind.Int64, Custom: SqliteDialect.TicksDateTime);
                case "DATETIMEOFFSET BIGINT":
                    return new DbColumnType(DbTypeKind.Int64, Custom: SqliteDialect.TicksOffset);
                case "TIME BIGINT":
                    return new DbColumnType(DbTypeKind.Int64, Custom: SqliteDialect.TicksTime);
                case "UNSIGNED BIGINT":
                    return new DbColumnType(DbTypeKind.UInt64);
                case "FLOAT":
                    return new DbColumnType(DbTypeKind.Float32);
                case "DOUBLE":
                case "DOUBLE PRECISION":
                case "REAL":
                    return new DbColumnType(DbTypeKind.Float64);
                case "DECIMAL":
                case "NUMERIC":
                    return sm.Success ? new DbColumnType(DbTypeKind.Decimal, 0, (byte)n, (byte)m) : new DbColumnType(DbTypeKind.Decimal, 0, 19, 4);
                case "DECIMAL TEXT":
                    return new DbColumnType(DbTypeKind.Custom, Custom: SqliteDialect.DecimalText);
                case "VARCHAR":
                case "NVARCHAR":
                    return new DbColumnType(DbTypeKind.String, n == 0 ? int.MaxValue : n, Text: text);
                case "CHAR":
                case "NCHAR":
                    return new DbColumnType(DbTypeKind.FixedString, n == 0 ? 1 : n, Text: text);
                case "TEXT":
                case "CLOB":
                    return new DbColumnType(DbTypeKind.Text, Text: text);
                case "VARBINARY":
                    return new DbColumnType(DbTypeKind.Binary, n);
                case "BINARY":
                    return new DbColumnType(DbTypeKind.FixedBinary, n);
                case "BLOB":
                case "":
                    return new DbColumnType(DbTypeKind.Blob);
                case "GUID":
                case "UUID":
                    return new DbColumnType(DbTypeKind.Guid);
                case "DATE":
                    return new DbColumnType(DbTypeKind.Date);
                case "JSON TEXT":
                case "JSON":
                    return new DbColumnType(DbTypeKind.Json);
            }
            // SQLite's affinity rules for other names
            if (t.Contains("INT", StringComparison.Ordinal))
                return new DbColumnType(DbTypeKind.Int64);
            if (t.Contains("CHAR", StringComparison.Ordinal) || t.Contains("CLOB", StringComparison.Ordinal) || t.Contains("TEXT", StringComparison.Ordinal))
                return new DbColumnType(DbTypeKind.Text, Text: text);
            if (t.Contains("BLOB", StringComparison.Ordinal))
                return new DbColumnType(DbTypeKind.Blob);
            if (t.Contains("REAL", StringComparison.Ordinal) || t.Contains("FLOA", StringComparison.Ordinal) || t.Contains("DOUB", StringComparison.Ordinal))
                return new DbColumnType(DbTypeKind.Float64);
            return new DbColumnType(DbTypeKind.Custom, Custom: declared);
        }

        /// <summary>
        /// The natural CLR type of a column type (dynamic tables)
        /// </summary>
        internal static Type ClrOf(in DbColumnType t) => t.Kind switch
        {
            DbTypeKind.Bool => typeof(bool),
            DbTypeKind.Int8 => typeof(sbyte),
            DbTypeKind.UInt8 => typeof(byte),
            DbTypeKind.Int16 => typeof(short),
            DbTypeKind.UInt16 => typeof(ushort),
            DbTypeKind.Int32 => typeof(int),
            DbTypeKind.UInt32 => typeof(uint),
            DbTypeKind.Int64 => t.Custom switch
            {
                SqliteDialect.TicksDateTime => typeof(DateTime),
                SqliteDialect.TicksOffset => typeof(DateTimeOffset),
                SqliteDialect.TicksTime => typeof(TimeOnly),
                _ => typeof(long),
            },
            DbTypeKind.UInt64 => typeof(ulong),
            DbTypeKind.Float32 => typeof(float),
            DbTypeKind.Float64 => typeof(double),
            DbTypeKind.Decimal => typeof(decimal),
            DbTypeKind.String or DbTypeKind.FixedString or DbTypeKind.Text or DbTypeKind.Json => typeof(String),
            DbTypeKind.Guid => typeof(Guid),
            DbTypeKind.Date => typeof(DateOnly),
            DbTypeKind.Custom when t.Custom == SqliteDialect.DecimalText => typeof(decimal),
            _ => typeof(byte[]),
        };

        /// <summary>
        /// The tables (and views) of a schema (an attached database file), optionally filtered by a LIKE pattern; statistics: the row count
        /// </summary>
        public override async ValueTask<IReadOnlyList<DbTableSummary>> ListTablesAsync(DbSession s, String schema, String likePattern, bool stats, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            var sch = SchemaOf(s, schema);
            var c = Con(s);
            var list = new List<DbTableSummary>();
            if (!await AttachedAsync(c, sch, ct))
                return list;
            var sql = String.Concat("SELECT name, type FROM ", Q(sch), ".sqlite_schema WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\'",
                likePattern == null ? "" : String.Concat(" AND name LIKE ", Lit(likePattern), " ESCAPE '\\'"), " ORDER BY name");
            var virtuals = await VirtualAsync(c, sch, ct);
            foreach (var r in await RowsAsync(c, sql, ct))
            {
                var name = Str(r[0]);
                if (IsVirtual(virtuals, name))
                    continue;
                var view = Str(r[1]) == "view";
                DbTableStats st = null;
                if (stats && !view)
                {
                    var n = await RowsAsync(c, String.Concat("SELECT COUNT(*) FROM ", Q(sch), ".", Q(name)), ct);
                    st = new DbTableStats { ApproxRows = n.Count > 0 ? Int(n[0][0]) : 0 };
                }
                list.Add(new DbTableSummary { Ref = DbTableRef.Create(s.Dialect, sch, name), Kind = view ? DbTableKind.View : DbTableKind.Table, Engine = view ? null : "sqlite", Stats = st });
            }
            return list;
        }

        /// <summary>
        /// The attached schemas (database files); main and temp are system schemas
        /// </summary>
        public override async ValueTask<IReadOnlyList<DbSchemaSummary>> ListSchemasAsync(DbSession s, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(s);
            var list = new List<DbSchemaSummary>();
            foreach (var r in await RowsAsync(Con(s), "SELECT name FROM pragma_database_list", ct))
            {
                var name = Str(r[0]);
                list.Add(new DbSchemaSummary { Name = name, CharSet = "UTF-8", Collation = "BINARY", IsSystem = name is "main" or "temp" });
            }
            return list;
        }

        /// <summary>
        /// The same as the schemas (a SQLite database is a file, attached as a schema)
        /// </summary>
        public override async ValueTask<IReadOnlyList<String>> ListDatabasesAsync(DbSession s, CancellationToken ct)
        {
            var l = new List<String>();
            foreach (var x in await ListSchemasAsync(s, ct))
                if (!x.IsSystem)
                    l.Add(x.Name);
            return l;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the catalogs this reader queries
        /// </summary>
        public override String ToString() => "SQLite schema reader (sqlite_schema, pragma_table_xinfo, pragma_index_list / pragma_index_xinfo)";
#endif//DEBUG
    }
}
