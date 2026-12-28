using System;
using System.Collections.Generic;
using System.Data;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Compression;

namespace SysWeaver.Db
{
    /// <summary>
    /// The entry point: one instance per (server, database / schema).
    ///
    /// Lifecycle:
    /// <code>
    /// var db = Database.Start(p, msg);                                  // p from config (Provider: "MySql" ...), returns immediately, init (connect with retry, create schema, read server info) runs in the background
    /// Users = db.Table&lt;DbUser&gt;("Users");                     // binding a table is cheap and synchronous (no db access)
    /// await db.EnsureAsync(Users, Tokens, Passwords);           // optional: create missing, check existing (never alters existing tables by default)
    /// await using var s = await db.OpenAsync();                // waits for init, then opens a pooled connection
    /// </code>
    /// Or with default tables (table name = [DbTable] or the type name) and AutoEnsure, no table code at all:
    /// <code>
    /// var db = Database.Start(p, msg);
    /// await using var s = await db.OpenAsync();
    /// var user = await s.FirstOrDefaultAsync&lt;DbUser&gt;(x => x.UserName == name);   // first use ensures the "Users" table of [DbTable("Users")] DbUser (once per process)
    /// </code>
    /// Every operation awaits <see cref="Ready"/> first, so starting init in a constructor and querying right away is safe by construction
    /// (queries never race init).
    /// </summary>
    /// <remarks>
    /// Lifetime: create ONE per (server, database / schema) at service start with <c>Database.Start</c> and keep it for the life of the process
    /// (it owns the connection pool, the statement cache, the adoption state of every table and the diagnostics); <c>await db.DisposeAsync()</c> at
    /// shutdown closes the pool. Tests create one per test with <c>DbFake.Start</c>.
    /// Thread safety: fully thread safe, it is the shared object of the library. Everything it hands out is either immutable and shareable
    /// (<see cref="DbTable{T}"/>) or single owner (<see cref="DbSession"/>).
    /// Relation: it owns a <see cref="DbProvider"/> (server side), hands out <see cref="DbTable{T}"/> bindings, opens <see cref="DbSession"/>s,
    /// runs transactions (<c>RunAsync</c>) and exposes <c>Catalog</c>, <c>Partitions</c>, <c>Indices</c> and <c>Diagnostics</c>. The parameters
    /// (<see cref="DbParams"/>) are frozen by Start.
    /// </remarks>
    public sealed partial class Database : IDbSqlContext, IAsyncDisposable, IHaveStats, IPerfMonitored
    {
        /// <summary>
        /// Create a db and start initializing it in the background.
        /// </summary>
        /// <param name="provider">The provider (MySqlDbProvider, PostgreSqlDbProvider)</param>
        /// <param name="p">Parameters, null = defaults of the provider's params type</param>
        /// <param name="msg">Optional message host for logging</param>
        /// <remarks>The params are FROZEN by Start (a snapshot: setters, Converters.Add and Functions.Add throw DbUsageException(ParamsFrozen) afterwards), so caches that
        /// depend on them can't go stale. Statement caches, interned table definitions and adoption state are per Database: a MySql and a
        /// PostgreSql Database in one process never share anything.</remarks>
        /// <remarks>Explicit provider instance: for tests (DbFake) and custom / unregistered providers. Application code uses Start(p).</remarks>
        public static Database Start(DbProvider provider, DbParams p, IMessageHost msg = null) => StartCore(provider, p, msg);

        /// <summary>
        /// Start with the provider named by p.Provider (or implied by a typed params class): the provider lives in config, not in code, so
        /// switching MySql -> PostgreSql is a config change. Unknown / unregistered provider names throw
        /// <see cref="DbUsageException"/> (<see cref="DbUsageRule.UnknownProvider"/>), listing the registered ones.
        /// </summary>
        public static Database Start(DbParams p, IMessageHost msg = null)
        {
            ArgumentNullException.ThrowIfNull(p);
            return StartCore(DbProviders.Create(p), p, msg);
        }

        /// <summary>
        /// Completes when the db is initialized, faults if init failed (after InitRetrySeconds; the failure is logged once, never unobserved).
        /// Init then keeps retrying in the background (back off up to a minute): operations fail fast with the init error meanwhile, and work
        /// again as soon as a retry succeeds (Ready is then a new, completed task). No process restart needed after a db outage at startup.
        /// </summary>
        public Task Ready => TheReady;

        /// <summary>
        /// The provider this db was started with
        /// </summary>
        public DbProvider Provider => TheProvider;
        /// <summary>
        /// SQL generation for this db (the provider's dialect for the server's capability profile, the declared default profile before init)
        /// </summary>
        public DbDialect Dialect => TheProvider.Dialect ?? TheDialect;
        Database IDbSqlContext.Db => this;
        /// <summary>
        /// The frozen parameters this db was started with
        /// </summary>
        public DbParams Params => TheParams;

        /// <summary>
        /// The databases of this process that are started and not disposed (for diagnostics, ex: the statements of a schema). Weak: being listed
        /// doesn't keep a database alive.
        /// </summary>
        public static IReadOnlyCollection<Database> Running
        {
            get
            {
                var l = new List<Database>();
                foreach (var x in RunningDbs)
                    l.Add(x.Key);
                return l;
            }
        }

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Database, Object> RunningDbs = new();

        /// <summary>
        /// The default schema
        /// </summary>
        public String Schema => TheSchema;

        /// <summary>
        /// Log prefix, ex: "[MySql@db1:3306/Chat] "
        /// </summary>
        public String LogPrefix => TheLogPrefix;

        #region Tables

        /// <summary>
        /// Bind a table of type T, no db access.
        /// The same (T, schema, name) always returns the same instance. Binding again with options that produce a different definition throws
        /// <see cref="DbDefinitionException"/> (use DbTable.With(...) for variants), so a table can't silently get two definitions. An invalid
        /// row type / definition throws <see cref="DbDefinitionException"/> here, at bind.
        ///
        /// The default table of a type: db.Table&lt;DbUser&gt;() = the table named by [DbTable("Users")] on the type, or the type name ("DbUser").
        /// Session operations without a table argument use it: s.FirstOrDefaultAsync&lt;DbUser&gt;(x => x.Id == id).
        /// No binding code is needed for "one table per type", and no explicit ensure either when <see cref="DbParams.AutoEnsure"/> is on AND the
        /// type has [DbTable] (AutoEnsure never creates a table for a type without it, nor for a binding with an explicit name: those need EnsureAsync).
        /// A default table that is not ensured and not auto creatable throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.TableNotEnsured"/>)
        /// on its first use: "Table DbX doesn't exist: call EnsureAsync&lt;DbX&gt;()
        /// or add [DbTable] (AutoEnsure only creates [DbTable] types)", never a raw server error.
        /// </summary>
        /// <typeparam name="T">The row type</typeparam>
        /// <param name="name">Table name (used as is, no naming translation). Validated as an identifier, null / empty / invalid throws <see cref="DbDefinitionException"/>.</param>
        /// <param name="options">Per table options (partitioning, provider options, data directories, external / read only role), overrides attributes.</param>
        /// <param name="schema">Schema, null = the default schema of this db</param>
        /// <remarks>Thread safe: one lazily built binding per (T, schema, name), concurrent first calls build it once. A later call with options
        /// giving a different definition throws <see cref="DbDefinitionException"/>, naming both call sites (no silent "first wins"). Bindings made here are kept for the
        /// Database's lifetime; x.From("name") strings go through a separate bounded LRU (user named tables can't grow memory forever).</remarks>
        public DbTable<T> Table<T>(String name, Action<DbTableOptions> options = null, String schema = null) => BindTable<T>(name, options, schema, false);

        /// <summary>
        /// The default table of T ([DbTable] name or the type name). Table&lt;T&gt;(name) with a null / empty name throws <see cref="DbDefinitionException"/> (so "Room_" + null can never
        /// silently land in the default table).
        /// </summary>
        public DbTable<T> Table<T>() => DefaultTable<T>();

        /// <summary>
        /// A family of tables of the same type with computed names, ex: "Transactions_Base_2026_11", "Room_{name}", "SwarmTickets_{instance}".
        /// Tables are bound (and optionally created) on first use, existing members can be listed from the catalog.
        /// </summary>
        public DbTableSet<TKey, T> TableSet<TKey, T>(Func<TKey, String> nameOf, Action<DbTableOptions> options = null, String schema = null) => TableSetCore<TKey, T>(nameOf, options, schema);

        /// <summary>
        /// All tables bound so far (for the debug api / bulk validation)
        /// </summary>
        public IReadOnlyCollection<DbTable> BoundTables => BoundList();

        #endregion//Tables

        #region Sessions

        /// <summary>
        /// Open a session (a pooled connection), waits for <see cref="Ready"/>.
        /// </summary>
        /// <remarks>Sessions are pooled per Database (no allocation per open); the connection comes from the connector's pool without a reset
        /// (see DbProvider.CleanUpAsync). Table state (ensured, adopted) is a version int read, no catalog access on this path.</remarks>
        public ValueTask<DbSession> OpenAsync(CancellationToken ct = default) => OpenCore(ct);

        /// <summary>
        /// Run some work in a transaction: await db.RunAsync(DbTxMode.Locked, async s => { ... });
        /// Commits when the work returns (whatever it returns), rolls back on an exception or after s.Abort(), and RETRIES automatically on errors
        /// where the server has ROLLED BACK the transaction (deadlock, lock wait timeout, serialization failure: DbErrorKind.IsRetryable()).
        /// Never on a lost connection: after COMMIT was sent the outcome is unknown and a retry could apply twice.
        /// Each attempt is a fresh transaction: OnCommitted / OnRolledBack registrations of a failed attempt are discarded.
        /// The work delegate must be safe to re-run (no side effects outside the db, or idempotent ones: side effects go in OnCommitted).
        /// Every shape exists with the same parameters (mode, [state,] work, options = null, ct): no result, a result, with a state argument.
        /// The mode is always an argument (there are no mode-less overloads and DbRunOptions has no mode or transaction switch: one visible
        /// place). DbTxMode.Default (READ COMMITTED) is the everyday mode.
        /// </summary>
        public ValueTask RunAsync(DbTxMode mode, Func<DbSession, ValueTask> work, DbRunOptions options = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(work);
            return RunCoreAsync(mode, work, static (s, w) => w(s), options, ct);
        }

        /// <summary>
        /// Run work that returns a result in a transaction (see the void form for commit / rollback / retry semantics)
        /// </summary>
        public ValueTask<TResult> RunAsync<TResult>(DbTxMode mode, Func<DbSession, ValueTask<TResult>> work, DbRunOptions options = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(work);
            return RunCoreAsync(mode, work, static (s, w) => w(s), options, ct);
        }

        /// <summary>
        /// Without a closure: db.RunAsync(DbTxMode.Default, order, static async (s, o) => { ... })
        /// </summary>
        public ValueTask RunAsync<TState>(DbTxMode mode, TState state, Func<DbSession, TState, ValueTask> work, DbRunOptions options = null, CancellationToken ct = default)
            => RunCoreAsync(mode, state, work, options, ct);

        /// <summary>
        /// Without a closure, with a result: var id = await db.RunAsync(DbTxMode.Default, order, static async (s, o) => await s.InsertAsync(o))
        /// </summary>
        public ValueTask<TResult> RunAsync<TState, TResult>(DbTxMode mode, TState state, Func<DbSession, TState, ValueTask<TResult>> work, DbRunOptions options = null, CancellationToken ct = default) => RunCoreAsync(mode, state, work, options, ct);

        // Retry semantics (all overloads): before a retry the WHOLE transaction is rolled back explicitly (MySql rolls back only the failed
        // statement on a lock wait timeout, PostgreSql aborts the transaction: the explicit rollback makes both the same), then the work runs
        // again from the start on a fresh transaction after DbRunOptions.RetryDelayMs (doubling, jitter; 0 = no delay, for tests). The options
        // (DbRunOptions) are only for tuning retries / timeouts.

        #endregion//Sessions

        #region Schema

        /// <summary>
        /// Create missing tables and check existing ones against the code.
        /// With the default policy an EXISTING table is never changed (see <see cref="DbSchemaPolicy"/>): only catalog reads, safe on 15 TB tables.
        /// All tables are checked with a single catalog read (~4 queries for all tables, not ~6 round trips per table),
        /// important for databases with hundreds of tables.
        /// Ensuring a table also "adopts" it: the binding learns the actual column types (CHAR(36) vs BINARY(16) guids, int widths, text vs enum)
        /// and statements read / write them correctly (see 03_Schema.md, "Mapping onto existing tables").
        /// Uses its own session (never inside a caller's transaction: MySql DDL commits implicitly).
        /// Idempotent and cached per (table, policy): a table already ensured with that policy by this process is not read again (use
        /// <see cref="ValidateAsync"/> to re-read). A DryRun never marks a table ensured. DDL runs with policy.DdlTimeoutSeconds.
        /// The policy, when given, is always the FIRST argument (null = DbParams.SchemaPolicy).
        /// </summary>
        public ValueTask<DbSchemaReport> EnsureAsync(params DbTable[] tables) => EnsureCoreAsync(null, tables, false, default);

        /// <summary>
        /// Ensure tables with an explicit policy (null = DbParams.SchemaPolicy)
        /// </summary>
        public ValueTask<DbSchemaReport> EnsureAsync(DbSchemaPolicy policy, params DbTable[] tables) => EnsureCoreAsync(policy, tables, false, default);

        /// <summary>
        /// Ensure a collection of tables (ex: a List&lt;DbTable&lt;T&gt;&gt; built in a loop) with DbParams.SchemaPolicy
        /// </summary>
        public ValueTask<DbSchemaReport> EnsureAsync(IEnumerable<DbTable> tables, CancellationToken ct = default) => EnsureCoreAsync(null, tables, false, ct);

        /// <summary>
        /// Ensure a collection of tables with an explicit policy (null = DbParams.SchemaPolicy)
        /// </summary>
        public ValueTask<DbSchemaReport> EnsureAsync(DbSchemaPolicy policy, IEnumerable<DbTable> tables, CancellationToken ct = default) => EnsureCoreAsync(policy, tables, false, ct);

        /// <summary>
        /// Ensure the default tables of some types (no binding code): await db.EnsureAsync&lt;DbUser, DbToken, DbPassword&gt;();
        /// policy: null = DbParams.SchemaPolicy.
        /// </summary>
        public ValueTask<DbSchemaReport> EnsureAsync<T1>(DbSchemaPolicy policy = null, CancellationToken ct = default) => EnsureCoreAsync(policy, [Table<T1>()], false, ct);

        /// <summary>
        /// Ensure the default tables of two types
        /// </summary>
        public ValueTask<DbSchemaReport> EnsureAsync<T1, T2>(DbSchemaPolicy policy = null, CancellationToken ct = default) => EnsureCoreAsync(policy, [Table<T1>(), Table<T2>()], false, ct);

        /// <summary>
        /// Ensure the default tables of three types
        /// </summary>
        public ValueTask<DbSchemaReport> EnsureAsync<T1, T2, T3>(DbSchemaPolicy policy = null, CancellationToken ct = default) => EnsureCoreAsync(policy, [Table<T1>(), Table<T2>(), Table<T3>()], false, ct);

        /// <summary>
        /// Ensure the default tables of four types
        /// </summary>
        public ValueTask<DbSchemaReport> EnsureAsync<T1, T2, T3, T4>(DbSchemaPolicy policy = null, CancellationToken ct = default) => EnsureCoreAsync(policy, [Table<T1>(), Table<T2>(), Table<T3>(), Table<T4>()], false, ct);

        /// <summary>
        /// Ensure the default tables of row types given at runtime, ex: all types with [DbTable] in an assembly:
        /// await db.EnsureAsync(typeof(MyService).Assembly.GetTypes().Where(t => t.IsDefined(typeof(DbTableAttribute))));
        /// </summary>
        public ValueTask<DbSchemaReport> EnsureAsync(IEnumerable<Type> rowTypes, CancellationToken ct = default) => EnsureCoreAsync(null, DefaultTablesOf(rowTypes), false, ct);

        /// <summary>
        /// Ensure the default tables of row types given at runtime with an explicit policy (null = DbParams.SchemaPolicy)
        /// </summary>
        public ValueTask<DbSchemaReport> EnsureAsync(DbSchemaPolicy policy, IEnumerable<Type> rowTypes, CancellationToken ct = default) => EnsureCoreAsync(policy, DefaultTablesOf(rowTypes), false, ct);

        /// <summary>
        /// Bind, ensure and return a table in one call: var t = await db.EnsureTableAsync&lt;DbUser&gt;("Users");
        /// The same as Table&lt;T&gt;(name) (name null = the default table of T) followed by EnsureAsync(policy, table), with the same caching (a table
        /// already ensured with that policy is not read again). Errors throw like EnsureAsync: <see cref="DbDefinitionException"/> at bind,
        /// <see cref="DbSchemaException"/> when the ensure fails (with DbSchemaPolicy.ThrowOnError); the report is logged and kept on the
        /// table's state (use EnsureAsync when you need it returned).
        /// </summary>
        /// <typeparam name="T">The row type</typeparam>
        /// <param name="name">Table name, null = the default table of T ([DbTable] name or the type name)</param>
        /// <param name="policy">The schema policy, null = DbParams.SchemaPolicy</param>
        /// <param name="ct">Cancellation</param>
        /// <returns>The bound and ensured table (the same instance Table&lt;T&gt;(name) returns)</returns>
        public ValueTask<DbTable<T>> EnsureTableAsync<T>(String name = null, DbSchemaPolicy policy = null, CancellationToken ct = default) => EnsureTableCoreAsync<T>(name, policy, ct);

        /// <summary>
        /// Validate only (never changes anything, regardless of policy), always re-reads the catalog, returns the report including the SQL
        /// that would fix each issue.
        /// </summary>
        public ValueTask<DbSchemaReport> ValidateAsync(IEnumerable<DbTable> tables, CancellationToken ct = default) => EnsureCoreAsync(DbSchemaPolicy.ReportOnly, tables, true, ct);

        /// <summary>
        /// Inspect the server: databases, schemas, tables, a table's columns / indices / partitions. Read only.
        /// </summary>
        public DbCatalog Catalog => CatalogImpl;

        /// <summary>
        /// Explicit index operations (drop secondary indices for an import and restore them, create missing ones). Never used by EnsureAsync.
        /// </summary>
        public DbIndexTool Indices => IndicesImpl;

        /// <summary>
        /// Stored routines owned by code, ensured with the tables (see DbRoutine). Starts with DbParams.Routines (declare a routine there when an
        /// extern [DbFunction] mapping calls it: Start then doesn't require it to exist yet). Add before the first EnsureAsync.
        /// </summary>
        public DbRoutineList Routines => RoutinesImpl;

        /// <summary>
        /// Server flavor, version and capabilities (no SELECT VERSION() needed), available after Ready.
        /// </summary>
        public DbServerInfo Server => TheProvider.Server;

        /// <summary>
        /// Bind ANY existing table without a row type: columns come from the catalog (one read, cached on the instance).
        /// For admin tools, generic table browsers (TableData), exports, one off scripts. Never creates / alters anything.
        /// <code>
        /// var t = await db.DynTableAsync("Base_BetTime_UtcHour_Agent");
        /// await foreach (var r in s.StreamAsync(t, x => x.Where("AgentId", DbOp.Eq, 42).OrderByDesc("TimeSlice").Limit(100)))
        ///     Console.WriteLine(r.Get&lt;long&gt;("Bets"));
        /// </code>
        /// Returns null if the table doesn't exist.
        /// </summary>
        public ValueTask<DbDynTable> DynTableAsync(String name, String schema = null, CancellationToken ct = default) => DynTableCoreAsync(name, schema, ct);

        /// <summary>
        /// Partition maintenance for all time partitioned tables bound to this db: adds future partitions; drops expired ones ONLY for tables
        /// that declare a Keep (the one retention switch: a table without Keep never loses a partition; DbParams.PartitionDrops = false only
        /// logs what would be dropped).
        /// Runs automatically on a timer if any time partitioned table is ensured (configurable), can also be run manually.
        /// </summary>
        public DbPartitionMaintenance Partitions => PartitionsImpl;

        #endregion//Schema

        #region Raw SQL

        /// <summary>
        /// Render raw SQL without executing it (tests, logging, building a statement once): the same handler rules as ExecuteAsync / QueryAsync
        /// (values become parameters, tables / columns are quoted, collections become bucketed IN lists, a byte[] is one value).
        /// <code>
        /// using var sql = db.ToSql($"UPDATE {t} SET {t.Col(x => x.Count)} = {t.Col(x => x.Count)} + 1 WHERE {t.Col(x => x.Id)} = {id}");
        /// // sql.Text: the text with placeholders, sql.Values: the parameter values, sql.ToDebugString(): values inlined
        /// </code>
        /// Uses the dialect of <see cref="Dialect"/> (the declared default profile before Ready). The result holds pooled parameter storage:
        /// dispose it; it can be executed with DbSession.ExecuteAsync(DbSql) / ReaderAsync(DbSql) on a session of this Database.
        /// </summary>
        public DbSql ToSql([InterpolatedStringHandlerArgument("")] DbSqlHandler sql) => sql.ToStatement(DbStatementKind.Raw);

        #endregion//Raw SQL

        #region Blob

        /// <summary>
        /// Serialize + compress a value by hand, the stored form of a [DbBlob] member with the same names and level (the same defaults: json,
        /// zstd, Balanced), with its <see cref="DbBinaryHeader"/> when compressed). Prefer [DbBlob] columns.
        /// </summary>
        /// <param name="data">The value</param>
        /// <param name="compressor">CompManager name, null / empty = uncompressed</param>
        /// <param name="level">The compression effort</param>
        /// <param name="serializer">SerManager name</param>
        public static Byte[] ToBlob<T>(T data, String compressor = DbBinaryAttribute.DefaultCompressor, CompEncoderLevels level = DbBinaryAttribute.DefaultLevel, String serializer = DbBlobAttribute.DefaultSerializer)
        {
            var ser = DbCodecs.Serializer(serializer);
            var comp = DbCodecs.Compressor(compressor);
            using var w = SysWeaver.Serialization.SerBufferWriter.Rent();
            ser.Serialize(data, w);
            return DbCodecs.Encode(w.WrittenSpan, comp, comp == null ? DbBinaryHeader.Uncompressed : DbBinaryHeader.Of(compressor), level);
        }

        /// <summary>
        /// Decompress + deserialize a blob written by <see cref="ToBlob"/> / a [DbBlob] member with the same serializer. The blob has a
        /// <see cref="DbBinaryHeader"/> and is read by it (any compressor: the compressor argument is only kept for compatibility).
        /// </summary>
        public static T FromBlob<T>(ReadOnlySpan<Byte> data, String compressor = DbBinaryAttribute.DefaultCompressor, String serializer = DbBlobAttribute.DefaultSerializer)
            => DbCodecs.DeserializeHeadered<T>(data, DbCodecs.Serializer(serializer));

        #endregion//Blob

        #region Diagnostics

        /// <summary>
        /// Statement logging, recent statements, per statement stats, observers.
        /// </summary>
        public DbDiagnostics Diagnostics => TheDiagnostics;

        /// <summary>
        /// Performance tracking of this db (per statement kind)
        /// </summary>
        public PerfMonitor PerfMon => ThePerf;

        /// <summary>
        /// Pool stats, statement cache stats, per statement stats (top N by total time), server info.
        /// </summary>
        public IEnumerable<Stats> GetStats() => StatsCore();

        #endregion//Diagnostics

        /// <summary>
        /// Stops new sessions (OpenAsync throws <see cref="DbUsageException"/> with <see cref="DbUsageRule.Disposed"/>), waits up to DbParams.TimeoutSeconds for open sessions / RunAsync work to finish,
        /// then cancels what's left, stops maintenance timers and clears the connection pool.
        /// </summary>
        public ValueTask DisposeAsync() => DisposeCoreAsync();
    }


    /// <summary>
    /// Options for Database.RunAsync: retries and timeouts only (the transaction mode is always an argument of RunAsync)
    /// </summary>
    public sealed class DbRunOptions
    {
        /// <summary>
        /// The default options (5 retries on deadlock / lock timeout / serialization failure, 20 ms first delay)
        /// </summary>
        public static readonly DbRunOptions Default = new DbRunOptions();

        /// <summary>
        /// The default retries without any delay between attempts (RetryDelayMs = 0): tests and latency sensitive callers
        /// </summary>
        public static readonly DbRunOptions NoDelay = new DbRunOptions { RetryDelayMs = 0 };

        /// <summary>
        /// Number of retries on transient errors
        /// </summary>
        public int Retries { get; init; } = 5;

        /// <summary>
        /// Error kinds that cause a retry
        /// </summary>
        public DbErrorKind[] RetryOn { get; init; } = [DbErrorKind.Deadlock, DbErrorKind.LockTimeout, DbErrorKind.Serialization];

        /// <summary>
        /// First retry delay in ms (doubles, with jitter). 0 = retry immediately (honoured exactly: tests with DbFake run without waiting)
        /// </summary>
        public int RetryDelayMs { get; init; } = 20;

        /// <summary>
        /// Command timeout override for the whole run
        /// </summary>
        public int? TimeoutSeconds { get; init; }

        /// <summary>
        /// Row lock wait timeout for every attempt of the run in seconds, portable: MySql SET SESSION innodb_lock_wait_timeout, PostgreSql
        /// SET lock_timeout (applied through the session settings path, reverted when the run's session is disposed). null = the server /
        /// session default. A wait that times out is DbErrorKind.LockTimeout (retried by default).
        /// </summary>
        public int? LockWaitSeconds { get; init; }

        /// <summary>
        /// Called before each retry with the number of the attempt that failed (1 = the first attempt) and the error kind that caused the
        /// retry, after the rollback and before the delay (logging, metrics, test assertions). Runs on the retrying flow: keep it cheap; an
        /// exception from it ends the run (no further retries).
        /// </summary>
        public Action<int, DbErrorKind> OnRetry { get; init; }
    }
}
