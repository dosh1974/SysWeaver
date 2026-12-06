using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// The thin per database implementation.
    /// A provider owns the ADO.NET data source (MySqlDataSource / NpgsqlDataSource = pool) for one server + database
    /// and knows how to talk to it (dialect, catalog, bulk loading, error classification).
    ///
    /// Everything that can be written once in a db agnostic way lives in the core (query building, expression translation,
    /// materialization, schema diffing, partition planning, diagnostics), the provider only supplies the "words".
    ///
    /// Target size of a provider: ~2-3k lines (the generic logic lives in the core).
    ///
    /// Rule: a provider constructor opens nothing (no connection, no data source, no file read). Everything that touches the server happens in
    /// <see cref="InitAsync"/> and is undone by DisposeAsync. That is what lets DbFake borrow a real provider (new MySqlDbProvider()) purely as a
    /// dialect source without ever calling InitAsync / DisposeAsync on it.
    /// </summary>
    /// <remarks>
    /// Lifetime: one provider instance per <see cref="Database"/>, created from <c>DbParams.Provider</c> (name registered in <see cref="DbProviders"/>,
    /// or found by assembly name) and disposed with the database. Order: constructor (nothing opened) -> <see cref="InitAsync"/> (connect, probe,
    /// replace <see cref="Dialect"/> and <see cref="Capabilities"/>) -> use -> <see cref="DisposeAsync"/>.
    /// Thread safety: after InitAsync every member is thread safe; the connection side (data source) is the connector's pool.
    /// Relation: <see cref="DbDialect"/> writes the SQL, <see cref="DbCapabilities"/> says what the server supports, <see cref="DbSchemaReader"/>
    /// reads the catalog, <see cref="IDbBulkLoader"/> loads rows natively, <see cref="DbErrorKind"/> is the neutral error vocabulary. Application
    /// code never touches a provider: it configures one by name and talks to <see cref="Database"/> / <see cref="DbSession"/>.
    /// </remarks>
    public abstract class DbProvider : IAsyncDisposable
    {
        /// <summary>
        /// Provider name, ex: "MySql", "PostgreSql". Used to match [DbProviderOption] and [DbType(Provider = ...)].
        /// </summary>
        public abstract String Name { get; }

        /// <summary>
        /// The provider whose SQL this one also understands ("MySql" for "MariaDb"; default: <see cref="Name"/>). Everything chosen by provider
        /// name (raw SQL variants, routine definitions, [DbType(Provider)], [DbComputed], [DbDefault], [DbProviderOption], hints, extern
        /// functions) takes the own name first, then the family's.
        /// </summary>
        public virtual String Family => Name;

        /// <summary>
        /// How well a provider name given in code matches this provider: 2 = its own name, 1 = its family's name, 0 = another provider
        /// (case insensitive)
        /// </summary>
        public int Matches(String provider) => Match(provider, Name, Family);

        /// <summary>
        /// 2 = provider is name, 1 = provider is family (family != name), 0 = neither (case insensitive)
        /// </summary>
        internal static int Match(String provider, String name, String family)
            => String.Equals(provider, name, StringComparison.OrdinalIgnoreCase) ? 2 : family != null && String.Equals(provider, family, StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        /// <summary>
        /// SQL generation for this provider: the dialect created by <see cref="CreateDialect"/> for <see cref="Capabilities"/> (what the dialect
        /// renders can depend on the server version and probed settings, ex: GREATEST on SQL Server 2022+, UTF8 collations, RCSI).
        /// Before InitAsync completed, and offline (unit tests, DbFake, ToSelectSql without a server), it is the dialect of
        /// <see cref="DefaultCapabilities"/>: never null.
        /// </summary>
        public DbDialect Dialect { get; protected set; }

        /// <summary>
        /// Create the dialect for a capability profile and the params (provider settings come from DbParams.ProviderOptions, or the typed
        /// params class when it is one: never assume p is the typed class). Called by InitAsync with the probed capabilities, and once with
        /// DefaultCapabilities for offline rendering. The dialect keeps the profile (DbDialect.Caps) and never queries the server.
        /// </summary>
        public abstract DbDialect CreateDialect(DbCapabilities caps, DbParams p);

        /// <summary>
        /// The capability profile this provider declares for its oldest supported server version, used before init and offline.
        /// Flags a new provider doesn't set stay false (DbCapabilities fails closed).
        /// </summary>
        public abstract DbCapabilities DefaultCapabilities { get; }

        /// <summary>
        /// Build the connection string from ANY DbParams (a config loaded DbParams is not the typed params class: provider specific settings are
        /// read from DbParams.ProviderOptions, or from the typed class when it is one). Credentials are read from the CredFile here and never stored.
        /// withSchema: false for the init connection that creates the database / schema.
        /// </summary>
        public abstract String BuildConnectionString(DbParams p, bool withSchema);

        /// <summary>
        /// Reads table definitions back from the catalog (for validation)
        /// </summary>
        public abstract DbSchemaReader SchemaReader { get; }

        /// <summary>
        /// Server info (version, flavor), only valid after <see cref="InitAsync"/>
        /// </summary>
        public DbServerInfo Server { get; protected set; }

        /// <summary>
        /// What the connected server supports, derived from <see cref="Server"/> (and probing where needed), only valid after <see cref="InitAsync"/>
        /// </summary>
        public DbCapabilities Capabilities { get; protected set; }

        /// <summary>
        /// Create the data source, connect (with retry while the server boots), read the server version and capabilities.
        /// Create the database / schema if missing (unless read only).
        /// </summary>
        /// <remarks>Logging goes to msg (IMessageHost, null = none): the same sink the Database uses.</remarks>
        public abstract ValueTask InitAsync(DbParams p, IMessageHost msg, CancellationToken ct);

        /// <summary>
        /// Open a pooled physical connection (truly async).
        /// </summary>
        public abstract ValueTask<DbConnection> OpenConnectionAsync(CancellationToken ct);

        /// <summary>
        /// Open a pooled physical connection, reusing the closed connection OBJECT a session kept from its previous open (see
        /// <see cref="CloseConnectionAsync"/>; null = none). The default ignores it and opens a new one.
        /// </summary>
        public virtual ValueTask<DbConnection> OpenConnectionAsync(DbConnection closed, CancellationToken ct) => OpenConnectionAsync(ct);

        /// <summary>
        /// Give a session's connection back to the pool. keep = the session may reopen this object later (it was never handed out to the
        /// application and the session ended cleanly). Returns true when the object is closed (its physical connection is back in the pool) and
        /// can be passed to <see cref="OpenConnectionAsync(DbConnection, CancellationToken)"/>, false when it was disposed.
        /// The default disposes it.
        /// </summary>
        public virtual async ValueTask<bool> CloseConnectionAsync(DbConnection con, bool keep)
        {
            await con.DisposeAsync();
            return false;
        }

        /// <summary>
        /// A session that ended cleanly may keep its connection OPEN for a short idle hold (see DbSession.HoldIdleMs): the next open
        /// of that pooled session reuses it without a pool return + lease (the connector's per connection caches, ex: MySqlConnector's data
        /// reader and column definitions, and the server side prepared statements stay warm). Only for connectors whose pool return checks
        /// nothing the session doesn't (MySqlConnector with ConnectionReset=false: liveness, the pool generation and the lifetime, the last two
        /// bounded by DbSession.HoldLeaseMs). Default false.
        /// </summary>
        internal virtual bool HoldsConnections => false;

        /// <summary>
        /// With <see cref="HoldsConnections"/>: only connections of sessions that ran nothing but the layer's own statements are held (no raw
        /// SQL, DDL, settings, rollbacks or failures: those go back to the pool, whose reset undoes whatever they left). For servers whose pool
        /// resets the session (SQL Server sp_reset_connection).
        /// </summary>
        internal virtual bool HoldsOnlyUntouched => false;

        /// <summary>
        /// The command text sent for a statement with parameters (computed once per cached statement, see DbStatement.SendText): a provider can
        /// rewrite placeholders into a form its connector binds cheaper (MySql: positional ?), the statement's Text stays as rendered.
        /// The default is the text itself.
        /// </summary>
        public virtual String CommandText(String text, IReadOnlyList<DbParamInfo> ps) => text;

        /// <summary>
        /// Connections are pooled WITHOUT the connector's reset on reuse (MySqlConnector ConnectionReset=false, Npgsql No Reset On Close=true),
        /// so server side prepared statements and the pinned session settings survive between sessions.
        /// Instead the session records what it changed (DbSessionChanges) and this undoes exactly that when the session is disposed, in the code
        /// that made the change, never in the next, unrelated user of the connection:
        /// - nothing changed (almost always): nothing to do, zero cost
        /// - Temp tables: DROP TEMPORARY TABLE of the ones created (the bulk loader's staging tables are kept and truncated: they're reused)
        /// - Settings: re-apply the pinned session settings (one statement)
        /// - Locks (GET_LOCK / pg_advisory_lock) and anything Unknown (raw access to session.Connection, raw SQL starting with SET / USE /
        ///   LOCK / PREPARE / CREATE TEMPORARY / SELECT GET_LOCK ...): a full reset (MySqlConnection.ResetConnectionAsync / DISCARD ALL) + re-apply
        /// A reset that fails closes the connection instead of returning it to the pool, and so does a session disposed while still in a
        /// transaction or with an open reader (never pooled half used). Settings changes are recorded through ONE path (DbSession.SetSessionAsync /
        /// DbDialect.SetSession), so this knows exactly what to undo.
        /// </summary>
        public abstract ValueTask CleanUpAsync(DbConnection con, DbSessionChanges changes, CancellationToken ct);

        /// <summary>
        /// Create a command, the core sets text and parameters.
        /// Providers may return pooled / prepared commands.
        /// </summary>
        /// <remarks>Commands are cached per (statement, pooled connection) and reused with new parameter values (SetParameter), never created
        /// per execution; typed parameter objects (NpgsqlParameter&lt;T&gt;) are reused with them.</remarks>
        public abstract DbCommand CreateCommand(DbConnection con);

        /// <summary>
        /// Create a batch (MySqlBatch / NpgsqlBatch), multiple statements in one round trip.
        /// </summary>
        public abstract DbBatch CreateBatch(DbConnection con);

        /// <summary>
        /// Add a typed parameter without boxing where the connector allows it.
        /// Npgsql: NpgsqlParameter&lt;T&gt;.TypedValue (no boxing).
        /// MySqlConnector: MySqlParameter.Value (boxes value types, unavoidable), MySqlDbType set explicitly so no type inference is done per execution.
        /// </summary>
        /// <remarks>type is the ADOPTED actual column type when the parameter is compared to / written into a column (an existing VARCHAR column
        /// is bound as VARCHAR, not NVARCHAR: no implicit conversions that turn index seeks into scans; DATETIME vs DATETIME2 the same).
        /// name is null when the command text has positional placeholders (<see cref="CommandText"/> rewrote it): bound by position.</remarks>
        public abstract void AddParameter<T>(DbParameterCollection target, String name, T value, in DbColumnType type);

        /// <summary>
        /// Update the value of an existing parameter (for reused / pooled commands)
        /// </summary>
        public abstract void SetParameter<T>(DbParameter target, T value);

        /// <summary>
        /// The provider's typed setter of reused parameters of T: the same as <see cref="SetParameter{T}"/>, as a plain virtual call
        /// per value (SetParameter&lt;T&gt; is a generic virtual method: a dispatch lookup per value) and specialized where the generic code
        /// tests types at run time (reference types share one instantiation). It must not depend on the provider INSTANCE: it is cached per
        /// provider type. Null (default) = <see cref="SetParameter{T}"/>.
        /// </summary>
        internal virtual DbParamSetter<T> ParamSetter<T>() => null;

        /// <summary>
        /// Map a provider exception to a provider neutral error kind (used by retry policies and for better messages).
        /// </summary>
        public abstract DbErrorKind Classify(Exception ex);

        /// <summary>
        /// The server's error code of a provider exception, for messages and DbStatementException.ProviderCode: the documented error number
        /// (MySql / MariaDB 1062, SQL Server 2627, SQLite the extended result code) or the SQLSTATE (PostgreSql 23505); null if there is none.
        /// Default: the SQLSTATE, else DbException.ErrorCode.
        /// </summary>
        public virtual String ErrorCode(Exception ex)
        {
            if (ex is System.Data.Common.DbException de)
                return de.SqlState ?? (de.ErrorCode != 0 ? de.ErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
            return null;
        }

        /// <summary>
        /// The generated id of the last INSERT executed by a command (dialects with <see cref="DbIdentityStrategy.LastInsertId"/>, MySql:
        /// MySqlCommand.LastInsertedId). Called by the core after ExecuteNonQuery of an identity insert / upsert. Default 0 (no such value).
        /// </summary>
        public virtual long LastInsertedId(DbCommand command) => 0;

        /// <summary>
        /// The generated id of the last INSERT of a batch command (MySql: MySqlBatchCommand.LastInsertedId), see <see cref="LastInsertedId(DbCommand)"/>.
        /// </summary>
        public virtual long LastInsertedId(DbBatchCommand command) => 0;

        /// <summary>
        /// True when <see cref="LastInsertedId(DbBatchCommand)"/> of the FIRST command of an executed batch is the last id a statement of the
        /// batch generated (0 = none): BEGIN + an insert then need no probe. Default false.
        /// </summary>
        internal virtual bool BatchLastId => false;

        /// <summary>
        /// Server side prepare of hot statements: the maximum number of distinct statements a Database prepares during its lifetime (each
        /// pooled connection prepares a statement at most once, so this also caps the prepared statements per server connection). 0 = never
        /// prepare (the default). Only cached single row / select statements executed through a cached command are prepared, after a few uses.
        /// </summary>
        public virtual int PrepareLimit => 0;

        /// <summary>
        /// Multi row statements (the chunks of bulk writes) are prepared too (see <see cref="PrepareLimit"/>): for connectors that send the text
        /// and a declaration of every parameter with each execution of an unprepared statement (SqlClient)
        /// </summary>
        internal virtual bool PreparesMultiRow => false;

        /// <summary>
        /// PrepareAsync only marks the command, the server prepares it with the next execution (SqlClient: sp_prepexec): when that execution fails the
        /// command has no handle and is not used again
        /// </summary>
        internal virtual bool PreparesOnExecute => false;

        /// <summary>
        /// Prepare a cached command on its connection (called by the core for hot statements, see <see cref="PrepareLimit"/>). Must be a no op
        /// when the connection already has the statement prepared. A failure makes the core stop preparing that statement.
        /// </summary>
        public virtual ValueTask PrepareAsync(DbCommand command, CancellationToken ct) => ValueTask.CompletedTask;

        /// <summary>
        /// Bulk load rows using the fastest native path (MySqlBulkCopy / LOAD DATA, PostgreSql binary COPY).
        /// Returns null if not supported / not allowed (ex: MySql server has local_infile=OFF), the core then falls back to batched multi row INSERT.
        /// </summary>
        public abstract IDbBulkLoader GetBulkLoader();

        /// <summary>
        /// Check an extern [DbFunction] mapping against the server's catalog (called by Start for the mappings of DbParams.FunctionTypes):
        /// the function exists in schema, takes arity arguments, and the required extension is installed. Returns null when fine, else what is
        /// wrong (the core names the mapping). Default: nothing is checked (the fake provider).
        /// </summary>
        internal virtual ValueTask<String> CheckFunctionAsync(DbSession s, String schema, String name, int arity, String requires, CancellationToken ct) => ValueTask.FromResult<String>(null);

        /// <summary>
        /// Dispose the data source (clears the connection pool)
        /// </summary>
        public abstract ValueTask DisposeAsync();
    }

    /// <summary>
    /// Catalog queries of the providers' internal checks (extern function mappings): raw statements with marker placeholders, read into rows
    /// of boxed values (a few rows, at Start only)
    /// </summary>
    internal static class DbCatalogQuery
    {
        /// <summary>
        /// Run shape (one DbSqlHandler.Marker per value) with String values, the rows as Object[] (DBNull as null)
        /// </summary>
        public static async ValueTask<List<Object[]>> RowsAsync(DbSession s, String shape, String[] values, CancellationToken ct)
        {
            var pv = DbParamValues.Rent();
            for (var i = 0; i < values.Length; ++i)
                pv.Set(i, values[i]);
            var st = DbRawSql.Statement(s.Db, s.Db.Dialect, shape.AsSpan(), values.Length, pv, null, DbStatementKind.Raw);
            using var sql = new DbSql(st, pv);
            await using var r = await s.ReaderAsync(sql, ct);
            var rows = new List<Object[]>();
            var inner = r.Inner;
            while (await inner.ReadAsync(ct))
            {
                var row = new Object[inner.FieldCount];
                for (var i = 0; i < row.Length; ++i)
                    row[i] = inner.IsDBNull(i) ? null : inner.GetValue(i);
                rows.Add(row);
            }
            return rows;
        }
    }


    /// <summary>
    /// Provider neutral error classification (<see cref="DbException.Kind"/>). Each provider maps its codes (MySql numbers, PostgreSql SQLSTATE,
    /// SQL Server numbers) with a test per kind; user code tests Kind, never DbStatementException.ProviderCode (that's for logs).
    /// </summary>
    public enum DbErrorKind
    {
        /// <summary>
        /// Not classified (log it; never retried).
        /// </summary>
        Unknown,
        /// <summary>
        /// Unique / primary key violation (MySql 1062, PostgreSql 23505)
        /// </summary>
        DuplicateKey,
        /// <summary>
        /// Retry candidate (MySql 1213, PostgreSql 40P01)
        /// </summary>
        Deadlock,
        /// <summary>
        /// Retry candidate (MySql 1205, PostgreSql 55P03)
        /// </summary>
        LockTimeout,
        /// <summary>
        /// Serialization failure (PostgreSql 40001), retry candidate
        /// </summary>
        Serialization,
        /// <summary>
        /// The command timeout expired (MySqlConnector CommandTimeoutExpired, PostgreSql 57014)
        /// </summary>
        CommandTimeout,
        /// <summary>
        /// A connection could not be established (server down, wrong credentials, network). Nothing was sent.
        /// </summary>
        ConnectionFailed,
        /// <summary>
        /// An open connection broke: the outcome of the running statement / transaction is UNKNOWN, so it is never retried automatically.
        /// </summary>
        ConnectionLost,
        /// <summary>
        /// The table does not exist.
        /// </summary>
        TableMissing,
        /// <summary>
        /// A column does not exist.
        /// </summary>
        ColumnMissing,
        /// <summary>
        /// The server rejected the SQL text (raw SQL, a generated statement a provider got wrong).
        /// </summary>
        Syntax,
        /// <summary>
        /// A value does not fit its column (length, range).
        /// </summary>
        DataTooLong,
        /// <summary>
        /// NULL written to a NOT NULL column.
        /// </summary>
        NullViolation,
        /// <summary>
        /// A foreign key constraint failed (the library itself does not declare foreign keys; existing tables may have them).
        /// </summary>
        ForeignKey,
        /// <summary>
        /// The database user lacks the privilege for the statement.
        /// </summary>
        Permission,
        /// <summary>
        /// A write on a read only Database / table (a DbStatementException thrown by the layer before anything is sent), or the server refusing
        /// a write in a read only transaction (MySql 1792, PostgreSql 25006)
        /// </summary>
        ReadOnly,
        /// <summary>
        /// A row outside every partition range (only possible without an overflow partition), or an unknown partition name in a selection
        /// </summary>
        PartitionMissing,
        /// <summary>
        /// A JSON document the server refuses (malformed, a scalar where SQL Server json needs an object / array, a number out of range,
        /// U+0000 on PostgreSql): MySql 3140 / 3141 / 3143, PostgreSql 22P02 on json / 22P05, SQL Server 13609 / 1007 / 13608 / 13625 / 13643
        /// </summary>
        InvalidJson,

        // The kinds below are never reported by a server: they are the Kind of the layer's own exceptions (DbExceptions.cs), so code that
        // catches DbException can switch on Kind alone. Never retried.

        /// <summary>
        /// An expression / order / column name that can't be translated (DbTranslationException)
        /// </summary>
        Translation,
        /// <summary>
        /// An invalid row type / table definition, at bind (DbDefinitionException)
        /// </summary>
        Definition,
        /// <summary>
        /// A call rule broken before anything was sent (DbUsageException, see DbUsageRule)
        /// </summary>
        Usage,
        /// <summary>
        /// A value that can't be written and has no server equivalent kind (DbValidationException: DateTime not set, NaN, NUL character ...;
        /// too long / out of range values are DataTooLong, NULL into NOT NULL is NullViolation)
        /// </summary>
        Validation,
        /// <summary>
        /// Ensure failed (DbSchemaException, the report says why)
        /// </summary>
        Schema,
        /// <summary>
        /// A [DbVersion] check failed (DbConcurrencyException)
        /// </summary>
        Concurrency,
        /// <summary>
        /// An earlier statement failed and the server ended the transaction: later statements fail until the rollback, and the commit is
        /// refused (it would be a rollback). PostgreSql SQLSTATE 25P02, see DbCapabilities.ErrorEndsTransaction. Not retried: the statement
        /// that failed first decides (catch it with a savepoint around it, or let it end the transaction).
        /// </summary>
        TransactionAborted,
    }

    /// <summary>
    /// Helpers for DbErrorKind
    /// </summary>
    public static class DbErrorKindExtensions
    {
        /// <summary>
        /// True for the kinds where the server has ROLLED BACK the transaction and re-running it can succeed: Deadlock, LockTimeout,
        /// Serialization (what RunAsync retries by default). Never ConnectionLost / CommandTimeout: the outcome of the statement is unknown.
        /// </summary>
        public static bool IsRetryable(this DbErrorKind kind) => kind == DbErrorKind.Deadlock || kind == DbErrorKind.LockTimeout || kind == DbErrorKind.Serialization;
    }


    /// <summary>
    /// Native bulk load (MySqlBulkCopy / binary COPY / SqlBulkCopy).
    /// Rows are streamed through a typed row writer (no DataTable; SqlBulkCopy / MySqlBulkCopy get a DbDataReader adapter over the typed
    /// accessors). Bulk loaders return no identities: ReturnIdentities forces Statements. Upserts load into a STAGING table that is session
    /// scoped (temp table): kept per pooled connection where the pool keeps session state, created per session where it doesn't
    /// (DbCapabilities.PoolKeepsSessionState), and the final statement comes from WriteWrite with DbWriteModel.Source (INSERT ... SELECT / MERGE).
    /// </summary>
    public interface IDbBulkLoader
    {
        /// <summary>
        /// Load rows into a table (plain INSERT semantics, no upsert).
        /// For upserts, the core loads into a temporary table and runs one INSERT ... SELECT ... ON DUPLICATE KEY / ON CONFLICT (see DbBulk).
        /// </summary>
        /// <param name="session">The session whose connection (and transaction) the load runs on</param>
        /// <param name="table">The target table</param>
        /// <param name="rows">The rows, streamed (never materialized as a whole)</param>
        /// <param name="ct">Cancellation</param>
        /// <returns>The number of rows loaded</returns>
        ValueTask<long> LoadAsync<T>(DbSession session, DbTable<T> table, System.Collections.Generic.IAsyncEnumerable<T> rows, CancellationToken ct);
        /// <summary>
        /// Load rows from memory (the same semantics as the streaming form, without an enumerator).
        /// </summary>
        ValueTask<long> LoadAsync<T>(DbSession session, DbTable<T> table, ReadOnlyMemory<T> rows, CancellationToken ct);

        /// <summary>
        /// False when this loader can't load into the table (a client limitation): the rows are then written with statements
        /// </summary>
        bool CanLoad<T>(DbTable<T> table) => true;
    }

}

namespace SysWeaver.Db
{
    /// <summary>
    /// Session state a session changed on its connection (undone on dispose, see DbProvider.CleanUpAsync)
    /// </summary>
    [Flags]
    public enum DbSessionChanges
    {
        /// <summary>
        /// Nothing changed: clean up costs nothing.
        /// </summary>
        None = 0,
        /// <summary>
        /// Temporary tables were created (dropped on clean up, bulk staging tables are kept and truncated).
        /// </summary>
        TempTables = 1,
        /// <summary>
        /// Session settings were changed through SetSessionAsync (reverted).
        /// </summary>
        Settings = 2,
        /// <summary>
        /// Session level locks were taken (GET_LOCK, advisory locks): needs a full reset.
        /// </summary>
        Locks = 4,
        /// <summary>
        /// Raw connection access or raw SQL that may change session state: full reset
        /// </summary>
        Unknown = 8,
        /// <summary>
        /// SQL Server SET IDENTITY_INSERT t ON (turned off again on dispose)
        /// </summary>
        IdentityInsert = 16,
    }
}
