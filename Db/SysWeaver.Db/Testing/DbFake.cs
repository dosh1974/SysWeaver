using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db.Testing
{
    /// <summary>
    /// Unit testing code that uses the db, without a server: a Database on a <see cref="DbFakeProvider"/> (no connection, results from a script).
    /// The real dialect renders the SQL (so tests see exactly the text that would run), the script decides the results.
    /// Database / DbSession / RunAsync run their real code paths (statement cache, transactions, retries), only the server is replaced.
    /// <code>
    /// var script = new DbFakeScript();
    /// script.When("Users", DbStatementKind.Select).Returns(new DbUser { Id = 1, UserName = "bob" });   // by table + kind: any dialect
    /// script.When("Users", DbStatementKind.Update).Affects(1);
    /// var db = DbFake.Start(script, new MySqlDbProvider());      // the real provider is only the dialect source: never initialized, nothing opened
    ///
    /// await using (var s = await db.OpenAsync())                   // or: the code under test, given this Database instead of Database.Start(p)
    /// {
    ///     var u = await s.FirstOrDefaultAsync&lt;DbUser&gt;(x => x.UserName == "bob");
    ///     u.NickName = "Bobby";
    ///     await s.UpdateAsync(u, x => x.NickName);
    /// }
    ///
    /// Assert.AreEqual(2, script.Executed.Count);
    /// Assert.IsTrue(script.Executed[1].Values.Contains("Bobby"));   // DbFake turns DbParams.LogValues on: values are visible to the test
    /// </code>
    /// Schema: ensure / adoption read the declared definitions as if the tables existed exactly as declared (no catalog queries).
    /// Time: DbParams.Time drives every clock read, pass a fake TimeProvider in p to test maintenance / retries; DbRunOptions.RetryDelayMs = 0
    /// retries without waiting.
    /// For behaviour that depends on the server (locking, real SQL semantics) use integration tests against a container,
    /// with db.Diagnostics.Capture() for assertions (AssertMaxStatements, Snapshot).
    /// </summary>
    public static class DbFake
    {
        /// <summary>
        /// Start a fake Database: Database.Start(new DbFakeProvider(script, dialectSource, caps), p, msg). Without params: the defaults with
        /// DbParams.LogValues on; params given are used as they are (their LogValues decides, so masking can be tested).
        /// The fake renders with the dialect of a real provider (DbFake.Start(script, new MySqlDbProvider()) / new PostgreSqlDbProvider()): it
        /// asks the provider for its dialect (CreateDialect with caps) and NEVER calls InitAsync / DisposeAsync on it (rule: a provider
        /// constructor opens nothing, so creating one only to borrow its dialect costs nothing). MariaDb is a capability profile of MySql: pass
        /// new MySqlDbProvider() with caps whose Flavor is DbServerFlavor.MariaDb.
        /// </summary>
        /// <param name="script">The scripted results (and the record of what ran)</param>
        /// <param name="dialectSource">The real provider whose dialect renders the SQL (only its Name, CreateDialect, DefaultCapabilities and Classify are used)</param>
        /// <param name="caps">The capability profile to render for (null = the provider's declared default profile), ex: IdentityContiguous = false
        /// to test the one-insert-per-row identity path</param>
        /// <param name="msg">Optional message host (statement logging, warnings)</param>
        /// <param name="p">Optional params (AutoEnsure, Time ...), null = defaults with LogValues on</param>
        public static Database Start(DbFakeScript script, DbProvider dialectSource, DbCapabilities caps = null, IMessageHost msg = null, DbParams p = null)
        {
            ArgumentNullException.ThrowIfNull(script);
            ArgumentNullException.ThrowIfNull(dialectSource);
            p ??= new DbParams { Provider = dialectSource.Name, LogValues = true };
            p.Provider ??= dialectSource.Name;
            return Database.Start(new DbFakeProvider(script, dialectSource, caps, p), p, msg);
        }

        /// <summary>
        /// Start a fake Database for a provider given by NAME ("MySql", "PostgreSql"), resolved through <see cref="DbProviders"/> (provider
        /// packages are loaded like Database.Start(p) does): no provider type in the test. The provider is created only as the dialect source
        /// (never initialized), with its declared default capabilities.
        /// <code>
        /// var db = DbFake.Start("PostgreSql");                                  // an empty script: no rows / 0 affected
        /// var db = DbFake.Start("MySql", script, p => p.AutoEnsure = false);
        /// </code>
        /// An unknown name throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.UnknownProvider"/>) listing the registered names.
        /// </summary>
        /// <param name="provider">The registered provider name</param>
        /// <param name="script">The scripted results, null = a new empty script (reach it through ((DbFakeProvider)db.Provider).Script)</param>
        /// <param name="configure">Adjust the params before the start (they start as defaults with LogValues on; frozen afterwards)</param>
        public static Database Start(String provider, DbFakeScript script = null, Action<DbParams> configure = null)
        {
            ArgumentException.ThrowIfNullOrEmpty(provider);
            var source = DbProviders.Create(new DbParams { Provider = provider });
            if (source is DbFakeProvider f)
                source = f.Source;
            var p = new DbParams { Provider = source.Name, LogValues = true };
            configure?.Invoke(p);
            return Start(script ?? new DbFakeScript(), source, null, null, p);
        }
    }

    /// <summary>
    /// The provider behind DbFake (public: pass it to Database.Start yourself to combine it with other params or a message host).
    /// - No connection: OpenConnectionAsync returns null and every statement is answered by the <see cref="DbFakeScript"/> (for a fake the core
    ///   executes through the provider, never through ADO.NET). CreateCommand / CreateBatch / AddParameter / SetParameter are never called.
    /// - InitAsync completes at once: Server = the dialect source's default version, Capabilities = the caps passed in (null = its default profile).
    /// - The dialect source (a real provider, never initialized or disposed by the fake) renders every statement with those caps (CreateDialect).
    /// - Schema: the catalog reports every bound table as existing exactly as declared (Actual = Declared types, no adoption differences). DDL
    ///   from EnsureAsync / partition maintenance is NOT executed, it is recorded as Ddl events (DbFakeScript.Events).
    /// - Upsert results: Affects(1) = inserted, Affects(2) = updated (a fake only convention, the same on every dialect: real servers report
    ///   these counts their own way and the core normalizes them, the fake answers in the normalized form).
    /// - Classify maps a DbFakeResult.Throws(kind) failure back to that kind, so retries and DuplicateKey handling run their real code.
    /// - No native bulk loader (GetBulkLoader returns null: bulk writes take the Statements path).
    /// </summary>
    public sealed class DbFakeProvider : DbProvider
    {
        /// <summary>
        /// A fake provider
        /// </summary>
        /// <param name="script">The scripted results (and the record of what ran)</param>
        /// <param name="dialectSource">The real provider whose dialect renders the SQL (not initialized, not disposed by the fake)</param>
        /// <param name="caps">The capability profile to render for (null = the dialect source's declared default profile)</param>
        public DbFakeProvider(DbFakeScript script, DbProvider dialectSource, DbCapabilities caps = null) : this(script, dialectSource, caps, null)
        {
        }

        internal DbFakeProvider(DbFakeScript script, DbProvider dialectSource, DbCapabilities caps, DbParams p)
        {
            ArgumentNullException.ThrowIfNull(script);
            ArgumentNullException.ThrowIfNull(dialectSource);
            TheScript = script;
            Source = dialectSource;
            Caps = caps ?? dialectSource.DefaultCapabilities;
            Dialect = dialectSource.CreateDialect(Caps, p);
        }

        readonly DbFakeScript TheScript;

        /// <summary>
        /// The real provider the dialect comes from (never initialized or disposed by the fake)
        /// </summary>
        internal readonly DbProvider Source;

        readonly DbCapabilities Caps;

        DbFakeSchemaReader TheReader;

        /// <summary>
        /// The script this provider answers from
        /// </summary>
        public DbFakeScript Script => TheScript;

        /// <summary>
        /// The provider name of the faked dialect ("MySql", "PostgreSql"), so [DbProviderOption] / [DbType(Provider = ...)] apply as in production
        /// </summary>
        public override String Name => Source.Name;

        /// <summary>
        /// The real dialect of the faked provider for caps
        /// </summary>
        public override DbDialect CreateDialect(DbCapabilities caps, DbParams p) => Source.CreateDialect(caps ?? Caps, p);

        /// <summary>
        /// The caps passed to the constructor, or the faked provider's declared default profile
        /// </summary>
        public override DbCapabilities DefaultCapabilities => Caps;

        /// <summary>
        /// A descriptive text only ("fake:MySql"), never used to connect
        /// </summary>
        public override String BuildConnectionString(DbParams p, bool withSchema) => String.Concat("fake:", Source.Name);

#if DEBUG
        /// <summary>
        /// Debug only: the faked provider and the dialect
        /// </summary>
        public override String ToString() => String.Concat("fake:", Source.Name, " (", Dialect?.ToString(), ")");
#endif//DEBUG

        /// <summary>
        /// A catalog that reports every bound table as existing exactly as declared
        /// </summary>
        public override DbSchemaReader SchemaReader => TheReader ??= new DbFakeSchemaReader();

        /// <summary>
        /// Completes at once (no server): sets Server and Capabilities
        /// </summary>
        public override ValueTask InitAsync(DbParams p, IMessageHost msg, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Capabilities = Caps;
            Server = new DbServerInfo
            {
                Product = String.Concat("fake ", Source.Name),
                VersionText = "fake",
                Version = new Version(0, 0),
                Capabilities = Caps,
            };
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// No connection: returns null (statements are answered by the script)
        /// </summary>
        public override ValueTask<DbConnection> OpenConnectionAsync(CancellationToken ct) => ValueTask.FromResult<DbConnection>(null);

        /// <summary>
        /// Records the clean up (the changes) in the script (<see cref="DbFakeScript.CleanUps"/>), so the session state contract is testable
        /// without a server; nothing to undo
        /// </summary>
        public override ValueTask CleanUpAsync(DbConnection con, DbSessionChanges changes, CancellationToken ct)
        {
            TheScript.AddCleanUp(changes);
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Never called for a fake (throws NotSupportedException)
        /// </summary>
        public override DbCommand CreateCommand(DbConnection con) => throw new NotSupportedException("DbFakeProvider has no commands: statements are answered by the script");

        /// <summary>
        /// Never called for a fake (throws NotSupportedException)
        /// </summary>
        public override DbBatch CreateBatch(DbConnection con) => throw new NotSupportedException("DbFakeProvider has no batches: statements are answered by the script");

        /// <summary>
        /// Never called for a fake (throws NotSupportedException)
        /// </summary>
        public override void AddParameter<T>(DbParameterCollection target, String name, T value, in DbColumnType type) => throw new NotSupportedException("DbFakeProvider has no parameters");

        /// <summary>
        /// Never called for a fake (throws NotSupportedException)
        /// </summary>
        public override void SetParameter<T>(DbParameter target, T value) => throw new NotSupportedException("DbFakeProvider has no parameters");

        /// <summary>
        /// The kind a scripted failure was created with (DbFakeResult.Throws), Unknown for anything else
        /// </summary>
        public override DbErrorKind Classify(Exception ex) => ex is DbFakeServerException f ? f.Kind : DbErrorKind.Unknown;

        /// <summary>
        /// No native loader: returns null (bulk writes use Statements)
        /// </summary>
        public override IDbBulkLoader GetBulkLoader() => null;

        /// <summary>
        /// Nothing to dispose
        /// </summary>
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>
        /// Answer one statement from the script (the fake "server"): waits at a matching gate, records the statement (Executed and Events,
        /// also when it fails), then returns the scripted result or throws the scripted failure
        /// </summary>
        internal async ValueTask<DbFakeAnswer> ExecuteAsync(DbSession s, DbStatement st, DbParamValues values, DbFakeExpect expect, String caller, CancellationToken ct)
        {
            var script = TheScript;
            var cmp = s.TheDb.Dialect.IdentifierComparer;
            var gate = script.TakeGate(st, cmp);
            if (gate != null)
                await gate.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            var rule = script.Match(st, cmp);
            var snap = script.RecordStatements ? DbSnapshots.Create(st, values, s.TheDb.LogValues) : null;
            if (rule == null && script.Strict)
            {
                var msg = String.Concat("DbFakeScript.Strict: no rule matches ", st.Kind.ToString(), " on ", st.Table?.Name ?? "(no table)");
                script.Record(s, st, snap, 0, msg, caller);
                throw new DbFakeServerException(msg, DbErrorKind.Unknown);
            }
            if (rule != null && rule.Failure.HasValue)
            {
                var kind = rule.Failure.Value;
                var msg = String.Concat("DbFakeScript: scripted ", kind.ToString(), " failure");
                script.Record(s, st, snap, 0, msg, caller);
                throw new DbFakeServerException(msg, kind);
            }
            var answer = new DbFakeAnswer();
            if (rule == null)
            {
                if (expect == DbFakeExpect.Scalar)
                    answer.Reader = DbFakeReader.DefaultScalar();
            }
            else if (rule.RowSource != null)
            {
                answer.Reader = rule.RowSource.CreateReader();
                answer.Affected = rule.RowSource.Count;
            }
            else if (rule.HasScalar)
                answer.Reader = DbFakeReader.Scalar(rule.ScalarValue, rule.ScalarType);
            else if (rule.HasAffects)
            {
                answer.Affected = rule.AffectedRows;
                answer.LastInsertId = rule.LastInsertId;
                if (expect != DbFakeExpect.NonQuery && rule.LastInsertId != 0)
                    answer.Reader = DbFakeReader.Scalar(rule.LastInsertId, typeof(long));
            }
            if (answer.Reader != null)
                answer.Reader.Affected = answer.Affected;
            script.Record(s, st, snap, answer.Reader?.RowCount ?? answer.Affected, null, caller);
            return answer;
        }

        /// <summary>
        /// Record a transaction life cycle / DDL event (Begin, Commit, Rollback, Savepoint, Retry, Ddl)
        /// </summary>
        internal void Event(DbEventKind kind, DbSession s, DbStatement st, DbTxMode? mode, String caller)
            => TheScript.RecordEvent(kind, s, st == null || !TheScript.RecordStatements ? null : DbSnapshots.Create(st, null, false), mode, caller);
    }

    /// <summary>
    /// What the core asks the fake for (shapes the default answer of an unmatched statement)
    /// </summary>
    internal enum DbFakeExpect : byte
    {
        NonQuery,
        Rows,
        Scalar,
    }

    /// <summary>
    /// The fake's answer to one statement
    /// </summary>
    internal sealed class DbFakeAnswer
    {
        public DbFakeReader Reader;
        public long Affected;
        public long LastInsertId;
    }

    /// <summary>
    /// One pipelined round trip the core sent to the fake (<see cref="DbFakeScript.Batches"/>)
    /// </summary>
    public readonly struct DbFakeBatch
    {
        internal DbFakeBatch(int statements, bool begin, bool commit, bool failed)
        {
            Statements = statements;
            Begin = begin;
            Commit = commit;
            Failed = failed;
        }

        /// <summary>
        /// The statements of the batch that ran (a failed batch stops at the failing statement, which is counted)
        /// </summary>
        public int Statements { get; }

        /// <summary>
        /// A pending BEGIN travelled as the first command of the batch
        /// </summary>
        public bool Begin { get; }

        /// <summary>
        /// The batch ended with the COMMIT of its transaction (not sent when a statement failed)
        /// </summary>
        public bool Commit { get; }

        /// <summary>
        /// A statement of the batch failed (the later ones didn't run)
        /// </summary>
        public bool Failed { get; }

#if DEBUG
        /// <summary>
        /// Debug only: the statement count and the flags
        /// </summary>
        public override String ToString() => String.Concat(Begin ? "BEGIN + " : "", Statements.ToString(), " statements", Commit ? " + COMMIT" : "", Failed ? " (failed)" : "");
#endif//DEBUG
    }

    /// <summary>
    /// A failure the fake "server" reports (DbFakeResult.Throws, Strict): classified back to its kind by DbFakeProvider.Classify
    /// </summary>
    internal sealed class DbFakeServerException : Exception
    {
        public DbFakeServerException(String message, DbErrorKind kind) : base(message) => Kind = kind;

        public readonly DbErrorKind Kind;
    }

    /// <summary>
    /// The fake catalog: every bound table exists exactly as declared
    /// </summary>
    internal sealed class DbFakeSchemaReader : DbSchemaReader
    {
        static DbTableInfo Info(DbTable t)
        {
            var def = t.Def;
            var cols = new List<DbColumnInfo>(def.Columns.Count);
            var pk = new List<String>(def.PrimaryKey.Count);
            foreach (var k in def.PrimaryKey)
                pk.Add(k.Name);
            foreach (var c in def.Columns)
                cols.Add(new DbColumnInfo { Name = c.Name, Ordinal = cols.Count + 1, Type = c.Type, Nullable = c.Nullable, Identity = c.Identity, PrimaryKey = pk.Contains(c.Name), ClrType = c.Member.UnderlyingType });
            var ixs = new List<DbIndexInfo>(def.Indices?.Count ?? 0);
            if (def.Indices != null)
                foreach (var ix in def.Indices)
                    ixs.Add(new DbIndexInfo { Name = ix.Name, Columns = ix.Columns, Unique = ix.Unique, FullText = ix.FullText, Method = ix.Method, Where = ix.Where });
            return new DbTableInfo { Ref = t.Ref, Kind = DbTableKind.Table, Columns = cols, PrimaryKey = pk, Indices = ixs };
        }

        public override ValueTask<IReadOnlyDictionary<String, DbTableInfo>> ReadAsync(DbSession s, String schema, IReadOnlyCollection<String> tables, bool stats, CancellationToken ct)
        {
            var cmp = s.Dialect.IdentifierComparer;
            var r = new Dictionary<String, DbTableInfo>(cmp);
            var want = new HashSet<String>(tables, cmp);
            foreach (var t in s.Db.BoundTables)
                if (cmp.Equals(t.Schema ?? "", schema ?? "") && want.Contains(t.Name) && !r.ContainsKey(t.Name))
                    r.Add(t.Name, Info(t));
            return ValueTask.FromResult<IReadOnlyDictionary<String, DbTableInfo>>(r);
        }

        public override ValueTask<IReadOnlyList<DbTableSummary>> ListTablesAsync(DbSession s, String schema, String likePattern, bool stats, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<DbTableSummary>>(Array.Empty<DbTableSummary>());

        public override ValueTask<IReadOnlyList<DbSchemaSummary>> ListSchemasAsync(DbSession s, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<DbSchemaSummary>>(Array.Empty<DbSchemaSummary>());

        public override ValueTask<IReadOnlyList<String>> ListDatabasesAsync(DbSession s, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<String>>(Array.Empty<String>());
    }

    /// <summary>
    /// Scripted results, matched in order of registration: When(table, kind) against the statement's main table (DbStatement.Table, compared
    /// with the dialect's identifier comparer) and DbStatement.Kind, WhenSql against the statement text (substring). The first rule that
    /// matches and has uses left (Times) answers.
    /// Unmatched statements return no rows / 0 affected (a scalar read gets the default value of its type), or throw
    /// <see cref="DbStatementException"/> when Strict.
    /// </summary>
    /// <remarks>
    /// Lifetime: one per test (create it, register the rules, hand it to <see cref="DbFake.Start(DbFakeScript, DbProvider, DbCapabilities, IMessageHost, DbParams)"/>, assert on <see cref="Executed"/> / <see cref="Events"/>
    /// afterwards). Register all rules BEFORE the code under test runs. Thread safety: statements may run concurrently (matching and recording are
    /// synchronized), but register rules from one thread. Relation: rules are <see cref="DbFakeResult"/> objects; the recorded statements are
    /// <see cref="DbSqlSnapshot"/> / <see cref="DbStatementRecord"/> (the same types production diagnostics use).
    /// </remarks>
    public sealed class DbFakeScript
    {
        readonly Object Sync = new();
        readonly List<DbFakeResult> Rules = new();
        readonly List<DbFakeGate> Gates = new();
        readonly List<DbSqlSnapshot> TheExecuted = new();
        readonly List<DbStatementKind> ExecutedKinds = new();
        readonly List<DbStatementRecord> TheEvents = new();
        readonly List<DbSessionChanges> TheCleanUps = new();
        readonly List<DbFakeBatch> TheBatches = new();

        /// <summary>
        /// The pipelined round trips (one DbBatch each on a real server: bulk chunks of InsertManyAsync / InsertIgnoreManyAsync /
        /// UpsertManyAsync), in order. Their statements are ALSO in <see cref="Executed"/> / <see cref="Events"/> (a BEGIN / COMMIT sent with the
        /// batch as Begin / Commit events). Statements that run on their own are not listed here.
        /// </summary>
        public IReadOnlyList<DbFakeBatch> Batches
        {
            get
            {
                lock (Sync)
                    return TheBatches.ToArray();
            }
        }

        internal void RecordBatch(DbFakeBatch b)
        {
            if (!RecordStatements)
                return;
            lock (Sync)
                TheBatches.Add(b);
        }

        /// <summary>
        /// Throw <see cref="DbStatementException"/> (Kind Unknown, the fake is the "server") on statements no rule matches (default false: no
        /// rows / 0 affected)
        /// </summary>
        public bool Strict { get; set; }

        /// <summary>
        /// Record the executed statements, events, batches and clean ups (default true). False keeps nothing (Executed, Events, Batches, Last,
        /// Count stay empty, no value snapshots): for benchmarks of the library's own cost, where the recording (a value snapshot per statement,
        /// lists that grow per operation) would be most of the work.
        /// </summary>
        public bool RecordStatements { get; set; } = true;

        /// <summary>
        /// Match by table and statement kind (dialect independent: the same test passes with any dialect source)
        /// </summary>
        public DbFakeResult When(String table, DbStatementKind kind)
        {
            ArgumentException.ThrowIfNullOrEmpty(table);
            var r = new DbFakeResult(table, kind, null);
            lock (Sync)
                Rules.Add(r);
            return r;
        }

        /// <summary>
        /// Match by SQL text (dialect specific: for testing raw SQL)
        /// </summary>
        public DbFakeResult WhenSql(String sqlContains)
        {
            ArgumentException.ThrowIfNullOrEmpty(sqlContains);
            var r = new DbFakeResult(null, default, sqlContains);
            lock (Sync)
                Rules.Add(r);
            return r;
        }

        /// <summary>
        /// Every statement that was executed, in order (snapshots with values)
        /// </summary>
        public IReadOnlyList<DbSqlSnapshot> Executed
        {
            get
            {
                lock (Sync)
                    return TheExecuted.ToArray();
            }
        }

        /// <summary>
        /// Everything that happened, in order: statements, recorded DDL, AND the transaction life cycle (Begin, Commit, Rollback, Savepoint, Retry
        /// of a RunAsync attempt), Kind tells them apart. For asserting transaction behaviour: "the deadlock was retried once, then committed".
        /// </summary>
        public IReadOnlyList<DbStatementRecord> Events
        {
            get
            {
                lock (Sync)
                    return TheEvents.ToArray();
            }
        }

        /// <summary>
        /// The session clean ups the core asked for (the changes of each session disposed with changes), in order
        /// </summary>
        internal IReadOnlyList<DbSessionChanges> CleanUps
        {
            get
            {
                lock (Sync)
                    return TheCleanUps.ToArray();
            }
        }

        /// <summary>
        /// The last executed statement (the last entry of <see cref="Executed"/>), null when nothing ran yet
        /// </summary>
        public DbSqlSnapshot Last
        {
            get
            {
                lock (Sync)
                    return TheExecuted.Count == 0 ? null : TheExecuted[^1];
            }
        }

        /// <summary>
        /// The number of executed statements of a kind (DbStatement.Kind, the same classification When(table, kind) matches on)
        /// </summary>
        public int Count(DbStatementKind kind)
        {
            var n = 0;
            lock (Sync)
                foreach (var k in ExecutedKinds)
                    if (k == kind)
                        ++n;
            return n;
        }

        /// <summary>
        /// The number of recorded events of a kind (Begin, Commit, Rollback, Savepoint, Retry, Ddl ... see <see cref="Events"/>)
        /// </summary>
        public int Count(DbEventKind kind)
        {
            var n = 0;
            lock (Sync)
                foreach (var e in TheEvents)
                    if (e.Kind == kind)
                        ++n;
            return n;
        }

        /// <summary>
        /// Hold the next statement that matches (table, kind): it waits inside the fake "server" until the gate is released, so tests can
        /// observe a statement in flight (ConcurrentUse, Active statements, timeouts, cancellation). The held statement then gets its normal
        /// scripted result. One gate holds one statement; register it before the code under test runs.
        /// <code>
        /// var gate = script.Hold("Users", DbStatementKind.Update);
        /// var t = s.UpdateAsync(u);
        /// await gate.Entered;                       // the update is executing now
        /// ...                                       // assert: another call on s throws DbUsageException(ConcurrentUse)
        /// gate.Release();
        /// await t;
        /// </code>
        /// </summary>
        /// <param name="table">The main table of the statement (compared with the dialect's identifier comparer)</param>
        /// <param name="kind">The statement kind</param>
        public DbFakeGate Hold(String table, DbStatementKind kind)
        {
            ArgumentException.ThrowIfNullOrEmpty(table);
            var g = new DbFakeGate(table, kind);
            lock (Sync)
                Gates.Add(g);
            return g;
        }

        internal DbFakeGate TakeGate(DbStatement st, StringComparer cmp)
        {
            lock (Sync)
            {
                if (Gates.Count == 0)
                    return null;
                for (var i = 0; i < Gates.Count; ++i)
                {
                    var g = Gates[i];
                    if (g.Kind == st.Kind && st.Table != null && cmp.Equals(g.Table, st.Table.Name))
                    {
                        Gates.RemoveAt(i);
                        return g;
                    }
                }
            }
            return null;
        }

        internal DbFakeResult Match(DbStatement st, StringComparer cmp)
        {
            lock (Sync)
                foreach (var r in Rules)
                    if (r.Matches(st, cmp) && r.Use())
                        return r;
            return null;
        }

        internal void Record(DbSession s, DbStatement st, DbSqlSnapshot snap, long rows, String error, String caller)
        {
            if (!RecordStatements)
                return;
            var rec = new DbStatementRecord
            {
                Time = s.TheDb.Now(),
                StatementId = st.Id,
                Caller = caller,
                Rows = rows,
                Error = error,
                Kind = DbEventKind.Statement,
                SessionId = s.SessionId,
                Sql = snap,
                Mode = s.TxModeOrNull,
                Attempt = s.Attempt,
            };
            lock (Sync)
            {
                TheExecuted.Add(snap);
                ExecutedKinds.Add(st.Kind);
                TheEvents.Add(rec);
            }
        }

        internal void RecordEvent(DbEventKind kind, DbSession s, DbSqlSnapshot snap, DbTxMode? mode, String caller)
        {
            if (!RecordStatements)
                return;
            var rec = new DbStatementRecord
            {
                Time = s.TheDb.Now(),
                StatementId = null,
                Caller = caller,
                Kind = kind,
                SessionId = s.SessionId,
                Sql = snap,
                Mode = mode,
                Attempt = s.Attempt,
            };
            lock (Sync)
                TheEvents.Add(rec);
        }

        internal void AddCleanUp(DbSessionChanges changes)
        {
            if (!RecordStatements)
                return;
            lock (Sync)
                TheCleanUps.Add(changes);
        }

#if DEBUG
        /// <summary>
        /// Debug only: rules, executed statements and events
        /// </summary>
        public override String ToString()
        {
            lock (Sync)
                return String.Concat(Rules.Count.ToString(), " rules, ", TheExecuted.Count.ToString(), " executed, ", TheEvents.Count.ToString(), " events", Strict ? ", strict" : "");
        }
#endif//DEBUG
    }

    /// <summary>
    /// A gate created by <see cref="DbFakeScript.Hold"/>: the matching statement waits until <see cref="Release"/> is called.
    /// </summary>
    /// <remarks>
    /// Thread safe (the statement waits on another flow than the test). Cancellation of the held statement (its CancellationToken) ends the wait
    /// with an OperationCanceledException, as with a real server.
    /// </remarks>
    public sealed class DbFakeGate
    {
        internal DbFakeGate(String table, DbStatementKind kind)
        {
            Table = table;
            Kind = kind;
        }

        internal readonly String Table;
        internal readonly DbStatementKind Kind;
        readonly TaskCompletionSource TheEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Completes when a matching statement reached the gate and is waiting
        /// </summary>
        public Task Entered => TheEntered.Task;

        /// <summary>
        /// Let the held statement continue (and every later one: a released gate holds nothing). Calling it again does nothing.
        /// </summary>
        public void Release() => Released.TrySetResult();

        internal async ValueTask WaitAsync(CancellationToken ct)
        {
            TheEntered.TrySetResult();
            await Released.Task.WaitAsync(ct);
        }

#if DEBUG
        /// <summary>
        /// Debug only: what the gate holds and its state
        /// </summary>
        public override String ToString() => String.Concat("Hold ", Kind.ToString(), " on ", Table, TheEntered.Task.IsCompleted ? ", entered" : "", Released.Task.IsCompleted ? ", released" : "");
#endif//DEBUG
    }

    /// <summary>
    /// What a matched statement returns
    /// </summary>
    /// <remarks>
    /// Created by <see cref="DbFakeScript.When"/> / <see cref="DbFakeScript.WhenSql"/>; every method returns the same object so a rule reads as one
    /// line (<c>script.When("Users", DbStatementKind.Select).Returns(row).Times(1)</c>). Not thread safe while being configured.
    /// </remarks>
    public sealed class DbFakeResult
    {
        internal DbFakeResult(String table, DbStatementKind kind, String sql)
        {
            Table = table;
            Kind = kind;
            Sql = sql;
        }

        readonly String Table;
        readonly DbStatementKind Kind;
        readonly String Sql;
        int Remaining = -1;

        internal DbFakeRowSource RowSource;
        internal bool HasScalar;
        internal Object ScalarValue;
        internal Type ScalarType;
        internal bool HasAffects;
        internal long AffectedRows;
        internal long LastInsertId;
        internal DbErrorKind? Failure;

        /// <summary>
        /// Rows, mapped back through the same row readers production uses
        /// </summary>
        public DbFakeResult Returns<T>(params T[] rows)
        {
            RowSource = new DbFakeRowSource<T>(rows ?? Array.Empty<T>());
            return this;
        }

        /// <summary>
        /// A single value (scalars, counts, EXISTS)
        /// </summary>
        public DbFakeResult ReturnsScalar<T>(T value)
        {
            HasScalar = true;
            ScalarValue = value;
            ScalarType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return this;
        }

        /// <summary>
        /// Rows affected (and the generated id of an insert). For an upsert: 1 = inserted, 2 = updated.
        /// </summary>
        public DbFakeResult Affects(long rows, long lastInsertId = 0)
        {
            HasAffects = true;
            AffectedRows = rows;
            LastInsertId = lastInsertId;
            return this;
        }

        /// <summary>
        /// Fail like the server would: the statement throws <see cref="DbStatementException"/> with that Kind (ex: DbErrorKind.Deadlock to test
        /// retries, DuplicateKey to test conflict handling, PartitionMissing)
        /// </summary>
        public DbFakeResult Throws(DbErrorKind kind)
        {
            Failure = kind;
            return this;
        }

        /// <summary>
        /// Only the first n matches use this result
        /// </summary>
        public DbFakeResult Times(int n)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(n);
            Remaining = n;
            return this;
        }

        internal bool Matches(DbStatement st, StringComparer cmp)
        {
            if (Sql != null)
                return st.Text.Contains(Sql, StringComparison.Ordinal);
            return st.Kind == Kind && st.Table != null && cmp.Equals(Table, st.Table.Name);
        }

        /// <summary>
        /// Consume one use (called under the script's lock), false when used up
        /// </summary>
        internal bool Use()
        {
            if (Remaining < 0)
                return true;
            if (Remaining == 0)
                return false;
            --Remaining;
            return true;
        }

#if DEBUG
        /// <summary>
        /// Debug only: what the rule matches and answers
        /// </summary>
        public override String ToString() => String.Concat(Sql != null ? "WhenSql(\"" + Sql + "\")" : String.Concat("When(", Table, ", ", Kind.ToString(), ")"),
            RowSource != null ? " Returns " + RowSource.Count.ToString() + " rows" : "", HasScalar ? " ReturnsScalar " + (ScalarValue?.ToString() ?? "null") : "",
            HasAffects ? String.Concat(" Affects ", AffectedRows.ToString(), LastInsertId != 0 ? ", id " + LastInsertId.ToString() : "") : "",
            Failure.HasValue ? " Throws " + Failure.Value.ToString() : "", Remaining >= 0 ? " Times " + Remaining.ToString() : "");
#endif//DEBUG
    }

    /// <summary>
    /// The rows of a Returns rule: one column per mapped member of the row type (column names of its map)
    /// </summary>
    internal abstract class DbFakeRowSource
    {
        public abstract int Count { get; }
        public abstract DbFakeReader CreateReader();
    }

    internal sealed class DbFakeRowSource<T> : DbFakeRowSource
    {
        readonly T[] Rows;

        public DbFakeRowSource(T[] rows) => Rows = rows;

        public override int Count => Rows.Length;

        public override DbFakeReader CreateReader()
        {
            var map = DbTypeMap<T>.Instance;
            map.ThrowIfInvalid();
            var ms = map.Members;
            var names = new String[ms.Count];
            var types = new Type[ms.Count];
            for (var i = 0; i < names.Length; ++i)
            {
                names[i] = ms[i].Column;
                types[i] = ms[i].UnderlyingType;
            }
            var data = new Object[Rows.Length][];
            for (var r = 0; r < Rows.Length; ++r)
            {
                var row = new Object[names.Length];
                Object boxed = Rows[r];
                for (var i = 0; i < names.Length; ++i)
                    row[i] = ms[i].GetBoxed(boxed);
                data[r] = row;
            }
            return new DbFakeReader(names, types, data);
        }
    }
}
