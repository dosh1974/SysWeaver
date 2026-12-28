using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.MicroService;

namespace SysWeaver.Db.Explorer
{
    //  The info, statistics and create code of a connection / table
    public sealed partial class DbExplorerService
    {
        #region Apis

        /// <summary>
        /// The code that creates a table (or view), with its triggers.
        /// </summary>
        /// <param name="param">"connection id|table name"</param>
        /// <returns>The code</returns>
        [WebApi]
        public async Task<DbExplorerCreate> GetTableCreate(String param)
        {
            var (_, db, name) = await GetTableTarget(param).ConfigureAwait(false);
            var info = await GetTableInfoAsync(db, name).ConfigureAwait(false);
            await using var s = await db.OpenAsync().ConfigureAwait(false);
            String sql = null;
            try
            {
                sql = await ServerCreate(db, s, info).ConfigureAwait(false);
            }
            catch (DbException)
            {
                //  (no right to see it: made from the catalog instead)
            }
            if (!String.IsNullOrWhiteSpace(sql))
                return new DbExplorerCreate { Sql = sql };
            return new DbExplorerCreate { Sql = info.ToCreateSql(), Generated = true };
        }

        /// <summary>
        /// Everything known about a table: the columns, indexes, keys, partitions, options ...
        /// </summary>
        /// <param name="param">"connection id|table name"</param>
        /// <returns>The sections of the page</returns>
        [WebApi]
        public async Task<DbExplorerSection[]> GetTableInfo(String param)
        {
            var (_, db, name) = await GetTableTarget(param).ConfigureAwait(false);
            var t = await GetTableInfoAsync(db, name).ConfigureAwait(false);
            var b = new Builder();
            //  (a view has no rows or sizes of its own)
            var st = t.Kind == DbTableKind.View ? null : t.Stats;
            b.Facts("Table",
                Fact("Name", t.Ref.Name), Fact("Schema", db.Schema), Fact("Kind", t.Kind.ToString()), Fact("Comment", t.Comment),
                Fact("Rows (estimate)", st?.ApproxRows), Fact("Data size", st?.DataBytes, Bytes), Fact("Index size", st?.IndexBytes, Bytes),
                Fact("Total size", st == null ? null : st.DataBytes + st.IndexBytes, Bytes),
                Fact("Columns", t.Columns?.Count), Fact("Indexes", t.Indices?.Count), Fact("Partitions", t.Partitioning?.Partitions?.Count),
                Fact("Primary key", t.PrimaryKey == null || t.PrimaryKey.Count <= 0 ? null : String.Join(", ", t.PrimaryKey)),
                Fact("Has triggers", t.HasTriggers), Fact("Created", t.Created), Fact("Last change", st?.Updated));
            b.Table("Columns", (t.Columns ?? []).Select(x => new
            {
                Position = x.Ordinal, x.Name, Type = x.RawType, x.Nullable, x.PrimaryKey, AutoIncrement = x.Identity, x.Default, x.Computed,
                CharacterSet = x.CharSet, x.Collation, CodeType = x.ClrType?.Name, x.Comment,
            }));
            b.Table("Indexes", (t.Indices ?? []).Select(x => new
            {
                x.Name,
                Columns = String.Join(", ", (x.Columns ?? []).Select(c => String.Concat(c.Column, c.PrefixLength > 0 ? "(" + c.PrefixLength + ")" : "", c.Descending ? " DESC" : ""))),
                x.Primary, x.Unique, x.FullText, x.Clustered, x.Method, Condition = x.Where,
            }));
            await RunQueries(b, db, DbExplorerQueries.Get(db).TableInfo, t.Ref.Name).ConfigureAwait(false);
            var p = t.Partitioning;
            if (p?.Partitions != null && p.Partitions.Count > 0)
            {
                b.Facts("Partitioning", Fact("Kind", p.Kind.ToString()), Fact("Expression", p.Expression), Fact("Partitions", p.Partitions.Count));
                b.Table("Partitions", p.Partitions.Select(x => new { x.Name, x.Bound, Overflow = x.IsOverflow, Rows = x.ApproxRows, DataSize = x.DataBytes, x.Location }), ("DataSize", Bytes));
            }
            if (t.Options != null)
                b.Table("Options", t.Options.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => new { Name = x.Key, x.Value }));
            return b.ToArray();
        }

        /// <summary>
        /// Statistics of a table: storage, the use of the table and its indexes, the statements that use it.
        /// </summary>
        /// <param name="param">"connection id|table name"</param>
        /// <returns>The sections of the page</returns>
        [WebApi]
        public async Task<DbExplorerSection[]> GetTableStats(String param)
        {
            var (connection, db, name) = await GetTableTarget(param).ConfigureAwait(false);
            var t = await GetTableInfoAsync(db, name).ConfigureAwait(false);
            var b = new Builder();
            await RunQueries(b, db, DbExplorerQueries.Get(db).TableStats, t.Ref.Name).ConfigureAwait(false);
            Statements(b, LayerDatabases(connection).SelectMany(x => x.Diagnostics.Statements)
                .Where(x => x.Table != null && String.Equals(x.Table.Name, t.Ref.Name, StringComparison.OrdinalIgnoreCase)));
            return b.ToArray();
        }

        /// <summary>
        /// Everything known about a server: the version, the schemas, engines, rights, variables ... Read with the first connection to it.
        /// </summary>
        /// <param name="server">The id of the server, see <see cref="GetServers"/></param>
        /// <returns>The sections of the page</returns>
        [WebApi]
        public async Task<DbExplorerSection[]> GetServerInfo(String server)
        {
            var db = await GetServerDatabase(server).ConfigureAwait(false);
            var sv = db.Server;
            var b = new Builder();
            b.Facts("Database server", Fact("Product", sv.Product), Fact("Flavor", sv.Flavor.ToString()), Fact("Version", sv.VersionText), Fact("Character set", sv.CharSet), Fact("Collation", sv.Collation));
            await RunQueries(b, db, DbExplorerQueries.Get(db).ServerInfo, null).ConfigureAwait(false);
            b.Table("Features", typeof(DbCapabilities).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(x => x.GetIndexParameters().Length <= 0)
                .Select(x => new { Name = x.Name.RemoveCamelCase(), Value = Convert.ToString(x.GetValue(sv.Capabilities), CultureInfo.InvariantCulture) }));
            return b.ToArray();
        }

        /// <summary>
        /// Statistics of a server: an overview, sessions, waits, memory, counters ... Read with the first connection to it.
        /// </summary>
        /// <param name="server">The id of the server, see <see cref="GetServers"/></param>
        /// <returns>The sections of the page</returns>
        [WebApi]
        public async Task<DbExplorerSection[]> GetServerStats(String server)
        {
            var db = await GetServerDatabase(server).ConfigureAwait(false);
            var b = new Builder();
            await RunQueries(b, db, DbExplorerQueries.Get(db).ServerStats, null).ConfigureAwait(false);
            MySqlOverview(b);
            return b.ToArray();
        }

        /// <summary>
        /// Everything known about a connection: its settings (never secrets) and the statements of this application on its schema.
        /// </summary>
        /// <param name="connection">The id of the connection, see <see cref="GetServers"/></param>
        /// <returns>The sections of the page</returns>
        [WebApi]
        public DbExplorerSection[] GetConnectionInfo(String connection)
        {
            var (_, info, p, _) = GetService(connection);
            var b = new Builder();
            //  (never the password or the provider options, they can have secrets)
            b.Facts("Connection",
                Fact("Service", info.Type.FullName), Fact("Service name", info.Name), Fact("Provider", p.Provider), Fact("Server", ServerOf(p).Name), Fact("Schema", SchemaOf(p)), Fact("Database", p.Database),
                Fact("User", p.User), Fact("TLS", p.TlsMode), Fact("Pool size", p.MinPoolSize + " - " + p.MaxPoolSize), Fact("Timeout", p.TimeoutSeconds, "Number;0;{0} s"),
                Fact("Lock wait", p.LockWaitSeconds, "Number;0;{0} s"), Fact("Read only", p.ReadOnly), Fact("Text order", p.TextOrder.ToString()));
            var dbs = LayerDatabases(connection);
            //  (the statements have a table of their own)
            b.Facts("Database layer of this application", dbs.SelectMany(x => Stats.SafeGetStats(x.GetStats)).Where(x => !x.Name.StartsWith("Statement ", StringComparison.Ordinal))
                .GroupBy(x => x.Name).Select(x => Fact(x.Key, x.First().Value)).ToArray());
            Statements(b, dbs.SelectMany(x => x.Diagnostics.Statements));
            return b.ToArray();
        }

        /// <summary>
        /// Everything known about a schema: its size, tables, foreign keys, triggers, routines ...
        /// </summary>
        /// <param name="schema">The id of the schema, see <see cref="GetServers"/></param>
        /// <returns>The sections of the page</returns>
        [WebApi]
        public async Task<DbExplorerSection[]> GetSchemaInfo(String schema)
        {
            var db = await GetDatabase(schema).ConfigureAwait(false);
            var b = new Builder();
            var tables = await db.Catalog.ListTablesAsync(stats: true).ConfigureAwait(false);
            var s = (await db.Catalog.ListSchemasAsync(true).ConfigureAwait(false)).FirstOrDefault(x => String.Equals(x.Name, db.Schema, StringComparison.OrdinalIgnoreCase));
            static long Size(DbTableSummary x) => (x.Stats?.DataBytes ?? 0) + (x.Stats?.IndexBytes ?? 0);
            b.Facts("Schema",
                Fact("Name", db.Schema), Fact("Character set", s?.CharSet), Fact("Collation", s?.Collation),
                Fact("Tables", tables.Count(x => x.Kind != DbTableKind.View)), Fact("Views", tables.Count(x => x.Kind == DbTableKind.View)),
                Fact("Rows (estimate)", tables.Sum(x => x.Stats?.ApproxRows ?? 0)), Fact("Data size", tables.Sum(x => x.Stats?.DataBytes ?? 0), Bytes),
                Fact("Index size", tables.Sum(x => x.Stats?.IndexBytes ?? 0), Bytes), Fact("Total size", tables.Sum(Size), Bytes));
            b.Table("Tables", tables.OrderByDescending(Size).Select(x => new
            {
                x.Name, Kind = x.Kind.ToString(), x.Engine, Rows = x.Stats?.ApproxRows ?? 0, DataSize = x.Stats?.DataBytes ?? 0, IndexSize = x.Stats?.IndexBytes ?? 0,
                TotalSize = Size(x), x.Partitions, LastChange = x.Stats?.Updated, x.Comment,
            }), ("DataSize", Bytes), ("IndexSize", Bytes), ("TotalSize", Bytes)).ViewOf("Name");
            await RunQueries(b, db, DbExplorerQueries.Get(db).SchemaInfo, null).ConfigureAwait(false);
            return b.ToArray();
        }

        /// <summary>
        /// Statistics of a schema: the slowest statements and the use of its tables and indexes.
        /// </summary>
        /// <param name="schema">The id of the schema, see <see cref="GetServers"/></param>
        /// <returns>The sections of the page</returns>
        [WebApi]
        public async Task<DbExplorerSection[]> GetSchemaStats(String schema)
        {
            var db = await GetDatabase(schema).ConfigureAwait(false);
            var b = new Builder();
            await RunQueries(b, db, DbExplorerQueries.Get(db).SchemaStats, null).ConfigureAwait(false);
            return b.ToArray();
        }

        #endregion//Apis

        #region Sources

        async Task<(String Connection, Database Db, String Table)> GetTableTarget(String param)
        {
            param = param ?? "";
            var i = param.IndexOf('|');
            if (i < 0)
                throw new ArgumentException("Param must be \"connection id|table name\"", nameof(param));
            var connection = param.Substring(0, i);
            return (connection, await GetDatabase(connection).ConfigureAwait(false), param.Substring(i + 1));
        }

        /// <summary>
        /// The table from the catalog of the schema (the name of a request is only used to find it).
        /// </summary>
        static async Task<DbTableInfo> GetTableInfoAsync(Database db, String name)
            => (name.Length <= 0 ? null : await db.Catalog.GetTableAsync(name, stats: true).ConfigureAwait(false)) ?? throw new ArgumentException("Unknown table: " + name.ToQuoted(), "param");

        /// <summary>
        /// The databases that this process has open on the same schema as a connection (not the explorer's own).
        /// </summary>
        Database[] LayerDatabases(String connection)
        {
            var p = GetService(connection).Params;
            var own = new HashSet<Database>(Databases.Values.SelectMany(x => x.Values).Where(x => x.IsValueCreated).Select(x => x.Value), ReferenceEqualityComparer.Instance);
            const StringComparison c = StringComparison.OrdinalIgnoreCase;
            return Database.Running.Where(x =>
            {
                var o = x.Params;
                return !own.Contains(x) && String.Equals(o.Provider, p.Provider, c) && String.Equals(o.Server, p.Server, c) && o.Port == p.Port
                    && String.Equals(o.Database, p.Database, c) && String.Equals(SchemaOf(o), SchemaOf(p), c);
            }).ToArray();
        }

        static void Statements(Builder b, IEnumerable<DbStatementStats> statements)
            => b.Table("Application statements", statements.OrderByDescending(x => x.TotalMs).Take(500).Select(x => new
            {
                Table = x.Table?.Name, Statement = x.Sql, x.Count, x.Errors, x.Rows, TotalTime = x.TotalMs, AverageTime = x.AvgMs, LongestTime = x.MaxMs,
                Callers = String.Join(", ", x.Callers.Select(ShortCaller)),
            }), ("TotalTime", "Number;1;{0} ms"), ("AverageTime", "Number;2;{0} ms"), ("LongestTime", "Number;1;{0} ms"))
                .ViewOf("Table", "Run by this application on the schema, from all its services, since it started.");

        /// <summary>
        /// "D:\folder\File.cs:12" as "File.cs:12"
        /// </summary>
        static String ShortCaller(String s) => s == null ? "" : s.Substring(s.LastIndexOfAny(['\\', '/']) + 1);

        /// <summary>
        /// The server's own create text, null if the provider has none.
        /// </summary>
        async Task<String> ServerCreate(Database db, DbSession s, DbTableInfo t)
        {
            var name = t.Ref.Name;
            switch (db.Server.Flavor)
            {
                case DbServerFlavor.MySql:
                case DbServerFlavor.MySqlCompatible:
                case DbServerFlavor.MariaDb:
                    {
                        //  Columns: Table, Create Table (a view: View, Create View, ...)
                        var r = await Read(s, "SHOW CREATE TABLE " + t.Ref.Quoted, null, null).ConfigureAwait(false);
                        var sb = new StringBuilder(Convert.ToString(r.Rows[0][1])).Append(';');
                        if (t.HasTriggers)
                        {
                            var triggers = await Read(s, "SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE EVENT_OBJECT_SCHEMA = @schema AND EVENT_OBJECT_TABLE = @table ORDER BY ACTION_ORDER", db.Schema, name).ConfigureAwait(false);
                            foreach (var x in triggers.Rows)
                            {
                                //  Columns: Trigger, sql_mode, SQL Original Statement, ...
                                var c = await Read(s, String.Concat("SHOW CREATE TRIGGER `", Convert.ToString(x[0]).Replace("`", "``"), "`"), null, null).ConfigureAwait(false);
                                sb.Append("\n\n").Append(c.Rows[0][2]).Append(';');
                            }
                        }
                        return sb.ToString();
                    }
                case DbServerFlavor.PostgreSql:
                case DbServerFlavor.PostgreSqlCompatible:
                    {
                        if (t.Kind != DbTableKind.View && t.Kind != DbTableKind.MaterializedView)
                            return null;
                        var r = await Read(s, "SELECT pg_get_viewdef(c.oid, true) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relname = @table", db.Schema, name).ConfigureAwait(false);
                        return r.Rows.Length <= 0 ? null : String.Concat(t.Kind == DbTableKind.View ? "CREATE VIEW " : "CREATE MATERIALIZED VIEW ", t.Ref.Quoted, " AS\n", Convert.ToString(r.Rows[0][0]));
                    }
            }
            switch (db.Provider.Name)
            {
                case "Sqlite":
                    {
                        var r = await Read(s, "SELECT sql FROM sqlite_master WHERE tbl_name = @table AND sql IS NOT NULL ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'view' THEN 0 WHEN 'index' THEN 1 ELSE 2 END, name", null, name).ConfigureAwait(false);
                        return String.Join("\n\n", r.Rows.Select(x => x[0] + ";"));
                    }
                case "MsSql":
                    {
                        if (t.Kind != DbTableKind.View)
                            return null;
                        var r = await Read(s, "SELECT OBJECT_DEFINITION(OBJECT_ID(QUOTENAME(@schema) + '.' + QUOTENAME(@table)))", db.Schema, name).ConfigureAwait(false);
                        return Convert.ToString(r.Rows[0][0]);
                    }
            }
            return null;
        }

        #endregion//Sources

        #region Queries

        const String Bytes = "ByteSize";

        /// <summary>
        /// Run queries, one section each. A query that fails is listed in the last section, the others still show.
        /// </summary>
        async Task RunQueries(Builder b, Database db, DbExplorerQueries.Query[] queries, String table)
        {
            if (queries.Length <= 0)
                return;
            await using var s = await db.OpenAsync().ConfigureAwait(false);
            foreach (var q in queries)
            {
                try
                {
                    var r = await Read(s, q.Sql, db.Schema, table, MaxText).ConfigureAwait(false);
                    if (r.Rows.Length <= 0)
                        continue;
                    if (q.Facts)
                        b.Add(new DbExplorerSection
                        {
                            Title = q.Title,
                            Text = q.Text,
                            Facts = r.Cols.Select((c, i) => new DbExplorerFact { Name = c.Title, Value = r.Rows[0][i], Type = c.Type, Format = c.Format }).Where(x => x.Value != null).ToArray(),
                        });
                    else
                        b.Add(new DbExplorerSection { Title = q.Title, Text = q.Text, Cols = r.Cols, Rows = r.Rows, View = q.View, ViewSchema = q.ViewSchema });
                }
                catch (DbException ex)
                {
                    b.Failed.Add([q.Title, ex.Message]);
                }
            }
        }

        /// <summary>
        /// Run a query (a text of this service, the schema and the table are parameters) and read all rows.
        /// </summary>
        async Task<(DbExplorerColumn[] Cols, Object[][] Rows)> Read(DbSession s, String sql, String schema, String table, int maxText = int.MaxValue)
        {
            await using var cmd = s.Connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = Math.Max(1, P.TimeoutSeconds);
            void Param(String name, String value)
            {
                if (value == null || !sql.Contains(name, StringComparison.Ordinal))
                    return;
                var p = cmd.CreateParameter();
                p.ParameterName = name;
                p.Value = value;
                cmd.Parameters.Add(p);
            }
            Param("@schema", schema);
            Param("@table", table);
            await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            var n = r.FieldCount;
            var cols = new DbExplorerColumn[n];
            for (int i = 0; i < n; ++i)
            {
                var name = r.GetName(i);
                var f = name.IndexOf('#');
                var title = f < 0 ? name : name.Substring(0, f);
                cols[i] = new DbExplorerColumn
                {
                    Name = title,
                    Title = title.Replace('_', ' '),
                    Format = f < 0 ? null : name.Substring(f + 1),
                    Type = TypeOf(r.GetFieldType(i)).FullName,
                };
            }
            var rows = new List<Object[]>();
            while (await r.ReadAsync().ConfigureAwait(false))
            {
                var row = new Object[n];
                for (int i = 0; i < n; ++i)
                    row[i] = Value(r.GetValue(i), maxText);
                //  (a list of names and values, ex: the server variables)
                if (n >= 2 && row[0] is String key && row[1] is String v && IsSecret(key, v))
                    row[1] = "***";
                rows.Add(row);
            }
            return (cols, rows.ToArray());
        }

        static bool IsSecret(String name, String value)
        {
            //  (a switch or a counter that has "password" in its name)
            if (value.Length <= 0 || value == "ON" || value == "OFF" || Int64.TryParse(value, out _))
                return false;
            const StringComparison c = StringComparison.OrdinalIgnoreCase;
            return name.EndsWith("password", c) || name.EndsWith("secret", c) || name.Contains("conninfo", c) || name.Contains("passphrase", c);
        }

        static bool IsPlain(Type t)
            => t == typeof(DateTime) || t == typeof(TimeSpan) || t == typeof(Decimal) || (t.IsPrimitive && t != typeof(char) && t != typeof(IntPtr) && t != typeof(UIntPtr));

        /// <summary>
        /// The type of the values that <see cref="Value"/> makes of a type
        /// </summary>
        static Type TypeOf(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            return IsPlain(t) ? t : t == typeof(DateTimeOffset) ? typeof(DateTime) : typeof(String);
        }

        /// <summary>
        /// The longest text of a cell
        /// </summary>
        const int MaxText = 8000;

        static Object Value(Object v, int maxText = MaxText)
        {
            switch (v)
            {
                case null:
                case DBNull:
                    return null;
                //  (the sessions of the layer use UTC)
                case DateTime d:
                    return d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : d;
                case DateTimeOffset o:
                    return o.UtcDateTime;
                case Byte[] b:
                    v = Encoding.UTF8.GetString(b);
                    break;
            }
            if (IsPlain(v.GetType()))
                return v;
            var s = Convert.ToString(v, CultureInfo.InvariantCulture);
            return s.Length > maxText ? s.Substring(0, maxText) + "..." : s;
        }

        /// <summary>
        /// A summary of the counters of a MySql server, first on the page (nothing for other servers).
        /// </summary>
        static void MySqlOverview(Builder b)
        {
            var counters = b.Get("Counters");
            if (counters == null)
                return;
            var v = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in counters.Rows)
                v[Convert.ToString(x[0])] = Convert.ToString(x[1]);
            double? Num(String n) => v.TryGetValue(n, out var t) && Double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
            long? Int(String n) => (long?)Num(n);
            static double? Pct(double? part, double? all) => all > 0 ? 100.0 * part / all : null;
            var up = Num("Uptime");
            const String pct = "Number;2;{0} %";
            b.Insert(0, new DbExplorerSection
            {
                Title = "Overview",
                Text = "The whole server, since it started.",
                Facts = new[]
                {
                    Fact("Started", up == null ? null : DateTime.UtcNow.AddSeconds(-up.Value)),
                    Fact("Connections now", Int("Threads_connected")), Fact("Working now", Int("Threads_running")), Fact("Most connections", Int("Max_used_connections")),
                    Fact("Failed connections", Int("Aborted_connects")), Fact("Lost connections", Int("Aborted_clients")),
                    Fact("Statements", Int("Questions")), Fact("Statements per second", up > 0 ? Num("Questions") / up : null, "Number;1;{0} /s"), Fact("Slow statements", Int("Slow_queries")),
                    Fact("Selects", Int("Com_select")), Fact("Inserts", Int("Com_insert")), Fact("Updates", Int("Com_update")), Fact("Deletes", Int("Com_delete")),
                    Fact("Received", Int("Bytes_received"), Bytes), Fact("Sent", Int("Bytes_sent"), Bytes),
                    Fact("Buffer pool hits", Pct(Num("Innodb_buffer_pool_read_requests") - Num("Innodb_buffer_pool_reads"), Num("Innodb_buffer_pool_read_requests")), pct),
                    Fact("Buffer pool used", Pct(Num("Innodb_buffer_pool_pages_total") - Num("Innodb_buffer_pool_pages_free"), Num("Innodb_buffer_pool_pages_total")), pct),
                    Fact("Buffer pool data", Int("Innodb_buffer_pool_bytes_data"), Bytes),
                    Fact("Temporary tables on disk", Pct(Num("Created_tmp_disk_tables"), Num("Created_tmp_tables")), pct),
                    Fact("Joins without index", Int("Select_full_join")), Fact("Table scans", Int("Select_scan")),
                    Fact("Row lock waits", Int("Innodb_row_lock_waits")), Fact("Average row lock wait", Num("Innodb_row_lock_time_avg"), "Number;0;{0} ms"), Fact("Deadlocks", Int("Innodb_deadlocks")),
                    Fact("Read from disk", Int("Innodb_data_read"), Bytes), Fact("Written to disk", Int("Innodb_data_written"), Bytes), Fact("Open tables", Int("Open_tables")),
                }.Where(x => x.Value != null).ToArray(),
            });
        }

        static DbExplorerFact Fact(String name, Object value, String format = null)
        {
            value = value is String { Length: 0 } ? null : Value(value);
            return new DbExplorerFact { Name = name, Value = value, Type = TypeOf(value?.GetType() ?? typeof(String)).FullName, Format = format };
        }

        /// <summary>
        /// Collects the sections of a page.
        /// </summary>
        sealed class Builder
        {
            readonly List<DbExplorerSection> Sections = new List<DbExplorerSection>();

            /// <summary>
            /// Title and reason of the queries that failed
            /// </summary>
            public readonly List<Object[]> Failed = new List<Object[]>();

            public void Add(DbExplorerSection s) => Sections.Add(s);

            public void Insert(int index, DbExplorerSection s) => Sections.Insert(index, s);

            public DbExplorerSection Get(String title) => Sections.FirstOrDefault(x => x.Title == title);

            /// <summary>
            /// Add facts (the ones without a value are left out).
            /// </summary>
            public void Facts(String title, params DbExplorerFact[] facts)
            {
                facts = facts.Where(x => x.Value != null).ToArray();
                if (facts.Length > 0)
                    Sections.Add(new DbExplorerSection { Title = title, Facts = facts });
            }

            /// <summary>
            /// Add a table with the properties of T as columns (nothing without rows; columns without any value are left out).
            /// </summary>
            /// <returns>This, call <see cref="ViewOf"/> directly after</returns>
            public Builder Table<T>(String title, IEnumerable<T> items, params (String Name, String Format)[] formats)
            {
                var props = typeof(T).GetProperties();
                var rows = items.Select(x => props.Select(p => Value(p.GetValue(x))).ToArray()).ToArray();
                Last = null;
                if (rows.Length <= 0)
                    return this;
                var used = Enumerable.Range(0, props.Length).Where(i => rows.Any(r => r[i] is String s ? s.Length > 0 : r[i] != null)).ToArray();
                Sections.Add(Last = new DbExplorerSection
                {
                    Title = title,
                    Cols = used.Select(i => new DbExplorerColumn
                    {
                        Name = props[i].Name,
                        Title = props[i].Name.RemoveCamelCase(),
                        Type = TypeOf(props[i].PropertyType).FullName,
                        Format = formats.FirstOrDefault(f => f.Name == props[i].Name).Format,
                    }).ToArray(),
                    Rows = rows.Select(r => used.Select(i => r[i]).ToArray()).ToArray(),
                });
                return this;
            }

            DbExplorerSection Last;

            /// <summary>
            /// The rows of the table that was just added go to a table of the schema.
            /// </summary>
            /// <param name="column">The column with the name of the table</param>
            /// <param name="text">Explaining text</param>
            public void ViewOf(String column, String text = null)
            {
                if (Last == null)
                    return;
                Last.Text = text;
                Last.View = Last.Cols.Any(x => x.Name == column) ? column : null;
            }

            public DbExplorerSection[] ToArray()
            {
                if (Failed.Count > 0)
                    Sections.Add(new DbExplorerSection
                    {
                        Title = "Not available",
                        Text = "The server refused these, often because the user of the connection lacks the right.",
                        Cols =
                        [
                            new DbExplorerColumn { Name = "Part", Title = "Part", Type = "System.String" },
                            new DbExplorerColumn { Name = "Reason", Title = "Reason", Type = "System.String" },
                        ],
                        Rows = Failed.ToArray(),
                    });
                return Sections.ToArray();
            }
        }

        #endregion//Queries
    }
}
