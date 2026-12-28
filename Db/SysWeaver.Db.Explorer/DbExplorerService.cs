using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Data;
using SysWeaver.MicroService;

namespace SysWeaver.Db.Explorer
{
    /// <summary>
    /// Explore the databases of the running services (read only): every registered service that was created with a <see cref="DbParams"/>
    /// (see <see cref="ServiceInfo.CreateParams"/>) is a connection, the tables of every schema on its server can be listed and shown.
    /// The page is db/explorer.html.
    /// </summary>
    /// <remarks>
    /// The explorer opens its own <see cref="Database"/> per service (and per other schema that is shown) on first use, a copy of the params with <see cref="DbParams.ReadOnly"/> set:
    /// neither the layer nor the server accepts a write on it, and the connection pool of the service isn't used.
    /// </remarks>
    [IsMicroService]
    [WebApiUrl("DbExplorer")]
    [WebMenuEmbedded(null, "Admin/DbExplorer", "Database explorer", "db/explorer.html", "Show the tables and the data of the databases that the services use", "IconDb", 20, null, false, nameof(CanUse))]
    public sealed partial class DbExplorerService : IRunTimeWebApiAuth, IDisposable
    {
        /// <summary>
        /// Create the service
        /// </summary>
        /// <param name="manager">The service manager</param>
        /// <param name="p">Optional parameters, if null the defaults are used</param>
        public DbExplorerService(ServiceManager manager, DbExplorerParams p = null)
        {
            p = p ?? new DbExplorerParams();
            P = p;
            Manager = manager;
            MethodAuths = new Dictionary<String, String>(StringComparer.Ordinal)
            {
                ["*"] = p.Auth,
            };
            if (p.Auth == null)
                manager.AddMessage(LogPrefix + "No auth is required: everyone that can reach the server can read the databases of the services!", MessageLevels.Warning);
            manager.OnServiceRemoved += OnServiceRemoved;
        }

        const String LogPrefix = "[DbExplorer] ";

        /// <summary>
        /// The configured auth
        /// </summary>
        public override string ToString() => "Auth: " + (P.Auth ?? "anyone");

        readonly DbExplorerParams P;
        readonly ServiceManager Manager;

        /// <summary>
        /// Every api of the service uses the configured auth (<see cref="DbExplorerParams.Auth"/>).
        /// </summary>
        public IReadOnlyDictionary<String, String> MethodAuths { get; }

        /// <summary>
        /// Show the menu item only to users that may use the apis.
        /// </summary>
        Task<bool> CanUse(Authorization auth) => ((P.Auth == null) || ((auth != null) && auth.IsValid(P.Auth))) ? TaskExt.TrueTask : TaskExt.FalseTask;

        #region Connections

        /// <summary>
        /// The services with a database, with a unique id
        /// </summary>
        IEnumerable<(String Id, ServiceInfo Info, DbParams Params)> GetServices()
        {
            var ids = new HashSet<String>(StringComparer.Ordinal);
            foreach (var x in Manager.OrderedUniqueInfoInstances)
            {
                var info = x.Value;
                if (info.CreateParams is not DbParams p)
                    continue;
                //  (the id and the table name are separated by a '|' in the table request)
                var name = info.GetUniqueName().Replace('|', '_');
                var id = name;
                for (int i = 2; !ids.Add(id); ++i)
                    id = String.Concat(name, " #", i.ToString());
                yield return (id, info, p);
            }
        }

        static String SchemaOf(DbParams p) => String.IsNullOrEmpty(p.Schema) ? p.Database : p.Schema;

        /// <summary>
        /// The default port of a provider, 0 if it has none (or isn't known)
        /// </summary>
        static int DefaultPort(String provider) => provider?.ToLowerInvariant() switch
        {
            "mysql" or "mariadb" => 3306,
            "postgresql" => 5432,
            "mssql" => 1433,
            _ => 0,
        };

        /// <summary>
        /// The server of a connection: connections with the same id are to the same server (the different names of this computer are one).
        /// </summary>
        static (String Id, String Name) ServerOf(DbParams p)
        {
            var provider = String.Equals(p.Provider, "MariaDb", StringComparison.OrdinalIgnoreCase) ? "MySql" : p.Provider;
            var port = p.Port > 0 ? p.Port : DefaultPort(provider);
            var host = (p.Server ?? "").Trim();
            //  A file (SQLite)
            if (host.Length <= 0 && port <= 0 && !String.IsNullOrEmpty(p.Database))
                return (String.Concat(provider, " ", p.Database.Replace('|', '_')), System.IO.Path.GetFileName(p.Database));
            if (host.Length <= 0 || host == "." || host == "127.0.0.1" || host == "::1" || String.Equals(host, "(local)", StringComparison.OrdinalIgnoreCase))
                host = "localhost";
            host = host.ToLowerInvariant();
            var name = port > 0 ? String.Concat(host, ":", port.ToString()) : host;
            return (String.Concat(provider, " ", name.Replace('|', '_')), name);
        }

        /// <summary>
        /// The name of the schema of a connection within its server (PostgreSql, SQL Server: a schema is in a database)
        /// </summary>
        static String SchemaName(DbParams p)
        {
            var s = SchemaOf(p);
            return String.IsNullOrEmpty(p.Database) || p.Database == s ? s : String.Concat(p.Database, ".", s);
        }

        /// <summary>
        /// The database that a schema is in, "" if the server has no such level (MySql: a database is a schema)
        /// </summary>
        static String DatabaseOf(DbParams p) => DefaultPort(p.Provider) is 5432 or 1433 ? (String.IsNullOrEmpty(p.Database) ? p.Schema : p.Database) ?? "" : "";

        /// <summary>
        /// The database servers of the running services, with their connections and schemas, in the order the services were started.
        /// </summary>
        /// <returns>The servers</returns>
        [WebApi]
        public Task<DbExplorerServer[]> GetServers()
            => Task.WhenAll(GetServices().GroupBy(x => ServerOf(x.Params)).Select(g => GetServer(g.Key.Id, g.Key.Name, g.ToArray())).ToArray());

        async Task<DbExplorerServer> GetServer(String id, String name, (String Id, ServiceInfo Info, DbParams Params)[] services)
        {
            var used = services.GroupBy(x => SchemaName(x.Params) ?? "", StringComparer.Ordinal).ToArray();
            var schemaIds = used.ToDictionary(x => x.Key, x => x.First().Id, StringComparer.Ordinal);
            var schemas = used.Select(x => new DbExplorerSchema { Id = schemaIds[x.Key], Name = x.Key, Used = true }).ToList();
            var failed = false;
            foreach (var d in services.GroupBy(x => DatabaseOf(x.Params), StringComparer.Ordinal))
            {
                var first = d.First();
                try
                {
                    var db = await GetDatabase(first.Id).ConfigureAwait(false);
                    var all = await db.Catalog.ListSchemasAsync(true).ConfigureAwait(false);
                    var names = new HashSet<String>(all.Select(x => x.Name), StringComparer.Ordinal);
                    foreach (var x in all)
                    {
                        //  (the server can have the name of a used schema in another case, ex: MySql on Windows: "Chat" is "chat")
                        var u = d.Select(c => SchemaOf(c.Params) ?? "").Any(c => c == x.Name || (!names.Contains(c) && String.Equals(c, x.Name, StringComparison.OrdinalIgnoreCase)));
                        if (!u)
                            schemas.Add(new DbExplorerSchema
                            {
                                Id = String.Concat(first.Id, "/", Uri.EscapeDataString(x.Name)),
                                Name = d.Key.Length <= 0 || d.Key == x.Name ? x.Name : String.Concat(d.Key, ".", x.Name),
                                System = x.IsSystem,
                            });
                    }
                }
                catch (Exception ex)
                {
                    //  (the used schemas are still shown, with their own error)
                    failed = true;
                    Manager.AddMessage(LogPrefix + "Failed to read the schemas of " + name.ToQuoted(), ex, MessageLevels.Warning);
                }
            }
            return new DbExplorerServer
            {
                Id = id,
                Name = name,
                Provider = services[0].Params.Provider,
                Connections = services.Select(x =>
                {
                    var type = x.Info.Type;
                    var instance = x.Info.Name;
                    var schema = SchemaName(x.Params) ?? "";
                    return new DbExplorerConnection
                    {
                        Id = x.Id,
                        Name = String.IsNullOrEmpty(instance) ? type.Name : String.Concat(type.Name, " [", instance, "]"),
                        Service = type.FullName,
                        Provider = x.Params.Provider,
                        Schema = schema,
                        SchemaId = schemaIds[schema],
                    };
                }).ToArray(),
                Schemas = schemas.OrderBy(x => x.Used ? 0 : x.System ? 2 : 1).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
                SchemasFailed = failed,
            };
        }

        /// <summary>
        /// The database of the first connection to a server
        /// </summary>
        Task<Database> GetServerDatabase(String server)
        {
            var s = GetServices().FirstOrDefault(x => String.Equals(ServerOf(x.Params).Id, server, StringComparison.Ordinal));
            return s.Info == null ? throw new ArgumentException("Unknown server: " + server.ToQuoted(), nameof(server)) : GetDatabase(s.Id);
        }

        /// <summary>
        /// The open databases, key = the service instance, then the schema ("" = the schema that the service uses)
        /// </summary>
        readonly ConcurrentDictionary<Object, ConcurrentDictionary<String, Lazy<Database>>> Databases = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// A connection by its id, or the first part of the id of a schema that no connection uses (see <see cref="DbExplorerSchema.Id"/>).
        /// </summary>
        /// <param name="connection">The id</param>
        /// <returns>The service with its params (a copy with the other schema), Schema: the other schema, "" if it's the service's own</returns>
        (String Id, ServiceInfo Info, DbParams Params, String Schema) GetService(String connection)
        {
            connection = connection ?? "";
            var all = GetServices().ToArray();
            var s = all.FirstOrDefault(x => String.Equals(x.Id, connection, StringComparison.Ordinal));
            if (s.Info != null)
                return (s.Id, s.Info, s.Params, "");
            var i = connection.LastIndexOf('/');
            if (i > 0 && i < connection.Length - 1)
            {
                s = all.FirstOrDefault(x => String.Equals(x.Id, connection.Substring(0, i), StringComparison.Ordinal));
                if (s.Info != null)
                {
                    var p = s.Params.Copy();
                    var database = DatabaseOf(p);
                    if (database.Length > 0)
                        p.Database = database;
                    p.Schema = Uri.UnescapeDataString(connection.Substring(i + 1));
                    return (s.Id, s.Info, p, p.Schema);
                }
            }
            throw new ArgumentException("Unknown connection: " + connection.ToQuoted(), nameof(connection));
        }

        async Task<Database> GetDatabase(String connection)
        {
            var s = GetService(connection);
            if (s.Schema.Length > 0 && !(Databases.TryGetValue(s.Info.Instance, out var open) && open.ContainsKey(s.Schema)))
            {
                //  Only schemas that exist are opened
                var own = await GetDatabase(s.Id).ConfigureAwait(false);
                if (!(await own.Catalog.ListSchemasAsync(true).ConfigureAwait(false)).Any(x => String.Equals(x.Name, s.Schema, StringComparison.Ordinal)))
                    throw new ArgumentException("Unknown schema: " + s.Schema.ToQuoted(), nameof(connection));
            }
            var dbs = Databases.GetOrAdd(s.Info.Instance, _ => new ConcurrentDictionary<String, Lazy<Database>>(StringComparer.Ordinal));
            var l = dbs.GetOrAdd(s.Schema, _ => new Lazy<Database>(() =>
            {
                var p = s.Params.Copy();
                p.ReadOnly = true;
                p.AutoEnsure = false;
                p.PartitionDrops = false;
                p.MinPoolSize = 0;
                p.MaxPoolSize = Math.Max(1, P.MaxPoolSize);
                p.TimeoutSeconds = Math.Max(1, P.TimeoutSeconds);
                p.InitRetrySeconds = 5;
                p.ApplicationName = "DbExplorer";
                return Database.Start(p, Manager);
            }));
            try
            {
                var db = l.Value;
                await db.Ready.ConfigureAwait(false);
                return db;
            }
            catch
            {
                //  Try again on the next request
                if (dbs.TryRemove(new KeyValuePair<String, Lazy<Database>>(s.Schema, l)))
                    Close(l);
                throw;
            }
        }

        void Close(Lazy<Database> l)
        {
            if (!l.IsValueCreated)
                return;
            async Task Run()
            {
                try
                {
                    await l.Value.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Manager.AddMessage(LogPrefix + "Failed to close a database", ex, MessageLevels.Warning);
                }
            }
            _ = Run();
        }

        void OnServiceRemoved(Object instance, ServiceInfo info)
        {
            if (Databases.TryRemove(instance, out var dbs))
                foreach (var l in dbs.Values)
                    Close(l);
        }

        /// <summary>
        /// Close all databases
        /// </summary>
        public void Dispose()
        {
            Manager.OnServiceRemoved -= OnServiceRemoved;
            foreach (var x in Databases.Keys)
                OnServiceRemoved(x, null);
        }

        #endregion//Connections

        #region Tables

        /// <summary>
        /// The tables and views in a schema.
        /// </summary>
        /// <param name="connection">The id of the schema (or of a connection to it), see <see cref="GetServers"/></param>
        /// <returns>The tables, sorted by name</returns>
        [WebApi]
        public async Task<DbExplorerTable[]> GetTables(String connection)
        {
            //  (read with the connection of the service, so listing every schema doesn't open a database for each)
            var s = GetService(connection);
            var db = await GetDatabase(s.Id).ConfigureAwait(false);
            var tables = await db.Catalog.ListTablesAsync(schema: s.Schema, stats: true).ConfigureAwait(false);
            return tables.Select(x => new DbExplorerTable
            {
                Name = x.Name,
                Kind = x.Kind.ToString(),
                Comment = x.Comment,
                Rows = x.Kind == DbTableKind.View ? null : x.Stats?.ApproxRows,
            }).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        /// <summary>
        /// The rows of a table. Passwords are hidden unless they are stored as a SCRAM (or similar) verifier, see <see cref="DbExplorerPasswords"/>.
        /// </summary>
        /// <param name="r">The table request, Param is "connection id|table name"</param>
        /// <returns>The table data</returns>
        [WebApi]
        public async Task<TableData> TableRows(TableDataRequest r)
        {
            var param = r?.Param ?? "";
            var i = param.IndexOf('|');
            if (i < 0)
                throw new ArgumentException("Param must be \"connection id|table name\"", nameof(r));
            var name = param.Substring(i + 1);
            var db = await GetDatabase(param.Substring(0, i)).ConfigureAwait(false);
            //  (the name is only used to find the table in the catalog of the schema)
            var table = (name.Length <= 0 ? null : await db.DynTableAsync(name).ConfigureAwait(false)) ?? throw new ArgumentException("Unknown table: " + name.ToQuoted(), nameof(r));
            return await DbTableData.GetAsync(table, r, o =>
            {
                o.Title = table.Name;
                o.TimeoutSeconds = Math.Max(1, P.TimeoutSeconds);
                o.Protect(DbExplorerPasswords.Mask, DbExplorerPasswords.GetColumns(table.Name, table.Columns));
            }).ConfigureAwait(false);
        }

        #endregion//Tables
    }
}
