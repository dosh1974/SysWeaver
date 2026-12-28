using System;
using System.Collections.Generic;
using System.Threading;

namespace SysWeaver.Db
{
    /// <summary>
    /// Base class for database connection parameters (loaded from config, ex: MySqlDbParams).
    ///
    /// Credentials: User / Password / CredFile come from <see cref="CredentialParams"/>, config files should use CredFile (key files), never inline passwords.
    ///
    /// Machine wide overrides: "DbConfigs/{ParamType}_{server}_{port}.json" is applied on top (Config.ApplyConfig).
    /// </summary>
    /// <remarks>
    /// Lifetime: a plain settings object, mutable while you build or load it (config binding, object initializer) and FROZEN by
    /// <c>Database.Start</c>, which keeps a snapshot (the setters, <c>Converters.Add</c> and <c>Functions.Add</c> throw <see cref="DbUsageException"/>
    /// (<see cref="DbUsageRule.ParamsFrozen"/>) afterwards, so caches that depend
    /// on a setting can't go stale). Reading <c>db.Params</c> gives the frozen copy. One instance can start several Databases.
    /// Thread safe only after it is frozen. Relation: the typed subclasses (MySqlDbParams, PostgreSqlDbParams) add provider settings and set
    /// <see cref="Provider"/>; a config loaded DbParams carries the same settings in <see cref="ProviderOptions"/>. The repository configs are
    /// developer configs (development defaults); a deployment brings its own tuned and secured config, and credentials are never in a config
    /// (CredFile only).
    /// </remarks>
    public class DbParams : CredentialParams
    {
        /// <summary>
        /// The provider, by name: "MySql", "PostgreSql" (any registered provider, see DbProviders). Switching databases is a CONFIG change:
        /// code calls Database.Start(p) and never names a provider. Provider specific settings go in ProviderOptions (config) or in the typed
        /// params classes (MySqlDbParams / PostgreSqlDbParams set this automatically).
        /// </summary>
        public String Provider { get; set { CheckFrozen(); field = value; } }

        /// <summary>
        /// Provider specific settings by name, ex: { "AllowBulkLoad": "true", "TextCollation": "C" }. Unknown names for the active provider
        /// are a startup error (typos never silently ignored); names meant for OTHER providers are allowed only as "MySql:AllowBulkLoad".
        /// </summary>
        public Dictionary<String, String> ProviderOptions { get; set { CheckFrozen(); field = value; } }

        /// <summary>
        /// How raw SQL is allowed (portability guard), see DbRawSqlPolicy
        /// </summary>
        public DbRawSqlPolicy RawSql { get; set { CheckFrozen(); field = value; } } = DbRawSqlPolicy.Allow;

        /// <summary>
        /// Extra provider assemblies to load by path or name (default: SysWeaver.Db.*.dll next to the application), so code never references a provider
        /// </summary>
        public String[] ProviderAssemblies { get; set { CheckFrozen(); field = value; } }

        /// <summary>
        /// Sort order of case sensitive text in NEW columns, the same on every provider: CodePoint (default: MySql utf8mb4_0900_bin, PostgreSql
        /// COLLATE "C", SQL Server Latin1_General_100_BIN2_UTF8) so ORDER BY and keyset paging on strings agree; Database = the server's default
        /// collation (linguistic, differs per server).
        /// </summary>
        public DbTextOrder TextOrder { get; set { CheckFrozen(); field = value; } } = DbTextOrder.CodePoint;

        /// <summary>
        /// Server IP or DNS name, or a path to a file containing the address (first non comment line), $(Variables) are resolved (PathTemplate).
        /// </summary>
        public String Server { get; set { CheckFrozen(); field = value; } }

        /// <summary>
        /// Server port, 0 = the provider's default (MySql 3306, PostgreSql 5432).
        /// </summary>
        public int Port { get; set { CheckFrozen(); field = value; } }

        /// <summary>
        /// Default schema (MySql: database, PostgreSql: database AND schema unless <see cref="Database"/> is set). A config key ("Schema").
        /// </summary>
        public String Schema { get; set { CheckFrozen(); field = value; } }

        /// <summary>
        /// Database / catalog name where the server separates databases and schemas (PostgreSql, SQL Server: the initial catalog), if different
        /// from the schema. MySql ignores it (a MySql database IS the schema). A config key ("Database").
        /// </summary>
        public String Database { get; set { CheckFrozen(); field = value; } }

        /// <summary>
        /// Default command timeout in seconds (per command overrides are possible: TimeoutSeconds(int) on builders, DbRunOptions.TimeoutSeconds).
        /// Named TimeoutSeconds like every other timeout of the layer.
        /// </summary>
        public int TimeoutSeconds { get; set { CheckFrozen(); field = value; } } = 30;

        /// <summary>
        /// Seconds to retry connecting during init (waiting for the db service to start).
        /// </summary>
        public int InitRetrySeconds { get; set { CheckFrozen(); field = value; } } = 5 * 60;

        /// <summary>
        /// A read only Database: nothing can change data or schema, enforced twice:
        /// - by the layer: every write API (Insert / Update / Upsert / Delete / Truncate / bulk / prepared writes / raw ExecuteAsync / DDL) throws
        ///   DbStatementException(Kind = ReadOnly) before anything is sent; partition maintenance and the index tool are disabled,
        /// - by the server: sessions run read only (MySql SET SESSION TRANSACTION READ ONLY, PostgreSql default_transaction_read_only = on), so
        ///   even raw SQL through QueryAsync / ReaderAsync or session.Connection can't write. Point it at a replica / read only user for a third layer.
        /// Schema: ensure never creates or repairs anything and throws <see cref="DbSchemaException"/> when a bound type doesn't match its table: a missing table, a missing
        /// column, or a column whose type isn't value preserving for the member (Incompatible AND Lossy). Compatible differences (extra columns,
        /// wider types, indices, options) are fine: the code only reads what it maps.
        /// Per table alternative on a writable Database: DbTableRole.ReadOnly (same rules for that table).
        /// </summary>
        public bool ReadOnly { get; set { CheckFrozen(); field = value; } }


        #region Pool

        /// <summary>
        /// Connections the pool keeps open (0 = connections are opened on demand).
        /// </summary>
        public int MinPoolSize { get; set { CheckFrozen(); field = value; } } = 0;
        /// <summary>
        /// Max pooled connections = max concurrently open sessions. Size it for the parallel work of the process, not for the number of requests:
        /// sessions are short, and one open session = one connection.
        /// </summary>
        public int MaxPoolSize { get; set { CheckFrozen(); field = value; } } = 100;
        /// <summary>
        /// Max lifetime of a pooled connection in seconds (0 = forever), useful behind load balancers / proxies.
        /// </summary>
        public int ConnectionLifeTime { get; set { CheckFrozen(); field = value; } } = 0;

        #endregion//Pool

        #region Security

        /// <summary>
        /// Tls mode: "None" (default), "Preferred" (TLS when the server offers it), "Required", "VerifyCA", "VerifyFull".
        /// </summary>
        /// <remarks>
        /// Off by default: the servers run on the machine of the services or inside a closed LAN, and TLS costs 16 to 27 % of the latency of a read
        /// (measured on MySql). This one setting turns it on for every provider (code: <c>TlsMode = "Required"</c>, config: the same name). Nothing
        /// on the wire is protected without it: use "VerifyFull" (or at least "Required") as soon as a connection leaves the closed network.
        /// </remarks>
        public String TlsMode { get; set { CheckFrozen(); field = value; } } = "None";

        #endregion//Security

        #region Schema

        /// <summary>
        /// What EnsureAsync may change, see <see cref="DbSchemaPolicy"/>.
        /// Default: create missing schemas / tables, NEVER change an existing table (report differences, throw <see cref="DbSchemaException"/> on incompatibilities).
        /// Development configs can opt in to DbSchemaPolicy.Migrate (add columns / indices, widen ...), a startup warning is logged when
        /// a policy can alter existing tables.
        /// </summary>
        public DbSchemaPolicy SchemaPolicy { get; set { CheckFrozen(); field = value; } } = DbSchemaPolicy.Default;

        /// <summary>
        /// Create a missing table automatically before its first statement in this process (once per table, concurrent callers share the task),
        /// with <see cref="SchemaPolicy"/>. Makes "one table per type" zero code: no binding, no EnsureAsync call.
        /// ONLY the DEFAULT table of a type WITH [DbTable] is ever created implicitly: a type without the attribute (view types, DTOs) and an
        /// explicitly named binding (db.Table&lt;T&gt;("name"), x.From("name")) are never created by AutoEnsure (they need EnsureAsync or a
        /// DbTableSet), so a typo in a name can't create a table. Development configs keep it on, production configs usually turn it off.
        /// Off: missing tables are an error. A default table that is neither ensured nor auto creatable (a type without [DbTable]) throws
        /// <see cref="DbUsageException"/> (<see cref="DbUsageRule.TableNotEnsured"/>) on its first use: "Table DbX doesn't exist: call EnsureAsync&lt;DbX&gt;() or add [DbTable] (AutoEnsure only creates [DbTable] types)", never a
        /// raw server error. Either way every table is ADOPTED (catalog read, never a change) before its first statement.
        /// Cost: one catalog read per table per process (explicit EnsureAsync at startup batches many tables into one read and fails early).
        /// Raw SQL statements are never auto ensured (the layer doesn't know which tables they touch).
        /// </summary>
        public bool AutoEnsure { get; set { CheckFrozen(); field = value; } } = true;

        /// <summary>
        /// Db wide kill switch for partition retention. The ONE retention switch is the per table Keep (attribute or DbPartitioning): a table
        /// without Keep never loses a partition. true (default): maintenance drops the partitions older than Keep. false: nothing is dropped,
        /// maintenance logs what it WOULD drop (ex: a restored copy or a staging db that must keep all its data).
        /// </summary>
        public bool PartitionDrops { get; set { CheckFrozen(); field = value; } } = true;

        /// <summary>
        /// Max wait for a row lock in DML (MySql innodb_lock_wait_timeout, PostgreSql lock_timeout: which otherwise waits forever).
        /// A timeout is DbErrorKind.LockTimeout (retried by RunAsync). DDL always uses a few seconds.
        /// </summary>
        public int LockWaitSeconds { get; set { CheckFrozen(); field = value; } } = 30;

        /// <summary>
        /// Shown in pg_stat_activity / MySql connection attributes (default: the process name)
        /// </summary>
        public String ApplicationName { get; set { CheckFrozen(); field = value; } }

        /// <summary>
        /// Naming convention for tables and columns derived from code names (default AsIs: exactly the code names, on all providers).
        /// </summary>
        public DbNaming? Naming { get; set { CheckFrozen(); field = value; } }

        #endregion//Schema

        #region Diagnostics

        /// <summary>
        /// Log every statement at this level (values shown as ? unless LogValues), null = don't log statements.
        /// </summary>
        public MessageLevels? LogStatements { get; set { CheckFrozen(); field = value; } }

        /// <summary>
        /// Statements slower than this are logged as warnings (values shown as ? unless LogValues, elapsed time and caller), 0 = off.
        /// </summary>
        public int SlowStatementMs { get; set { CheckFrozen(); field = value; } } = 5000;

        /// <summary>
        /// Keep the last N statements (with timing, rows, caller and errors) in a ring buffer exposed by the debug api, 0 = off.
        /// </summary>
        public int RecentStatements { get; set { CheckFrozen(); field = value; } } = 256;

        /// <summary>
        /// Prefix statements with a comment: Id (default) "/* Select:s.Users:3F2A9C01 */" (cached, free, groups well in performance_schema /
        /// pg_stat_statements), Caller adds the call site, "/* Select:s.Users:3F2A9C01 UserService.cs:120 */" (one variant of the statement per call
        /// site, each its own prepared statement), None. Raw SQL is sent as written in every mode.
        /// Shows up in SHOW PROCESSLIST, pg_stat_activity, slow query logs.
        /// </summary>
        public DbTagMode TagStatements { get; set { CheckFrozen(); field = value; } } = DbTagMode.Id;

        /// <summary>
        /// Include parameter values in logs, exceptions and recent statements. Default false: every value is shown as ? (production logs never
        /// carry data); tests / development configs turn it on. Sensitive values are masked even when on (see SensitiveColumns / [DbSensitive]).
        /// </summary>
        public bool LogValues { get; set { CheckFrozen(); field = value; } }

        /// <summary>
        /// Column names (EXACT names, compared ordinal ignore case, no patterns) whose values are masked in all debug output and never served by
        /// the dynamic TableData path, in addition to members marked [DbSensitive]. Masking is never guessed from name patterns: a pattern like
        /// *Hash* both misses real secrets and hides harmless columns. Default: none.
        /// </summary>
        public String[] SensitiveColumns { get; set { CheckFrozen(); field = value; } } = [];

        /// <summary>
        /// The clock: EVERY clock read of the layer goes through it (retry back off, timeouts measured by the layer, recent statement times,
        /// init retries, partition maintenance, ensure caching). Tests pass a fake TimeProvider. Not a config key (an object, set in code).
        /// </summary>
        [ConfigIgnore]
        public TimeProvider Time { get; set { CheckFrozen(); field = value; } } = TimeProvider.System;

        /// <summary>
        /// Value converters of this Database (strongly typed ids, JSON columns, enums as strings ...), see DbConverterList
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public DbConverterList Converters => TheConverters;

        DbConverterList TheConverters = new();

        /// <summary>
        /// Custom SQL functions usable in typed expressions through Sql.Call, see DbFunctionDef. The frozen copy a Database keeps has its own
        /// list (changes to the original list after Start have no effect on that Database).
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public List<DbFunctionDef> Functions => TheFunctions;

        List<DbFunctionDef> TheFunctions = new();

        /// <summary>
        /// The classes with extern mappings ([DbFunction("name")] methods of existing server functions, see _docs/10_Functions.md): Start
        /// checks every mapping for the active provider against the server's catalog (the function exists, the number of arguments, the
        /// required extension) and fails naming the function. A query using a mapping of a class that isn't listed is a translation error.
        /// Inline [DbFunction]s need no registration. The frozen copy a Database keeps has its own list.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public List<Type> FunctionTypes => TheFunctionTypes;

        List<Type> TheFunctionTypes = new();

        /// <summary>
        /// Stored routines owned by code (see DbRoutine), known from the start: Database.Routines starts with them, and Start's check of
        /// the extern mappings (FunctionTypes) accepts a mapping of one of them that doesn't exist yet (EnsureAsync creates it). Routines
        /// added to Database.Routines later are ensured too, but a mapping of them fails Start while they don't exist.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public List<DbRoutine> Routines => TheRoutines;

        List<DbRoutine> TheRoutines = new();

        #endregion//Diagnostics

        /// <summary>
        /// True once the params are frozen (the snapshot Database.Start keeps): every setter throws
        /// </summary>
        internal bool IsFrozen => Frozen;

        bool Frozen;

        /// <summary>
        /// For setters (also of derived params classes): throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.ParamsFrozen"/>) once the
        /// params are frozen
        /// </summary>
        protected void CheckFrozen()
        {
            if (Frozen)
                throw new DbUsageException("The params of a started Database are frozen: change them before Database.Start (a Database keeps a snapshot)", DbUsageRule.ParamsFrozen);
        }

        /// <summary>
        /// A frozen snapshot of these params (same runtime type, own converter / function lists). The original stays mutable.
        /// </summary>
        internal DbParams Freeze()
        {
            if (Frozen)
                return this;
            var c = (DbParams)MemberwiseClone();
            var conv = new DbConverterList();
            foreach (var x in TheConverters)
                conv.AddUnchecked(x);
            conv.Frozen = true;
            c.TheConverters = conv;
            c.TheFunctions = new List<DbFunctionDef>(TheFunctions);
            c.TheFunctionTypes = new List<Type>(TheFunctionTypes);
            c.TheRoutines = new List<DbRoutine>(TheRoutines);
            c.Frozen = true;
            return c;
        }

        /// <summary>
        /// A copy of these params that can be changed (same runtime type, own converter / function lists), also of the frozen params of a started
        /// Database: to start another Database on the same server with other settings (ex: <see cref="ReadOnly"/>).
        /// </summary>
        /// <returns>The copy, not frozen</returns>
        public DbParams Copy()
        {
            var c = (DbParams)MemberwiseClone();
            c.Frozen = false;
            if (ProviderOptions != null)
                c.ProviderOptions = new Dictionary<String, String>(ProviderOptions, ProviderOptions.Comparer);
            c.TheConverters = new DbConverterList();
            foreach (var x in TheConverters)
                c.TheConverters.AddUnchecked(x);
            c.TheFunctions = new List<DbFunctionDef>(TheFunctions);
            c.TheFunctionTypes = new List<Type>(TheFunctionTypes);
            c.TheRoutines = new List<DbRoutine>(TheRoutines);
            return c;
        }

        /// <summary>
        /// Credential masked description, safe for logging: server, port, schema, user, never the password.
        /// The connection string is built by the provider (DbProvider.BuildConnectionString), so a config loaded DbParams works for every provider.
        /// The credentials file is named, never read (the password can't leak, and ToText never fails on a missing file).
        /// </summary>
        public virtual String ToText()
        {
            var cred = String.IsNullOrEmpty(CredFile) ? (String.IsNullOrEmpty(User) ? "" : String.Concat(", user ", User)) : String.Concat(", credentials file ", System.IO.Path.GetFileName(CredFile));
            var db = String.IsNullOrEmpty(Database) || String.Equals(Database, Schema, StringComparison.Ordinal) ? "" : String.Concat(" (database ", Database, ")");
            return String.Concat(Provider ?? "(no provider)", "@", Server ?? "local", Port > 0 ? ":" + Port.ToString(System.Globalization.CultureInfo.InvariantCulture) : "", "/", Schema ?? Database ?? "", db, cred, ReadOnly ? ", read only" : "");
        }

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToText()
        /// </summary>
        public override String ToString() => ToText();
#endif//DEBUG
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// How statements are tagged with their origin in the SQL text (visible in processlist / pg_stat_activity / slow logs).
    /// </summary>
    public enum DbTagMode
    {
        /// <summary>
        /// No tag (golden SQL tests use this).
        /// </summary>
        None,
        /// <summary>
        /// A statement id comment ("/* Select:s.Users:3F2A9C01 */"): cached, free, groups well in performance_schema / pg_stat_statements. The default.
        /// </summary>
        Id,
        /// <summary>
        /// The id plus the call site ("/* Select:s.Users:3F2A9C01 UserService.cs:120 */"): most helpful in server side traces and process lists.
        /// The statement has one variant per call site (cached, sharing the id and the statistics), each its own prepared statement on the server.
        /// </summary>
        Caller,
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// Raw SQL and portability. Typed APIs are portable by contract (golden tests per provider); raw SQL is only as portable as its text.
    /// </summary>
    public enum DbRawSqlPolicy
    {
        /// <summary>
        /// Raw SQL allowed; every raw call site is listed in db.Diagnostics.RawSqlCallSites (the inventory to check before switching providers)
        /// </summary>
        Allow,
        /// <summary>
        /// Single text raw SQL logs a warning once per call site; per provider variants (DbProviderSql) are fine
        /// </summary>
        Warn,
        /// <summary>
        /// Only per provider variants are allowed: single text raw SQL throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.RawSqlNotAllowed"/>)
        /// and a raw statement without a variant for the ACTIVE provider throws <see cref="DbUsageException"/>
        /// (<see cref="DbUsageRule.MissingProviderVariant"/>), both before anything is sent. A portable code base sets this.
        /// </summary>
        PerProviderOnly,
    }

    /// <summary>
    /// Registered providers. A provider package registers itself when loaded ([module initializer]); Database.Start(p) picks p.Provider.
    /// <code>
    /// // config: { "Provider": "PostgreSql", "Server": "db1", "Schema": "Shop", "CredFile": "$(KeyFolder)/ShopDb.txt" }
    /// var db = Database.Start(Config.Get&lt;DbParams&gt;("ShopDb"));     // no provider type in code
    /// </code>
    /// </summary>
    /// <remarks>
    /// Provider packages are found without code references: assemblies named SysWeaver.Db.*.dll in the application folder are loaded at Start
    /// when p.Provider isn't registered yet (DbParams.ProviderAssemblies adds other folders / names). Process wide and thread safe.
    /// </remarks>
    public static class DbProviders
    {
        /// <summary>
        /// Register a provider factory under a name (the value of <c>DbParams.Provider</c>). Called by provider packages themselves; application
        /// code only needs it for a custom provider. Registering a name twice replaces the factory.
        /// </summary>
        /// <param name="name">The provider name, ex: "MySql"</param>
        /// <param name="factory">Creates a new, not yet initialized provider (a provider constructor opens nothing)</param>
        public static void Register(String name, Func<DbProvider> factory)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            ArgumentNullException.ThrowIfNull(factory);
            Factories[name] = factory;
        }

        /// <summary>
        /// The names of the registered providers (what <c>Database.Start</c> lists when a name is unknown). The provider packages next to the
        /// application are loaded first (once per process), so the built in providers are always listed.
        /// </summary>
        public static IReadOnlyCollection<String> Names
        {
            get
            {
                ScanApplicationFolder();
                var l = new List<String>(Factories.Keys);
                l.Sort(StringComparer.OrdinalIgnoreCase);
                return l;
            }
        }

        static readonly System.Collections.Concurrent.ConcurrentDictionary<String, Func<DbProvider>> Factories = new(StringComparer.OrdinalIgnoreCase);
        static int Scanned;

        /// <summary>
        /// Create a new (not initialized) provider for the params: p.Provider, loading provider packages by name when it isn't registered yet
        /// </summary>
        internal static DbProvider Create(DbParams p)
        {
            var name = p.Provider;
            if (String.IsNullOrEmpty(name))
                throw new DbUsageException(String.Concat("DbParams.Provider is not set: registered providers are ", String.Join(", ", Names)), DbUsageRule.UnknownProvider);
            if (!Factories.TryGetValue(name, out var f))
            {
                LoadAssemblies(p.ProviderAssemblies);
                ScanApplicationFolder();
                if (!Factories.TryGetValue(name, out f))
                    throw new DbUsageException(String.Concat("Unknown provider \"", name, "\": registered providers are ", String.Join(", ", Names)), DbUsageRule.UnknownProvider);
            }
            return f() ?? throw new DbUsageException(String.Concat("The factory of provider \"", name, "\" returned null"), DbUsageRule.UnknownProvider);
        }

        static void ScanApplicationFolder()
        {
            if (Interlocked.Exchange(ref Scanned, 1) != 0)
                return;
            String[] files;
            try
            {
                files = System.IO.Directory.GetFiles(AppContext.BaseDirectory, "SysWeaver.Db.*.dll");
            }
            catch (Exception)
            {
                return;
            }
            foreach (var f in files)
                Load(f);
        }

        static void LoadAssemblies(String[] names)
        {
            if (names == null)
                return;
            foreach (var n in names)
                if (!String.IsNullOrEmpty(n))
                    Load(n);
        }

        static readonly String Self = typeof(DbProvider).Assembly.GetName().Name;

        static void Load(String pathOrName)
        {
            try
            {
                System.Reflection.Assembly a;
                if (pathOrName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || pathOrName.IndexOfAny(['/', '\\']) >= 0)
                {
                    var full = System.IO.Path.GetFullPath(pathOrName, AppContext.BaseDirectory);
                    if (!System.IO.File.Exists(full))
                        return;
                    var an = System.Reflection.AssemblyName.GetAssemblyName(full);
                    if (String.Equals(an.Name, Self, StringComparison.OrdinalIgnoreCase))
                        return;
                    a = System.Reflection.Assembly.Load(an);
                }
                else
                    a = System.Reflection.Assembly.Load(pathOrName);
                // module initializers register their providers; providers without one are registered by type
                System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(a.ManifestModule.ModuleHandle);
                Type[] types;
                try
                {
                    types = a.GetExportedTypes();
                }
                catch (System.Reflection.ReflectionTypeLoadException e)
                {
                    types = e.Types;
                }
                foreach (var t in types)
                {
                    if (t == null || t.IsAbstract || !t.IsSubclassOf(typeof(DbProvider)))
                        continue;
                    var c = t.GetConstructor(Type.EmptyTypes);
                    if (c == null)
                        continue;
                    var p = (DbProvider)c.Invoke(null);
                    var name = p.Name;
                    if (!String.IsNullOrEmpty(name))
                        Factories.TryAdd(name, () => (DbProvider)Activator.CreateInstance(t));
                }
            }
            catch (Exception)
            {
                // not a loadable provider package: ignored (an unknown provider name still throws, listing what is registered)
            }
        }
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// The sort order of case sensitive text in new columns (see <see cref="DbParams.TextOrder"/>).
    /// </summary>
    public enum DbTextOrder
    {
        /// <summary>
        /// Unicode code point order on every provider (binary collations): ORDER BY and keyset paging agree everywhere. The default.
        /// </summary>
        CodePoint,
        /// <summary>
        /// The server's default linguistic collation (differs per server and version).
        /// </summary>
        Database,
    }
}
