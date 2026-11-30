using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db.Sqlite
{
    /// <summary>
    /// SQLite provider on System.Data.SQLite (the native SQLite of SourceGear.sqlite3, 3.46+).
    /// <para>
    /// Files: <c>DbParams.Server</c> is the folder of the database files (a path, $(Variables) resolved; ":memory:" keeps everything in memory,
    /// gone with the Database). Every schema is one file, <c>{folder}/{schema}.db</c>, attached to every connection under the schema's name
    /// (the main database of a connection is an empty in memory one): <c>"Shop"."Orders"</c> is the table Orders of Shop.db. The schema of
    /// <c>DbParams.Schema</c> is created at init, the other files of the folder are attached too (SQLite attaches at most 10 files per
    /// connection). Files are in WAL mode (readers never wait for the writer).
    /// </para>
    /// <para>
    /// Concurrency: one writer at a time per file. A transaction (Default, Locked, Serializable) begins IMMEDIATE: it waits up to
    /// LockWaitSeconds for the write lock (then LockTimeout, retryable) and never fails half way because of another writer; Snapshot begins
    /// DEFERRED (a consistent read view; a write after another commit fails with Serialization). No row locks: FOR UPDATE / SHARE is nothing,
    /// NOWAIT / SKIP LOCKED behave like a plain lock wait (DbSupport marks).
    /// </para>
    /// <para>
    /// Connections: the provider's own pool of open connections (each keeps its attachments, the C# functions of SqliteFunctions, its
    /// prepared statements and the session prologue: busy_timeout, case sensitive LIKE, foreign keys). Statements run in process and
    /// synchronously (the async methods complete synchronously); CommandTimeout and cancellation interrupt the statement.
    /// </para>
    /// <para>
    /// Full text search: FTS5 tables kept up to date by triggers (SqliteDialect.FullText.cs).
    /// Not available (DbSupport marks, _docs/12_Support.md): partitions, stored routines (CallAsync, Database.Routines),
    /// covering index columns, comments, native bulk load (multi row INSERTs instead: in process they are fast), EXPLAIN ANALYZE, row locks,
    /// UInt64 values above long.MaxValue, decimals with more than 15 significant digits (except [DbRoundtrip]: exact text).
    /// </para>
    /// </summary>
    public sealed class SqliteDbProvider : DbProvider
    {
        /// <summary>
        /// "Sqlite"
        /// </summary>
        public override String Name => "Sqlite";

        /// <summary>
        /// A provider: nothing is opened, the dialect of the declared profile is ready for offline rendering
        /// </summary>
        public SqliteDbProvider()
        {
            Dialect = CreateDialect(DefaultCapabilities, null);
        }

        /// <summary>
        /// A SqliteDialect for the profile and the folder of DbParams.Server
        /// </summary>
        public override DbDialect CreateDialect(DbCapabilities caps, DbParams p) => new SqliteDialect(caps ?? DefaultCapabilities, p == null ? null : FolderOf(p));

        #region Capabilities

        static readonly DbCapabilities Default = new DbCapabilities
        {
            MaxParameters = 32766,
            MaxRowsPerInsert = 0,
            ReadersNeverBlock = true,
            Snapshot = true,
            PoolKeepsSessionState = true,
            ServerStatementTimeout = false,
            Returning = DbReturning.InStatement,
            ListParameters = false,
            UnsignedIntegers = false,
            Regex = true,
            FullText = true,
            IdentityContiguous = true,
            OneRowPerKeyPerStatement = true,
            TrailingSpacesSignificant = true,
            GreatestLeast = true,
            MaxIdentifierLength = 128,
            MaxIndexKeyBytes = 0,
            MaxVarcharLength = int.MaxValue,
            RowLocks = false,
            MaxInListItems = 0,
            MultiRowReturning = true,
            Schemas = true,
            Routines = false,
            AlterColumnNeedsRebuild = true,
            Deviations = DbDeviations.LockedIsDatabaseLock | DbDeviations.SingleWriter | DbDeviations.DecimalAsDouble | DbDeviations.JsonDecimalAsDouble | DbDeviations.CaseInsensitiveOrder
                | DbDeviations.FullTextLinguistics | DbDeviations.DivisionByZeroIsNull,
            TransactionalDdl = false,
            InsertReturning = true,
            UpdateReturning = true,
            DeleteReturning = true,
            BulkLoad = false,
            Partitioning = false,
            Json = false,
            DescendingIndices = true,
            FunctionalIndices = true,
            PartialIndices = true,
            IncludeColumns = false,
            CheckConstraints = true,
            InstantAddColumn = true,
            WindowFunctions = true,
            Cte = true,
            SkipLocked = false,
            AnyValue = false,
            SimpleCaseMapping = true,
            MaxStatementBytes = 1_000_000_000,
            CaseInsensitiveTableNames = true,
        };

        /// <summary>
        /// The SQLite 3.46+ profile (offline and after init): RETURNING, upserts, window functions, CTEs, JSON (text columns), partial and
        /// expression indexes, schemas (attached files), full text (FTS5); no row locks, routines, partitions, bulk load or unsigned integers
        /// </summary>
        public override DbCapabilities DefaultCapabilities => Default;

        #endregion//Capabilities

        #region Files and connection strings

        /// <summary>
        /// The folder of the database files of DbParams.Server (":memory:" as it is; empty: the application's folder + "Data")
        /// </summary>
        internal static String FolderOf(DbParams p)
        {
            var s = p?.Server;
            if (String.IsNullOrWhiteSpace(s))
                return Path.Combine(AppContext.BaseDirectory, "Data");
            s = s.Trim();
            if (s == Memory)
                return Memory;
            if (s.IndexOf("$(", StringComparison.Ordinal) >= 0)
                s = PathTemplate.Resolve(s);
            return EnvInfo.MakeAbsoulte(s);
        }

        internal const String Memory = ":memory:";

        static long MemoryIds;

        /// <summary>
        /// The file of a schema in a folder ({folder}/{schema}.db; an in memory folder: a shared cache memory database of this process)
        /// </summary>
        internal static String SchemaFile(String folder, String schema)
            => folder.StartsWith(Memory, StringComparison.Ordinal) ? String.Concat("file:", folder.Substring(1), "_", schema, "?mode=memory&cache=shared") : Path.Combine(folder, schema + ".db");

        /// <summary>
        /// A schema name is a file name: letters, digits, '_' and '-' only; main and temp are reserved
        /// </summary>
        internal static void CheckSchemaName(String schema)
        {
            ArgumentException.ThrowIfNullOrEmpty(schema);
            foreach (var c in schema)
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-'))
                    throw new DbDefinitionException(String.Concat("The SQLite schema name \"", schema, "\" is a file name: letters, digits, '_' and '-' only"), null);
            if (schema.Equals("main", StringComparison.OrdinalIgnoreCase) || schema.Equals("temp", StringComparison.OrdinalIgnoreCase))
                throw new DbDefinitionException(String.Concat("The SQLite schema name \"", schema, "\" is reserved"), null);
        }

        /// <summary>
        /// The connection string of every connection: an in memory main database (the schemas are attached), no connector pooling (the provider
        /// pools open connections itself), read only for a read only Database
        /// </summary>
        public override String BuildConnectionString(DbParams p, bool withSchema)
        {
            var b = new SQLiteConnectionStringBuilder
            {
                FullUri = "file::memory:",
                Pooling = false,
                ReadOnly = p?.ReadOnly ?? false,
                DefaultTimeout = p?.TimeoutSeconds ?? 30,
            };
            return b.ConnectionString;
        }

        SqliteSchemaReader Reader;

        /// <summary>
        /// sqlite_schema / pragma_table_xinfo / pragma_index_list
        /// </summary>
        public override DbSchemaReader SchemaReader => Reader ??= new SqliteSchemaReader();

        #endregion//Files and connection strings

        #region Init

        String Folder;
        String ConnectionString;
        String PrologueText;
        DbParams Params;
        IMessageHost Msg;
        int MaxIdle = 100;

        /// <summary>
        /// The attached schemas: name -> file. Generation increments with every new schema (open connections attach it before their next use).
        /// </summary>
        readonly ConcurrentDictionary<String, String> Schemas = new(StringComparer.OrdinalIgnoreCase);
        int Generation;

        /// <summary>
        /// The schemas attached to an open connection (by generation)
        /// </summary>
        sealed class ConState
        {
            public int Generation = -1;
            public readonly HashSet<String> Attached = new(StringComparer.OrdinalIgnoreCase);
            public bool Dirty;
        }

        readonly ConditionalWeakTable<SQLiteConnection, ConState> States = new();
        readonly ConcurrentBag<SQLiteConnection> Idle = new();
        int IdleCount;

        /// <summary>
        /// The keeper of an in memory folder: memory databases live as long as a connection has them attached
        /// </summary>
        SQLiteConnection Keeper;

        /// <summary>
        /// Resolve the folder (created unless read only), check the SQLite version (3.46+) and the JSON / math functions, attach the schema of
        /// DbParams.Schema (creating its file unless read only) and the other files of the folder, WAL mode on every file
        /// </summary>
        public override async ValueTask InitAsync(DbParams p, IMessageHost msg, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(p);
            Params = p;
            Msg = msg;
            MaxIdle = Math.Max(1, p.MaxPoolSize);
            var folder = FolderOf(p);
            if (folder == Memory)
                folder = String.Concat(Memory, "swdb", Interlocked.Increment(ref MemoryIds).ToString(CultureInfo.InvariantCulture), "_", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            else if (!Directory.Exists(folder))
            {
                if (p.ReadOnly || !(p.SchemaPolicy?.CreateSchema ?? true))
                    throw new DbStatementException(String.Concat("The SQLite folder ", folder, " doesn't exist", p.ReadOnly ? " and the Database is read only" : " and the schema policy doesn't create schemas"),
                        null, DbErrorKind.TableMissing, "Init:Folder", null, null, null);
                Directory.CreateDirectory(folder);
            }
            Folder = folder;
            ConnectionString = BuildConnectionString(p, true);
            var dialect = (SqliteDialect)CreateDialect(Default, p);
            if (!folder.StartsWith(Memory, StringComparison.Ordinal))
            {
                foreach (var f in Directory.GetFiles(folder, "*.db"))
                {
                    var name = Path.GetFileNameWithoutExtension(f);
                    if (IsSchemaName(name))
                        Schemas[name] = f;
                }
            }
            var schema = p.Schema;
            if (schema != null)
            {
                CheckSchemaName(schema);
                var file = SchemaFile(folder, schema);
                var exists = folder.StartsWith(Memory, StringComparison.Ordinal) || File.Exists(file);
                if (!exists && (p.ReadOnly || !(p.SchemaPolicy?.CreateSchema ?? true)))
                    throw new DbStatementException(String.Concat("The SQLite schema file ", file, " doesn't exist", p.ReadOnly ? " and the Database is read only" : " and the schema policy doesn't create schemas"),
                        null, DbErrorKind.TableMissing, "Init:Schema", null, null, null);
                Schemas[schema] = file;
                if (!exists)
                    msg?.AddMessage(String.Concat("[Sqlite] Creating the schema file ", file), MessageLevels.Info);
            }
            if (Schemas.Count > 10)
                msg?.AddMessage(String.Concat("[Sqlite] ", Schemas.Count.ToString(CultureInfo.InvariantCulture), " schema files in ", folder, ": SQLite attaches at most 10 per connection"), MessageLevels.Warning);
            PrologueText = Text(dialect, (ref DbSqlWriter w, DbDialect d) => d.SessionPrologue(ref w, p));
            String version;
            var c = NewConnection(dialect);
            try
            {
                version = Scalar(c, "SELECT sqlite_version()");
                var json = Scalar(c, "SELECT json_valid('{}')");
                if (json != "1")
                    throw new DbStatementException("The SQLite library has no JSON functions", null, DbErrorKind.Unknown, "Init:Version", null, null, null);
                if (!p.ReadOnly)
                    foreach (var s in Schemas.Keys)
                        Execute(c, String.Concat("PRAGMA ", Quote(s), ".journal_mode = WAL"));
                if (folder.StartsWith(Memory, StringComparison.Ordinal))
                    Keeper = c;
                else
                    Release(c);
            }
            catch
            {
                c.Dispose();
                throw;
            }
            var v = Version.TryParse(version, out var pv) ? pv : new Version(3, 0);
            if (v < new Version(3, 46))
                msg?.AddMessage(String.Concat("[Sqlite] SQLite ", version, " is older than the supported version (3.46+): some statements may fail"), MessageLevels.Warning);
            Capabilities = Default;
            Dialect = dialect;
            Server = new DbServerInfo
            {
                VersionText = version,
                Version = v,
                Flavor = DbServerFlavor.Other,
                Product = "SQLite",
                CharSet = "UTF-8",
                Collation = "BINARY",
                Variables = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase) { ["folder"] = folder },
                Capabilities = Default,
            };
            msg?.AddMessage(String.Concat("[Sqlite] SQLite ", version, " in ", folder, ", schemas ", String.Join(", ", Schemas.Keys)), MessageLevels.Debug);
            await Task.CompletedTask;
        }

        static bool IsSchemaName(String name)
        {
            if (String.IsNullOrEmpty(name) || name.Equals("main", StringComparison.OrdinalIgnoreCase) || name.Equals("temp", StringComparison.OrdinalIgnoreCase))
                return false;
            foreach (var c in name)
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-'))
                    return false;
            return true;
        }

        static String Quote(String name) => String.Concat("\"", name.Replace("\"", "\"\""), "\"");

        static String Literal(String s) => String.Concat("'", s.Replace("'", "''"), "'");

        delegate void Render(ref DbSqlWriter w, DbDialect d);

        static String Text(DbDialect d, Render r)
        {
            var w = new DbSqlWriter(d, 128);
            try
            {
                r(ref w, d);
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        static void Execute(SQLiteConnection c, String sql)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        static String Scalar(SQLiteConnection c, String sql)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        #endregion//Init

        #region Connections

        /// <summary>
        /// A new open connection: extended result codes, the C# functions, the prologue, every schema attached
        /// </summary>
        SQLiteConnection NewConnection(DbDialect d)
        {
            var c = new SQLiteConnection(ConnectionString);
            try
            {
                c.Open();
                c.SetExtendedResultCodes(true);
                SqliteFunctions.Bind(c);
                if (!String.IsNullOrEmpty(PrologueText))
                    Execute(c, PrologueText);
                // the row of the upsert flag's reset (SqliteDbCommand)
                Execute(c, "CREATE TEMP TABLE IF NOT EXISTS swdb_reset (x)");
                Attach(c);
                return c;
            }
            catch
            {
                c.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Attach the schemas the connection doesn't have yet
        /// </summary>
        void Attach(SQLiteConnection c)
        {
            var st = States.GetValue(c, static _ => new ConState());
            var g = Volatile.Read(ref Generation);
            if (st.Generation == g)
                return;
            foreach (var kv in Schemas)
            {
                if (st.Attached.Contains(kv.Key))
                    continue;
                try
                {
                    Execute(c, String.Concat("ATTACH DATABASE ", Literal(kv.Value), " AS ", Quote(kv.Key)));
                }
                catch (SQLiteException ex) when (ex.Message.Contains("already in use", StringComparison.OrdinalIgnoreCase))
                {
                }
                st.Attached.Add(kv.Key);
            }
            st.Generation = g;
        }

        /// <summary>
        /// An ATTACH of the dialect (CreateSchema) ran on a connection: the schema is attached to every other connection before its next use
        /// </summary>
        internal void Attached(SQLiteConnection c, String attachText)
        {
            // ATTACH DATABASE 'file' AS "name"
            var a = attachText.LastIndexOf(" AS ", StringComparison.Ordinal);
            if (a < 0)
                return;
            var name = attachText.Substring(a + 4).Trim().Trim('"').Replace("\"\"", "\"");
            var q = attachText.IndexOf('\'');
            var e = attachText.LastIndexOf('\'');
            if (q < 0 || e <= q)
                return;
            var file = attachText.Substring(q + 1, e - q - 1).Replace("''", "'");
            if (!(Params?.ReadOnly ?? false))
            {
                try
                {
                    Execute(c, String.Concat("PRAGMA ", Quote(name), ".journal_mode = WAL"));
                }
                catch (SQLiteException)
                {
                    // (inside a transaction: the next init sets it)
                }
            }
            States.GetValue(c, static _ => new ConState()).Attached.Add(name);
            if (Schemas.TryAdd(name, file))
                Interlocked.Increment(ref Generation);
            if (Keeper != null)
                lock (Keeper)
                    Attach(Keeper);
        }

        /// <summary>
        /// A failed table rebuild: back to its savepoint (the table is as before)
        /// </summary>
        internal void UndoRebuild(SQLiteConnection c)
        {
            try
            {
                Execute(c, "ROLLBACK TO SAVEPOINT swdb_rebuild; RELEASE SAVEPOINT swdb_rebuild");
            }
            catch (SQLiteException)
            {
                // the savepoint is gone already
            }
        }

        SQLiteConnection Take()
        {
            while (Idle.TryTake(out var c))
            {
                Interlocked.Decrement(ref IdleCount);
                if (c.State == ConnectionState.Open)
                    return c;
                c.Dispose();
            }
            return null;
        }

        void Release(SQLiteConnection c)
        {
            if (Interlocked.Increment(ref IdleCount) > MaxIdle || Disposed)
            {
                Interlocked.Decrement(ref IdleCount);
                c.Dispose();
                return;
            }
            Idle.Add(c);
        }

        volatile bool Disposed;

        /// <summary>
        /// An open connection of the provider's pool (or a new one), attached to every schema
        /// </summary>
        public override ValueTask<DbConnection> OpenConnectionAsync(CancellationToken ct)
        {
            if (ConnectionString == null || Disposed)
                throw new DbUsageException("The SQLite provider isn't initialized (InitAsync) or was disposed", DbUsageRule.Disposed);
            ct.ThrowIfCancellationRequested();
            var c = Take();
            try
            {
                if (c == null)
                    c = NewConnection(Dialect);
                else
                    Attach(c);
            }
            catch (Exception ex)
            {
                c?.Dispose();
                throw new DbStatementException(String.Concat("Can't open the SQLite databases in ", Folder, ": ", ex.Message), ex, DbErrorKind.ConnectionFailed, "Open", null, null, null);
            }
            return ValueTask.FromResult<DbConnection>(c);
        }

        /// <summary>
        /// Back into the provider's pool when the session ended cleanly (keep), no transaction is open and nothing unknown changed; else closed.
        /// Always false: the session never reopens the object itself.
        /// </summary>
        public override ValueTask<bool> CloseConnectionAsync(DbConnection con, bool keep)
        {
            var c = (SQLiteConnection)con;
            var dirty = States.TryGetValue(c, out var st) && st.Dirty;
            if (keep && !dirty && c.State == ConnectionState.Open && c.AutoCommit)
                Release(c);
            else
                c.Dispose();
            return ValueTask.FromResult(false);
        }

        /// <summary>
        /// Settings: the prologue again (PRAGMA values back to the layer's); temp tables, locks, unknown changes: the connection is closed
        /// instead of pooled
        /// </summary>
        public override ValueTask CleanUpAsync(DbConnection con, DbSessionChanges changes, CancellationToken ct)
        {
            var c = (SQLiteConnection)con;
            if (changes == DbSessionChanges.None || c.State != ConnectionState.Open)
                return ValueTask.CompletedTask;
            if ((changes & ~(DbSessionChanges.Settings | DbSessionChanges.IdentityInsert)) != 0)
            {
                States.GetValue(c, static _ => new ConState()).Dirty = true;
                return ValueTask.CompletedTask;
            }
            if ((changes & DbSessionChanges.Settings) != 0 && !String.IsNullOrEmpty(PrologueText))
            {
                try
                {
                    Execute(c, PrologueText);
                }
                catch (Exception ex)
                {
                    Msg?.AddMessage("SQLite session clean up failed, the connection is discarded", ex, MessageLevels.Warning);
                    States.GetValue(c, static _ => new ConState()).Dirty = true;
                    throw;
                }
            }
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// A command of the connection (typed reads by storage class, timeouts, ATTACH handling: see SqliteDbCommand)
        /// </summary>
        public override DbCommand CreateCommand(DbConnection con) => new SqliteDbCommand(((SQLiteConnection)con).CreateCommand(), this);

        /// <summary>
        /// System.Data.SQLite has no batches (statements run one by one in process: no round trips to save)
        /// </summary>
        public override DbBatch CreateBatch(DbConnection con) => throw new NotSupportedException("System.Data.SQLite has no DbBatch: statements run one by one");

        #endregion//Connections

        #region Parameters

        /// <summary>
        /// An unnamed SQLiteParameter (bound by its position to ?n) with the stored form of the value (see SqliteValues); the decimal mode of the
        /// column is kept in SourceColumn for SetParameter
        /// </summary>
        public override void AddParameter<T>(DbParameterCollection target, String name, T value, in DbColumnType type)
        {
            var mode = SqliteValues.Mode(type);
            target.Add(new SQLiteParameter { Value = SqliteValues.ToDb(value, mode), SourceColumn = mode });
        }

        /// <summary>
        /// The new value of a parameter of AddParameter
        /// </summary>
        public override void SetParameter<T>(DbParameter target, T value) => target.Value = SqliteValues.ToDb(value, target.SourceColumn);

        #endregion//Parameters

        #region Errors

        /// <summary>
        /// SQLiteException codes (extended where they tell more): CONSTRAINT_UNIQUE / PRIMARYKEY (2067 / 1555) DuplicateKey, CONSTRAINT_NOTNULL
        /// (1299) NullViolation, CONSTRAINT_FOREIGNKEY (787) ForeignKey, BUSY_SNAPSHOT (517) Serialization, BUSY / LOCKED (the lock wait passed)
        /// LockTimeout, READONLY ReadOnly, CANTOPEN / NOTADB ConnectionFailed, "no such table" TableMissing, "no such column" ColumnMissing,
        /// syntax errors Syntax, "malformed JSON" InvalidJson, TimeoutException (CommandTimeout) CommandTimeout
        /// </summary>
        public override DbErrorKind Classify(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is TimeoutException)
                    return DbErrorKind.CommandTimeout;
                if (e is SQLiteException se)
                    return Classify(se);
                if (e is DbStatementException ds && ds.Kind != DbErrorKind.Unknown)
                    return ds.Kind;
            }
            return DbErrorKind.Unknown;
        }

        internal static DbErrorKind Classify(SQLiteException se)
        {
            var code = se.ErrorCode;
            var m = se.Message ?? "";
            switch (code)
            {
                case 275 when m.Contains("json_valid", StringComparison.Ordinal):
                    return DbErrorKind.InvalidJson;
                case 2067:
                case 1555:
                    return DbErrorKind.DuplicateKey;
                case 1299:
                    return DbErrorKind.NullViolation;
                case 787:
                    return DbErrorKind.ForeignKey;
                case 517:
                    return DbErrorKind.Serialization;
            }
            switch (code & 0xff)
            {
                case 5:
                case 6:
                    return DbErrorKind.LockTimeout;
                case 8:
                    return DbErrorKind.ReadOnly;
                case 14:
                case 26:
                    return DbErrorKind.ConnectionFailed;
                case 13:
                    return DbErrorKind.DataTooLong;
                case 19:
                    if (m.Contains("json_valid", StringComparison.Ordinal))
                        return DbErrorKind.InvalidJson;
                    if (m.Contains("UNIQUE constraint", StringComparison.Ordinal) || m.Contains("PRIMARY KEY", StringComparison.Ordinal))
                        return DbErrorKind.DuplicateKey;
                    if (m.Contains("NOT NULL constraint", StringComparison.Ordinal))
                        return DbErrorKind.NullViolation;
                    if (m.Contains("FOREIGN KEY", StringComparison.Ordinal))
                        return DbErrorKind.ForeignKey;
                    return DbErrorKind.Unknown;
                case 23:
                    return DbErrorKind.Permission;
            }
            if (m.Contains("no such table", StringComparison.OrdinalIgnoreCase) || m.Contains("unknown database", StringComparison.OrdinalIgnoreCase))
                return DbErrorKind.TableMissing;
            if (m.Contains("no such column", StringComparison.OrdinalIgnoreCase) || m.Contains("has no column named", StringComparison.OrdinalIgnoreCase))
                return DbErrorKind.ColumnMissing;
            if (m.Contains("malformed JSON", StringComparison.OrdinalIgnoreCase))
                return DbErrorKind.InvalidJson;
            if (m.Contains("syntax error", StringComparison.OrdinalIgnoreCase) || m.Contains("no such function", StringComparison.OrdinalIgnoreCase))
                return DbErrorKind.Syntax;
            if (m.Contains("readonly database", StringComparison.OrdinalIgnoreCase))
                return DbErrorKind.ReadOnly;
            return DbErrorKind.Unknown;
        }

        #endregion//Errors

        /// <summary>
        /// None: in process multi row INSERTs are the fast path (the core falls back to them)
        /// </summary>
        public override IDbBulkLoader GetBulkLoader() => null;

        /// <summary>
        /// Functions belong to the connection (no catalog of them in every build): EXPLAIN SELECT f(NULL, ..) with the mapping's arity compiles
        /// the call without running it, SQLite rejects an unknown function and a wrong number of arguments while compiling
        /// </summary>
        internal override async ValueTask<String> CheckFunctionAsync(DbSession s, String schema, String name, int arity, String requires, CancellationToken ct)
        {
            var sb = new System.Text.StringBuilder("EXPLAIN SELECT ");
            sb.Append(Dialect.Quote(name)).Append('(');
            for (var i = 0; i < arity; ++i)
                sb.Append(i == 0 ? "NULL" : ", NULL");
            sb.Append(')');
            try
            {
                await DbCatalogQuery.RowsAsync(s, sb.ToString(), [], ct);
                return null;
            }
            catch (DbStatementException ex)
            {
                var msg = (ex.InnerException ?? ex).Message;
                if (msg.Contains("no such function", StringComparison.OrdinalIgnoreCase))
                    return String.Concat("the function \"", name, "\" doesn't exist on the connection (built in, an extension or bound by the provider)");
                if (msg.Contains("wrong number of arguments", StringComparison.OrdinalIgnoreCase))
                    return String.Concat("the function \"", name, "\" doesn't take ", arity.ToString(CultureInfo.InvariantCulture), " arguments");
                return String.Concat("the function \"", name, "\" can't be called: ", msg);
            }
        }

        /// <summary>
        /// Close every pooled connection (and the keeper of an in memory folder: its databases are gone)
        /// </summary>
        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            while (Idle.TryTake(out var c))
                c.Dispose();
            Keeper?.Dispose();
            Keeper = null;
            return ValueTask.CompletedTask;
        }

#if DEBUG
        /// <summary>
        /// Debug only: state
        /// </summary>
        public override String ToString() => String.Concat("SqliteDbProvider ", ConnectionString == null ? "not initialized" : String.Concat("in ", Folder), Server == null ? "" : String.Concat(", ", Server.ToText()));
#endif//DEBUG
    }
}
