using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

// Caller info: every operation takes [CallerFilePath] / [CallerLineNumber] as trailing optional parameters.
// They cost nothing (compile time constants) and give:
// - statement tags: "/* UserManagerService.cs:1078 */ SELECT ..." in processlist / slow logs / pg_stat_activity
// - per call site stats and "recent statements" entries pointing at the source line
// - exceptions that say where the statement came from
// Callers never pass them explicitly.

namespace SysWeaver.Db
{
    /// <summary>
    /// A session = one pooled physical connection + optional transaction.
    ///
    /// THE RULES (short version):
    /// 1. Open, use, dispose: "await using var s = await db.OpenAsync();" in the method that does the work. Keep sessions short, a session holds a pooled connection.
    /// 2. One operation at a time: never share a session between threads / Task.WhenAll, and don't run another statement on it while a cursor or
    ///    stream is open. Both throw <see cref="DbUsageException"/> (<see cref="DbUsageRule.ConcurrentUse"/>) IMMEDIATELY (always on, not only in
    ///    debug) with the call site that holds the session.
    ///    Parallel work = one session per task.
    ///    Reading and writing at the same time (process 50M rows, update some) = TWO sessions: one holds the cursor, the other writes:
    ///      await using var read = await db.OpenAsync(); await using var write = await db.OpenAsync();
    ///      await using var c = await read.CursorAsync(big.As&lt;Small&gt;()); while (await c.ReadAsync()) await write.UpdateAsync(...);
    /// 3. Without a transaction every statement commits on its own. With BeginAsync: no CommitAsync = rollback on dispose.
    /// 4. Session state you change (temp tables, SetSessionAsync, locks, raw connection use) is undone when THIS session is disposed, so dispose
    ///    pays for it, not the next user of the pooled connection (and an unchanged session costs nothing). A session disposed while still in a
    ///    transaction, with an open reader, or whose clean up failed, is closed instead of being returned to the pool.
    ///
    /// Conventions of every operation:
    /// - Table first, then the row / target, then the query, then options, then the CancellationToken.
    /// - Single row and multi row writes have different names: InsertAsync / InsertIgnoreAsync / UpsertAsync take ONE row,
    ///   InsertManyAsync / InsertIgnoreManyAsync / UpsertManyAsync take IReadOnlyList&lt;T&gt;, ReadOnlyMemory&lt;T&gt; (with a table only: pooled
    ///   buffers are an advanced path) or IAsyncEnumerable&lt;T&gt; (no overload tie breaks between "a row" and "a list of rows").
    /// - Return types: InsertAsync(row) returns the generated id (0 without an identity column), UpsertAsync(row) returns DbUpsertResult,
    ///   every other single row write returns bool ("did it happen"). Multi row (*ManyAsync) and set based operations return long (rows affected,
    ///   see each method for what is counted). Reads return the row or null, Try* reads into an existing instance and return bool. Counts are long.
    /// - Default table overloads (no table argument) exist for the basic operations: Get, FirstOrDefault, TryFirst, Select, Project, Page, Count,
    ///   Exists, Insert, InsertIgnore, InsertMany, InsertIgnoreMany, Upsert, UpsertMany, Update (row), UpdateWhere, Delete. Everything else takes a table:
    ///   db.Table&lt;T&gt;() is the default table when you need it.
    /// - A literal null where an overload expects a query or predicate is a compile error (ambiguous): omit the argument instead.
    /// - With an explicit <see cref="DbTable{T}"/> or without (the default table of T: [DbTable] name or the type name), so a short
    ///   "s.FirstOrDefaultAsync&lt;DbUser&gt;(x => x.Id == id)" works without a table argument. AutoEnsure only ever creates the default table of a type WITH [DbTable]: a type
    ///   without the attribute (view types, DTOs) or an explicitly named binding (db.Table&lt;T&gt;("name")) is never created implicitly (use
    ///   EnsureAsync for those), so a typo can't create a table. Using such a table before it is ensured throws <see cref="DbUsageException"/>
    ///   (<see cref="DbUsageRule.TableNotEnsured"/>) "Table DbX doesn't exist: call
    ///   EnsureAsync&lt;DbX&gt;() or add [DbTable] (AutoEnsure only creates [DbTable] types)" (never a raw server error).
    /// - Writes validate values before anything is sent: a DateTime member that is default (0001-01-01) is rejected with
    ///   <see cref="DbValidationException"/> ("Created: DateTime not set", Rule NotSet), use DateTime? for "no value"; the same for NaN, NUL
    ///   characters, too long / out of range values and NULL into NOT NULL.
    /// - Exceptions: every exception of the library derives from <see cref="DbException"/> (Kind), see DbExceptions.cs; a session, cursor or
    ///   reader used after its disposal throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.Disposed"/>).
    /// </summary>
    /// <remarks>
    /// Lifetime: from <c>db.OpenAsync()</c> (or the lambda parameter of <c>db.RunAsync</c>, where the Database owns the session) until
    /// <see cref="DisposeAsync"/>. Sessions are pooled per Database: opening one is cheap (no round trip, no allocation when warm) and disposing one
    /// that changed nothing costs nothing. A session handed out by RunAsync must not be disposed or kept by the work delegate.
    /// Thread safety: NONE by design and enforced: one operation at a time (the busy check throws <see cref="DbUsageException"/>
    /// (<see cref="DbUsageRule.ConcurrentUse"/>) immediately, naming the call site that holds the
    /// session). Parallel work = one session per task.
    /// Relation: <see cref="Database"/> creates sessions; <see cref="DbTable{T}"/> says WHICH table an operation touches; the builders
    /// (<see cref="IDbSelect{T}"/> ...) shape the statement; <see cref="DbTx"/> is the transaction of the session; <see cref="DbCursor{T}"/> /
    /// <see cref="DbReader"/> are open results that keep the session busy; <see cref="DbStatementException"/> is what every failed statement throws
    /// (the layer's own checks throw the other <see cref="DbException"/> types).
    /// </remarks>
    public sealed partial class DbSession : IDbSqlContext, IAsyncDisposable
    {
        static readonly DbParamValues NoValues = new();

        /// <summary>
        /// The database this session belongs to
        /// </summary>
        public Database Db => TheDb;

        /// <summary>
        /// The dialect of the database's provider
        /// </summary>
        public DbDialect Dialect => TheDb?.Dialect;

        /// <summary>
        /// The underlying connection, for advanced provider specific use (MySqlConnection / NpgsqlConnection).
        /// Statements executed directly on it bypass diagnostics, and touching it marks the session's changes Unknown: the connection is fully
        /// reset when this session is disposed (see DbProvider.CleanUpAsync).
        /// </summary>
        public DbConnection Connection
        {
            get
            {
                CheckOpen();
                Changes |= DbSessionChanges.Unknown;
                return Con;
            }
        }

        /// <summary>
        /// Default command timeout for this session (seconds)
        /// </summary>
        public int TimeoutSeconds { get; set; }

        /// <summary>
        /// Row lock wait timeout of this session in seconds, portable: MySql innodb_lock_wait_timeout, PostgreSql lock_timeout. Setting it goes
        /// through the session settings path (SetSessionAsync semantics: recorded as DbSessionChanges.Settings and reverted when the session is
        /// disposed); the value is applied with the next statement, no round trip of its own. null = the pinned session default. A wait that
        /// times out is a <see cref="DbStatementException"/> with Kind LockTimeout.
        /// </summary>
        public int? LockWaitSeconds { get; set; }

        /// <summary>
        /// The current transaction (or null)
        /// </summary>
        public DbTx Transaction => Tx;

        /// <summary>
        /// Change a session setting (MySql SET SESSION name = value, PostgreSql SET name = value). The ONE path for session changes: the change is
        /// recorded (DbSessionChanges.Settings) and reverted when this session is disposed, so the next user of the pooled connection never sees it.
        /// The name is validated as an identifier, the value is a VALUE on every provider (never verbatim SQL): a plain number as it is, null =
        /// DEFAULT, anything else a string literal (DbDialect.SessionValue). On dispose each changed setting is reset (SET name = DEFAULT)
        /// and the provider re-applies its pinned session prologue.
        /// </summary>
        public async ValueTask SetSessionAsync(String name, String value, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            Enter(file, line);
            try
            {
                var d = TheDb.Dialect;
                d.ValidateIdentifier(name, "session setting");
                var w = new DbSqlWriter(d, 64);
                String text;
                try
                {
                    d.SetSession(ref w, name, value);
                    text = w.ToText();
                }
                finally
                {
                    w.Dispose();
                }
                Changes |= DbSessionChanges.Settings;
                var names = SetNames ??= new List<String>();
                if (!names.Contains(name))
                    names.Add(name);
                await NonQueryAsync(TheDb.TextStatement(text, DbStatementKind.Raw, null), NoValues, null, file, line, ct);
            }
            finally
            {
                Exit();
            }
        }

        #region Transactions

        /// <summary>
        /// Inside db.RunAsync: roll the transaction back instead of committing it when the work returns ("abort without an error").
        /// RunAsync commits on a normal return (whatever value is returned) and rolls back on an exception or after Abort().
        /// </summary>
        public void Abort()
        {
            CheckOpen();
            AbortRequested = true;
        }

        /// <summary>
        /// Several writes in ONE round trip (with BEGIN / COMMIT when no transaction is open), see DbWriteBatch
        /// </summary>
        public ValueTask<DbBatchResult> WriteBatchAsync(Action<DbWriteBatch> writes, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(writes);
            CheckOpen();
            var b = new DbWriteBatch(this);
            writes(b);
            return RunBatchAsync(b, file, line, ct);
        }

        /// <summary>
        /// The same without a closure: s.WriteBatchAsync(order, static (o, b) => { b.Insert(Orders, o); ... })
        /// </summary>
        public ValueTask<DbBatchResult> WriteBatchAsync<TState>(TState state, Action<TState, DbWriteBatch> writes, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(writes);
            CheckOpen();
            var b = new DbWriteBatch(this);
            writes(state, b);
            return RunBatchAsync(b, file, line, ct);
        }

        async ValueTask<DbBatchResult> RunBatchAsync(DbWriteBatch b, String file, int line, CancellationToken ct)
        {
            var items = b.Items;
            if (items.Count == 0)
                return new DbBatchResult(Array.Empty<long>());
            Enter(file, line);
            var built = new (DbStatement St, DbParamValues V)[items.Count];
            var list = RentChunkList();
            BeginChunkWrite();
            DbTx own = null;
            try
            {
                foreach (var it in items)
                    if (it.Table != null)
                        await ReadyAsync(it.Table, ct);
                for (var i = 0; i < items.Count; ++i)
                {
                    var v = items[i].Values ?? DbParamValues.Rent();
                    built[i] = (items[i].Build(v), v);
                }
                var checks = false;
                for (var i = 0; i < items.Count; ++i)
                {
                    items[i].AddTo(list, built[i].St, built[i].V);
                    checks |= items[i].Checks;
                }
                // one statement is atomic on its own (a failed [DbVersion] check wrote nothing): no BEGIN / COMMIT / probe, the prepared single
                // statement path. Raw text can be several statements: it keeps the transaction.
                if (Tx == null && !(list.Count == 1 && list.St[0].Kind is not (DbStatementKind.Raw or DbStatementKind.Ddl)))
                {
                    own = OwnTx();
                    Tx = own;
                }
                var results = new long[items.Count];
                var committed = false;
                try
                {
                    // ONE round trip: BEGIN (pending), the writes (with the batch probe), COMMIT of the batch's own transaction unless a write
                    // checks its result first ([DbVersion]: a failed check must roll the batch back)
                    committed = await BatchAsync(list, own != null && !checks, file, line, ct);
                    var pos = 0;
                    for (var i = 0; i < items.Count; ++i)
                        results[i] = items[i].Complete(list, ref pos);
                }
                catch when (committed)
                {
                    // the batch committed (writes with checks never commit in the batch): end the transaction, report the failure
                    Exit();
                    try
                    {
                        await CommittedInBatch(own, file, line);
                    }
                    finally
                    {
                        Enter(file, line);
                    }
                    throw;
                }
                catch
                {
                    if (own != null)
                    {
                        Exit();
                        try
                        {
                            await RollbackTxAsync(own, file, line, CancellationToken.None);
                        }
                        finally
                        {
                            Enter(file, line);
                        }
                    }
                    throw;
                }
                if (own != null)
                {
                    Exit();
                    try
                    {
                        if (committed)
                            await CommittedInBatch(own, file, line);
                        else
                            await CommitTxAsync(own, file, line, ct);
                    }
                    finally
                    {
                        Enter(file, line);
                    }
                }
                return new DbBatchResult(results);
            }
            finally
            {
                ReturnChunkList(list);
                ReturnOwnTx(own);
                foreach (var (_, v) in built)
                    if (v != null)
                        DbParamValues.Return(v);
                b.Release();
                Exit();
            }
        }

        /// <summary>
        /// Begin a transaction. BEGIN is not a round trip of its own: it is sent with the first statement (and COMMIT with the last one of a
        /// WriteBatchAsync). Nested calls create savepoints (SAVEPOINT / RELEASE / ROLLBACK TO), so helper methods can "begin" safely.
        /// The isolation is set per transaction, never per session (MySql SET TRANSACTION ISOLATION LEVEL x + START TRANSACTION, PostgreSql
        /// BEGIN ISOLATION LEVEL x), so a pooled connection never keeps a mode.
        /// </summary>
        /// <remarks>A mode the server doesn't support throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.TxModeUnsupported"/>).</remarks>
        public ValueTask<DbTx> BeginAsync(DbTxMode mode = DbTxMode.Default, CancellationToken ct = default) => BeginTxAsync(mode, null, 0, ct);

        #endregion//Transactions

        #region Select builders

        /// <summary>
        /// A statement built from a select builder for this call (values bound), with what the operation needs to know about the query
        /// </summary>
        struct DbBuilt
        {
            public DbStatement St;
            public DbParamValues V;
            public int? Timeout;
            public DbTable Table;
            public bool Columns;
            public bool Paged;
        }

        async ValueTask<DbBuilt> SelectStatementAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query, Expression<Func<T, bool>> where, DbSelectMode mode, LambdaExpression projection,
            int pageIndex, int pageSize, CancellationToken ct)
        {
            var b = DbBuilderPool<DbSelectBuilder<T>>.Rent();
            var v = DbParamValues.Rent();
            try
            {
                b.Init(TheDb, TableOf(table));
                if (where != null)
                    b.Where(where);
                query?.Invoke(b);
                var paged = b.LimitSlot >= 0 || b.SkipSlot >= 0;
                if (pageSize > 0)
                {
                    if (paged)
                        throw new DbUsageException("PageAsync: the query must not call Page / Skip / Limit (the page is given by the PageAsync arguments)", DbUsageRule.PagingInPageQuery);
                    b.Page(pageIndex, pageSize);
                }
                await ReadyAsync(b.Table, ct);
                var st = DbShapeBuilder.Select(b, mode, projection, RenderMode, v);
                return new DbBuilt { St = st, V = v, Timeout = b.Timeout, Table = b.Table, Columns = b.ColumnsSel != null, Paged = paged };
            }
            catch
            {
                DbParamValues.Return(v);
                throw;
            }
            finally
            {
                b.Reset();
                DbBuilderPool<DbSelectBuilder<T>>.Return(b);
            }
        }

        ValueTask<List<T>> SelectCoreAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query, Expression<Func<T, bool>> where, List<T> target, int max, String file, int line, CancellationToken ct)
            => SingleAsync<List<T>, QueryBuild<T>, ListRead<T>>(new QueryBuild<T> { Table = table, Query = query, Where = where, Mode = max == 1 ? DbSelectMode.First : DbSelectMode.Rows }, new ListRead<T>(target, max), file, line, ct);

        ValueTask<T> FirstCoreAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query, Expression<Func<T, bool>> where, String file, int line, CancellationToken ct)
            => SingleAsync<T, QueryBuild<T>, OneRead<T>>(new QueryBuild<T> { Table = table, Query = query, Where = where, Mode = DbSelectMode.First }, default, file, line, ct);

        static void CheckReusable<T>(T into)
        {
            ArgumentNullException.ThrowIfNull(into);
            if (DbTypeMap<T>.Instance.Create == null)
                throw new DbUsageException(String.Concat(typeof(T).Name, " is immutable (only constructible through a constructor with parameters): read a new row (FirstOrDefaultAsync) instead of reading into an instance"), DbUsageRule.ImmutableRow);
        }

        ValueTask<bool> TryFirstCoreAsync<T>(DbTable<T> table, T into, Action<IDbSelect<T>> query, Expression<Func<T, bool>> where, String file, int line, CancellationToken ct)
            => SingleAsync<bool, QueryBuild<T>, IntoRead<T>>(new QueryBuild<T> { Table = table, Query = query, Where = where, Mode = DbSelectMode.First }, new IntoRead<T>(into, true), file, line, ct);

        ValueTask<long> CountCoreAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query, Expression<Func<T, bool>> where, String file, int line, CancellationToken ct)
            => SingleAsync<long, QueryBuild<T>, ScalarRead<long>>(new QueryBuild<T> { Table = table, Query = query, Where = where, Mode = DbSelectMode.Count }, default, file, line, ct);

        ValueTask<bool> ExistsCoreAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query, Expression<Func<T, bool>> where, String file, int line, CancellationToken ct)
            => SingleAsync<bool, QueryBuild<T>, ScalarRead<bool>>(new QueryBuild<T> { Table = table, Query = query, Where = where, Mode = DbSelectMode.Exists }, default, file, line, ct);

        ValueTask<List<TResult>> ProjectCoreAsync<T, TResult>(DbTable<T> table, Expression<Func<T, TResult>> select, Action<IDbSelect<T>> query, String file, int line, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(select);
            return SingleAsync<List<TResult>, QueryBuild<T>, ProjectRead<TResult>>(new QueryBuild<T> { Table = table, Query = query, Mode = DbSelectMode.Project, Projection = select }, new ProjectRead<TResult>(select, int.MaxValue), file, line, ct);
        }

        async ValueTask<DbPage<T>> PageCoreAsync<T>(DbTable<T> table, int pageIndex, int pageSize, Action<IDbSelect<T>> query, String file, int line, CancellationToken ct)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
            Enter(file, line);
            try
            {
                var rowsQ = await SelectStatementAsync(table, query, null, DbSelectMode.Rows, null, pageIndex, pageSize, ct);
                DbBuilt countQ;
                try
                {
                    countQ = await SelectStatementAsync(table, query, null, DbSelectMode.Count, null, 0, 0, ct);
                }
                catch
                {
                    DbParamValues.Return(rowsQ.V);
                    throw;
                }
                try
                {
                    var rows = new List<T>(pageSize);
                    long total;
                    if (CanBatch)
                        total = await PageBatchAsync(rowsQ.St, rowsQ.V, countQ.St, countQ.V, rowsQ.Timeout, rows, rowsQ.Columns, rowsQ.Table.Bindings, file, line, ct);
                    else
                    {
                        await RowsAsync(rowsQ.St, rowsQ.V, rowsQ.Timeout, file, line, rows, int.MaxValue, rowsQ.Columns, rowsQ.Table.Bindings, ct);
                        total = (await ScalarCoreAsync<long>(countQ.St, countQ.V, countQ.Timeout, file, line, ct)).Value;
                    }
                    return new DbPage<T> { Rows = rows, Total = total, PageIndex = pageIndex, PageSize = pageSize };
                }
                finally
                {
                    DbParamValues.Return(rowsQ.V);
                    DbParamValues.Return(countQ.V);
                }
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// The read by primary key of a row type for a key type: a compiled query with the key as its argument (built once, checked first)
        /// </summary>
        static class DbKeyLambda<T, TKey>
        {
            static readonly String Error = Check();

            static bool Widens(Type from, Type to)
            {
                if (from == to || Nullable.GetUnderlyingType(to) == from)
                    return true;
                to = Nullable.GetUnderlyingType(to) ?? to;
                var f = Type.GetTypeCode(from);
                var t = Type.GetTypeCode(to);
                if (from.IsEnum || to.IsEnum)
                    return false;
                return f switch
                {
                    TypeCode.SByte => t is TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64 or TypeCode.Decimal,
                    TypeCode.Byte => t is TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Decimal,
                    TypeCode.Int16 => t is TypeCode.Int32 or TypeCode.Int64 or TypeCode.Decimal,
                    TypeCode.UInt16 => t is TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Decimal,
                    TypeCode.Int32 => t is TypeCode.Int64 or TypeCode.Decimal,
                    TypeCode.UInt32 => t is TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Decimal,
                    TypeCode.Int64 or TypeCode.UInt64 => t is TypeCode.Decimal,
                    _ => false,
                };
            }

            static String Check()
            {
                var keys = DbTypeMap<T>.Instance.Key;
                var types = DbPositional<TKey>.TupleTypes;
                var expected = new List<String>();
                foreach (var k in keys)
                    expected.Add(k.Type.Name);
                var msg = String.Concat(typeof(TKey).Name, " doesn't match the key of ", typeof(T).Name, " (expected ", String.Join(", ", expected), ")");
                if (keys.Count == 0)
                    return String.Concat(typeof(T).Name, " has no primary key");
                if (types == null ? keys.Count != 1 : types.Length != keys.Count)
                    return msg;
                for (var i = 0; i < keys.Count; ++i)
                    if (!Widens(types == null ? typeof(TKey) : types[i], keys[i].Type))
                        return msg;
                return null;
            }

            static DbQuery<T, TKey> TheQuery;

            /// <summary>
            /// The read by key as a compiled query with the key as its argument (no per read predicate over a box holding the key,
            /// walked and hashed per read): a statement cache hit of a compiled query is found through its fast shape (no expression walk, no
            /// shape hash). Key members in order, the key widened to the member type. Throws <see cref="DbUsageException"/>
            /// (<see cref="DbUsageRule.KeyTypeMismatch"/>) when TKey doesn't match the key.
            /// </summary>
            public static DbQuery<T, TKey> Get()
            {
                if (Error != null)
                    throw new DbUsageException(Error, DbUsageRule.KeyTypeMismatch);
                return TheQuery ?? Build();
            }

            /// <summary>
            /// (a method of its own: the closure of the query lambda would be allocated on every Get otherwise, at the start of the scope)
            /// </summary>
            static DbQuery<T, TKey> Build()
            {
                var x = Expression.Parameter(typeof(T), "x");
                var k = Expression.Parameter(typeof(TKey), "k");
                var keys = DbTypeMap<T>.Instance.Key;
                var types = DbPositional<TKey>.TupleTypes;
                Expression body = null;
                for (var i = 0; i < keys.Count; ++i)
                {
                    var m = keys[i];
                    Expression left = Expression.PropertyOrField(x, m.Info.Name);
                    Expression right = types == null ? k : Expression.Field(k, "Item" + (i + 1).ToString());
                    if (right.Type != m.Type)
                        right = Expression.Convert(right, m.Type);
                    var eq = Expression.Equal(left, right);
                    body = body == null ? eq : Expression.AndAlso(body, eq);
                }
                var where = Expression.Lambda<Func<T, TKey, bool>>(body, x, k);
                var q = DbQuery.Select<T, TKey>(s => s.Where(where));
                return Interlocked.CompareExchange(ref TheQuery, q, null) ?? q;
            }
        }

        /// <summary>
        /// Get by primary key, a new row (default = not found), one async frame (SingleAsync)
        /// </summary>
        ValueTask<T> GetCoreAsync<T, TKey>(DbTable<T> table, TKey key, String file, int line, CancellationToken ct)
            => SingleAsync<T, KeyBuild<T, TKey>, OneRead<T>>(new KeyBuild<T, TKey> { Table = table, Key = key }, default, file, line, ct);

        /// <summary>
        /// Get by primary key into an instance (class rows, checked by the caller)
        /// </summary>
        ValueTask<bool> TryGetCoreAsync<T, TKey>(DbTable<T> table, TKey key, T into, String file, int line, CancellationToken ct)
            => SingleAsync<bool, KeyBuild<T, TKey>, IntoRead<T>>(new KeyBuild<T, TKey> { Table = table, Key = key }, new IntoRead<T>(into, false), file, line, ct);

        #endregion//Select builders

        #region Select

        /// <summary>
        /// Select rows. Without a query: all rows.
        /// </summary>
        public ValueTask<List<T>> SelectAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => SelectCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), query, null, null, int.MaxValue, file, line, ct);

        /// <summary>
        /// Select the rows matching a predicate
        /// </summary>
        public ValueTask<List<T>> SelectAsync<T>(DbTable<T> table, Expression<Func<T, bool>> where, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => SelectCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), null, where ?? throw new ArgumentNullException(nameof(where)), null, int.MaxValue, file, line, ct);

        /// <summary>
        /// The builder style: the table comes from x.From(...) (or the default table of T).
        /// </summary>
        public ValueTask<List<T>> SelectAsync<T>(Action<IDbSelect<T>> query, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => SelectCoreAsync<T>(null, query, null, null, int.MaxValue, file, line, ct);

        /// <summary>
        /// Select the rows of the default table of T matching a predicate
        /// </summary>
        public ValueTask<List<T>> SelectAsync<T>(Expression<Func<T, bool>> where, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => SelectCoreAsync<T>(null, null, where ?? throw new ArgumentNullException(nameof(where)), null, int.MaxValue, file, line, ct);

        /// <summary>
        /// Select into an existing list (reuse buffers in hot loops), returns the number of rows added.
        /// </summary>
        public async ValueTask<long> SelectIntoAsync<T>(DbTable<T> table, List<T> target, Action<IDbSelect<T>> query, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(target);
            var before = target.Count;
            await SelectCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), query, null, target, int.MaxValue, file, line, ct);
            return target.Count - before;
        }

        /// <summary>
        /// Projection to another type (anonymous types, tuples, DTOs, scalars), aggregates allowed.
        /// Named ProjectAsync (not a SelectAsync overload): SelectAsync(table, x => bool) would be ambiguous between a predicate and a bool projection.
        /// <code>
        /// var r = await s.ProjectAsync(users, x => new { Count = Sql.Count(), Max = Sql.Max(x.Id) });       // COUNT and MAX in one statement
        /// var ids = await s.ProjectAsync(bets, x => x.MemberId, q => q.Where(y => y.PoolId == pid).Distinct());
        /// </code>
        /// Aggregations: when the projection mixes aggregates and plain members, the plain members ARE the GROUP BY (no separate GroupBy call needed,
        /// and they can't get out of sync):
        /// <code>
        /// var perPool = await s.ProjectAsync(bets, x => new PoolSum { PoolId = x.PoolId, Bets = Sql.Count(), Amount = Sql.Sum(x.Amount) },
        ///     q => q.Where(y => y.Time >= from));          // SELECT PoolId, COUNT(*), SUM(Amount) ... GROUP BY PoolId
        /// </code>
        /// The whole row can be part of a projection, with computed extras: x => new Ranked&lt;DbQuestion&gt;(x, Sql.Call&lt;double&gt;("QuestionRank", x.Text, text))
        /// reads all mapped columns of x plus the computed ones (named, never by ordinal).
        /// Only the columns used in the projection are read. To scan huge tables without allocations, read a small struct view with CursorAsync
        /// or ForEachAsync (table.As&lt;Small&gt;()).
        /// </summary>
        public ValueTask<List<TResult>> ProjectAsync<T, TResult>(Expression<Func<T, TResult>> select, Action<IDbSelect<T>> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ProjectCoreAsync<T, TResult>(null, select, query, file, line, ct);

        /// <summary>
        /// Projection on an explicit table, see the default table form above
        /// </summary>
        public ValueTask<List<TResult>> ProjectAsync<T, TResult>(DbTable<T> table, Expression<Func<T, TResult>> select, Action<IDbSelect<T>> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ProjectCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), select, query, file, line, ct);

        /// <summary>
        /// One page of rows plus the total number of matching rows, in ONE round trip (two statements in one batch: the page and a COUNT(*) with the
        /// same filter). pageIndex is 0 based (page 0 = the first page), the same as x.Page(pageIndex, pageSize).
        /// The query sets the filter and the order (always order by something unique, or ending with the key, for stable pages); it must not call
        /// Page / Skip / Limit itself (throws <see cref="DbUsageException"/>, <see cref="DbUsageRule.PagingInPageQuery"/>).
        /// <code>
        /// var page = await s.PageAsync(questions, pageIndex, 20, x => { x.Where(y => y.Lang == lang); x.OrderByDesc(y => y.Created); });
        /// // page.Rows: up to 20 rows, page.Total: all matching rows, page.PageCount
        /// </code>
        /// </summary>
        public ValueTask<DbPage<T>> PageAsync<T>(DbTable<T> table, int pageIndex, int pageSize, Action<IDbSelect<T>> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => PageCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), pageIndex, pageSize, query, file, line, ct);

        /// <summary>
        /// One page of the default table of T plus the total, see the table form above
        /// </summary>
        public ValueTask<DbPage<T>> PageAsync<T>(int pageIndex, int pageSize, Action<IDbSelect<T>> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => PageCoreAsync<T>(null, pageIndex, pageSize, query, file, line, ct);

        /// <summary>
        /// Select into a reusable row buffer: the buffer keeps its row instances between calls and overwrites them, so polling / paging loops
        /// allocate nothing after the first call (ex: polling, periodic state reloads). Returns the number of rows read (buffer.Count).
        /// </summary>
        public async ValueTask<long> SelectIntoAsync<T>(DbTable<T> table, DbRowBuffer<T> buffer, Action<IDbSelect<T>> query, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(buffer);
            if (!typeof(T).IsValueType && DbTypeMap<T>.Instance.Create == null)
                throw new DbUsageException(String.Concat(typeof(T).Name, " is immutable: a DbRowBuffer reuses instances, read with SelectAsync instead"), DbUsageRule.ImmutableRow);
            Enter(file, line);
            try
            {
                var b = await SelectStatementAsync(table, query, null, DbSelectMode.Rows, null, 0, 0, ct);
                try
                {
                    if (b.Columns && !typeof(T).IsValueType)
                        throw new DbUsageException("Columns(...) can't be used when reading into reused instances (DbRowBuffer): read a smaller type with table.As<T>()", DbUsageRule.ColumnsOnReusedInstance, DbCallers.Text(file, line));
                    var res = await ReaderAsync(b.St, b.V, b.Timeout, file, line, Testing.DbFakeExpect.Rows, ct);
                    buffer.Begin();
                    try
                    {
                        var r = res.Reader;
                        var mat = DbMaterializer<T>.Of(b.St, r, b.Table.Bindings, TheDb.Params.Converters);
                        while (await r.ReadAsync(ct))
                        {
                            mat.Read(r, ref buffer.Next());
                            ++res.Rows;
                        }
                        buffer.End();
                        return res.Rows;
                    }
                    catch (Exception ex) when (Wrappable(ex))
                    {
                        buffer.End();
                        throw res.Fail(ex);
                    }
                    finally
                    {
                        await res.CloseAsync();
                    }
                }
                finally
                {
                    DbParamValues.Return(b.V);
                }
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// Stream rows (unbuffered, the session is busy until the enumeration completes or is disposed), ONE new instance per row, so rows can
        /// be kept (ToList, Add) safely. For millions of rows (ex: all transactions of a month).
        /// Without per row allocations: <see cref="CursorAsync{T}(DbTable{T}, Action{IDbSelect{T}}, T, CancellationToken, string, int)"/>
        /// (one reused instance, struct rows by ref) or <see cref="ForEachAsync{T, TState}"/>.
        /// </summary>
        public IAsyncEnumerable<T> StreamAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(table);
            return StreamCore(table, query, file, line, ct);
        }

        async IAsyncEnumerable<T> StreamCore<T>(DbTable<T> table, Action<IDbSelect<T>> query, String file, int line, [EnumeratorCancellation] CancellationToken ct)
        {
            await using var c = await CursorAsync(table, query, default, ct, file, line);
            while (await c.ReadAsync(ct))
            {
                var row = c.Row;
                c.ResetRow();
                yield return row;
            }
        }

        /// <summary>
        /// The lowest level typed read: a forward cursor that reads each row into ONE row instance (yours, or one it creates).
        /// The session is busy until the cursor is disposed: writes while reading need a second session (see the class rules).
        /// Zero allocations per row for class AND struct rows (structs are accessed by ref, no copies):
        /// <code>
        /// await using var c = await s.CursorAsync(stats.As&lt;BetSum&gt;(), x => x.Where(y => y.PoolId == pid));
        /// while (await c.ReadAsync())
        /// {
        ///     ref readonly var r = ref c.Row;     // struct BetSum: no copy. A ref local must not live across an await: take it after ReadAsync, use it before the next await
        ///     total += r.Amount;
        /// }
        /// </code>
        /// Combine with a small view type (only the columns you need) for the cheapest possible scan.
        /// </summary>
        public async ValueTask<DbCursor<T>> CursorAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query = null, T into = default, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(table);
            if (into != null && !typeof(T).IsValueType)
                CheckReusable(into);
            Enter(file, line);
            DbBuilt b = default;
            DbResult res = null;
            try
            {
                b = await SelectStatementAsync(table, query, null, DbSelectMode.Rows, null, 0, 0, ct);
                res = await ReaderAsync(b.St, b.V, b.Timeout, file, line, Testing.DbFakeExpect.Rows, ct);
                var mat = DbMaterializer<T>.Of(b.St, res.Reader, b.Table.Bindings, TheDb.Params.Converters);
                return new DbCursor<T>(this, res, mat, into, b.V);
            }
            catch
            {
                if (res != null)
                    await res.CloseAsync();
                if (b.V != null)
                    DbParamValues.Return(b.V);
                Exit();
                throw;
            }
        }

        /// <summary>
        /// Run a callback per row with one reused row instance, no enumerator, no per row allocation. The state argument avoids a closure.
        /// The session is busy during the whole loop: the callback must not use it (use a second session for writes, see the class rules).
        /// Returns the number of rows. The callback must not keep the row (copy what you need).
        /// <code>
        /// var sums = new Dictionary&lt;long, decimal&gt;();
        /// await s.ForEachAsync(bets.As&lt;BetSum&gt;(), sums, static (d, in r) => d[r.PoolId] = d.GetValueOrDefault(r.PoolId) + r.Amount);
        /// </code>
        /// </summary>
        public async ValueTask<long> ForEachAsync<T, TState>(DbTable<T> table, TState state, DbRowAction<T, TState> action, Action<IDbSelect<T>> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(action);
            await using var c = await CursorAsync(table, query, default, ct, file, line);
            var r = c.LoopReader;
            while (true)
            {
                bool more;
                try
                {
                    more = await r.ReadAsync(ct);
                }
                catch (Exception ex)
                {
                    var wrapped = c.LoopFail(ex);
                    if (wrapped == null)
                        throw;
                    throw wrapped;
                }
                if (!more)
                    break;
                c.LoopRow(r);
                action(state, in c.Row);
                c.LoopCheck();
            }
            return c.Count;
        }

        /// <summary>
        /// Run a callback per row for CLASS rows with one reused row instance (no state argument, no in parameter):
        /// <code>
        /// await s.ForEachAsync(users, u => names.Add(u.UserName), q => q.Where(x => x.Enabled));
        /// </code>
        /// The same rules as the state form: the session is busy during the loop (the callback must not use it), the instance is overwritten
        /// by the next row (copy what you keep, never keep the instance). Returns the number of rows. Struct rows use the state form
        /// (<see cref="DbRowAction{T, TState}"/>, rows passed by readonly ref).
        /// </summary>
        public async ValueTask<long> ForEachAsync<T>(DbTable<T> table, Action<T> action, Action<IDbSelect<T>> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) where T : class
        {
            ArgumentNullException.ThrowIfNull(action);
            await using var c = await CursorAsync(table, query, default, ct, file, line);
            var r = c.LoopReader;
            while (true)
            {
                bool more;
                try
                {
                    more = await r.ReadAsync(ct);
                }
                catch (Exception ex)
                {
                    var wrapped = c.LoopFail(ex);
                    if (wrapped == null)
                        throw;
                    throw wrapped;
                }
                if (!more)
                    break;
                c.LoopRow(r);
                action(c.Row);
                c.LoopCheck();
            }
            return c.Count;
        }

        /// <summary>
        /// First row or default (adds LIMIT 1).
        /// </summary>
        public ValueTask<T> FirstOrDefaultAsync<T>(DbTable<T> table, Expression<Func<T, bool>> where, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => FirstCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), null, where ?? throw new ArgumentNullException(nameof(where)), file, line, ct);

        /// <summary>
        /// First row of a query (order, lock ...) or default
        /// </summary>
        public ValueTask<T> FirstOrDefaultAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => FirstCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), query, null, file, line, ct);

        /// <summary>
        /// First row of the default table of T matching a predicate, or default
        /// </summary>
        public ValueTask<T> FirstOrDefaultAsync<T>(Expression<Func<T, bool>> where, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => FirstCoreAsync<T>(null, null, where ?? throw new ArgumentNullException(nameof(where)), file, line, ct);

        /// <summary>
        /// First row of a query (x.From(...) or the default table of T), or default
        /// </summary>
        public ValueTask<T> FirstOrDefaultAsync<T>(Action<IDbSelect<T>> query, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => FirstCoreAsync<T>(null, query, null, file, line, ct);

        /// <summary>
        /// Read the first matching row INTO an existing instance (no allocation for the row), returns false if there was no row
        /// (the instance is then unchanged).
        /// <code>
        /// var user = new DbUser();
        /// if (await s.TryFirstAsync(user, x => x.UserName == name))
        ///     return user;
        /// </code>
        /// Always reads ALL mapped columns of T (Columns(...) throws <see cref="DbUsageException"/>, <see cref="DbUsageRule.ColumnsOnReusedInstance"/>),
        /// so a reused instance never mixes values of two rows.
        /// To read fewer columns into an instance, use a smaller type: table.As&lt;Small&gt;().
        /// Class rows only (a struct passed by value can't be filled), struct rows use CursorAsync. An immutable row type (constructor with
        /// parameters only) throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.ImmutableRow"/>).
        /// </summary>
        public ValueTask<bool> TryFirstAsync<T>(T into, Expression<Func<T, bool>> where, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) where T : class => TryFirstCoreAsync<T>(null, into, null, where ?? throw new ArgumentNullException(nameof(where)), file, line, ct);

        /// <summary>
        /// Read the first matching row of a table into an existing instance, see above
        /// </summary>
        public ValueTask<bool> TryFirstAsync<T>(DbTable<T> table, T into, Expression<Func<T, bool>> where, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) where T : class => TryFirstCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), into, null, where ?? throw new ArgumentNullException(nameof(where)), file, line, ct);

        /// <summary>
        /// With a query (order by, partition, lock ...). Columns(...) throws <see cref="DbUsageException"/> (ColumnsOnReusedInstance), see above.
        /// </summary>
        public ValueTask<bool> TryFirstAsync<T>(DbTable<T> table, T into, Action<IDbSelect<T>> query, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) where T : class => TryFirstCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), into, query, null, file, line, ct);

        /// <summary>
        /// Get by primary key into an existing instance, false if not found.
        /// </summary>
        public ValueTask<bool> TryGetAsync<T, TKey>(DbTable<T> table, TKey key, T into, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) where T : class
        {
            ArgumentNullException.ThrowIfNull(table);
            CheckReusable(into);
            return TryGetCoreAsync(table, key, into, file, line, ct);
        }

        /// <summary>
        /// Get by primary key (cached statement per table, the fastest single row read).
        /// Composite keys: pass a tuple in key order, ex: GetAsync(userData, (userGuid, key)). TKey is checked against the key member types on first use
        /// (widening is fine: an int literal for a long key; anything else throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.KeyTypeMismatch"/>)
        /// with the expected key types).
        /// </summary>
        public ValueTask<T> GetAsync<T, TKey>(DbTable<T> table, TKey key, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => GetCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), key, file, line, ct);

        /// <summary>
        /// Get by primary key from the default table of T. Typed overloads for the common key types: s.GetAsync&lt;Product&gt;(id), no second type argument.
        /// </summary>
        public ValueTask<T> GetAsync<T>(long key, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => GetCoreAsync<T, long>(null, key, file, line, ct);

        /// <summary>
        /// Get by a Guid primary key from the default table of T
        /// </summary>
        public ValueTask<T> GetAsync<T>(Guid key, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => GetCoreAsync<T, Guid>(null, key, file, line, ct);

        /// <summary>
        /// Get by a String primary key from the default table of T
        /// </summary>
        public ValueTask<T> GetAsync<T>(String key, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => GetCoreAsync<T, String>(null, key, file, line, ct);

        /// <summary>
        /// Single value. No row or NULL: a nullable TValue gives null, a NON nullable TValue throws <see cref="DbUsageException"/>
        /// (<see cref="DbUsageRule.NullScalar"/>, no silent 0 for MAX of an empty table):
        /// ScalarAsync(users, x => (long?)Sql.Max(x.Id)) is the safe form, the exception message says so.
        /// </summary>
        public ValueTask<TValue> ScalarAsync<T, TValue>(DbTable<T> table, Expression<Func<T, TValue>> select, Action<IDbSelect<T>> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            if (table == null)
                return ValueTask.FromException<TValue>(new ArgumentNullException(nameof(table)));
            if (select == null)
                return ValueTask.FromException<TValue>(new ArgumentNullException(nameof(select)));
            return SingleAsync<TValue, QueryBuild<T>, ScalarRead<TValue>>(new QueryBuild<T> { Table = table, Query = query, Mode = DbSelectMode.Scalar, Projection = select }, new ScalarRead<TValue>(true, DbJsonPaths.ReadsAsJsonText(select.Body), DbJsonPaths.ColumnConverter(select.Body)), file, line, ct);
        }

        /// <summary>
        /// Count the rows matching a predicate (all rows without one)
        /// </summary>
        public ValueTask<long> CountAsync<T>(DbTable<T> table, Expression<Func<T, bool>> where = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => CountCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), null, where, file, line, ct);

        /// <summary>
        /// Count the rows of a query (filter, partition selection)
        /// </summary>
        public ValueTask<long> CountAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => CountCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), query, null, file, line, ct);

        /// <summary>
        /// Count rows of the default table of T
        /// </summary>
        public ValueTask<long> CountAsync<T>(Expression<Func<T, bool>> where = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => CountCoreAsync<T>(null, null, where, file, line, ct);

        /// <summary>
        /// True if the default table of T has a row matching the predicate
        /// </summary>
        public ValueTask<bool> ExistsAsync<T>(Expression<Func<T, bool>> where, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ExistsCoreAsync<T>(null, null, where ?? throw new ArgumentNullException(nameof(where)), file, line, ct);

        /// <summary>
        /// SELECT EXISTS(...) / SELECT 1 ... LIMIT 1
        /// </summary>
        public ValueTask<bool> ExistsAsync<T>(DbTable<T> table, Expression<Func<T, bool>> where, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ExistsCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), null, where ?? throw new ArgumentNullException(nameof(where)), file, line, ct);

        /// <summary>
        /// True if the query returns a row (with Skip(n): "more than n rows?")
        /// </summary>
        public ValueTask<bool> ExistsAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ExistsCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), query, null, file, line, ct);

        #endregion//Select

        #region Row writes (core)

        /// <summary>
        /// Write back a generated id into a row (class rows; a struct row passed by value has no caller copy to update)
        /// </summary>
        static void SetIdentity<T>(ref T row, DbMember m, long id) => DbMemberOps<T>.SetLong(m)(ref row, id);

        static bool HasExplicitIdentity<T>(DbTable<T> t, ref T row)
        {
            var id = t.Def.Identity;
            if (id == null)
                return false;
            // typed for the usual identity types (IsDefault(Object) boxes a struct row and casts per row)
            switch (id.Member)
            {
                case DbMember<T, long> l:
                    return l.Get(ref row) != 0;
                case DbMember<T, int> i:
                    return i.Get(ref row) != 0;
            }
            return !id.Member.IsDefault(row);
        }

        /// <summary>
        /// The statement around writes with explicit identity values (PostgreSql setval after, SQL Server IDENTITY_INSERT before), null = none
        /// </summary>
        DbStatement IdentityStatement(DbTable t, bool before)
        {
            var d = TheDb.Dialect;
            var w = new DbSqlWriter(d, 128);
            String text;
            try
            {
                d.ExplicitIdentity(ref w, t.Def, before);
                text = w.ToText();
            }
            finally
            {
                w.Dispose();
            }
            return text.Length == 0 ? null : TheDb.TextStatement(text, DbStatementKind.Raw, t.Ref);
        }

        async ValueTask ExplicitIdentityAsync(DbTable t, bool before, String file, int line, CancellationToken ct)
        {
            var st = IdentityStatement(t, before);
            if (st != null)
                await NonQueryAsync(st, NoValues, null, file, line, ct);
        }

        bool ReturningIdentity => TheDb.Dialect.IdentityStrategy == DbIdentityStrategy.Returning;

        /// <summary>
        /// Execute a statement with RETURNING (generated ids in order), returns the rows affected
        /// </summary>
        async ValueTask<long> ReturningAsync(DbStatement st, DbParamValues v, String file, int line, long[] ids, CancellationToken ct)
        {
            var res = await ReaderAsync(st, v, null, file, line, Testing.DbFakeExpect.Rows, ct);
            var n = (await FinishReturningAsync(res, ids, ct)).Affected;
            SortIdentities(st, ids, n);
            return n;
        }

        /// <summary>
        /// The generated ids of a multi row INSERT in input order: the rows are inserted in input order (PostgreSql WITH ORDINALITY ... ORDER BY)
        /// so the identity hands out ascending values, but RETURNING has no defined order: sorted ascending (inserts only, an upsert returns
        /// existing ids too)
        /// </summary>
        internal static void SortIdentities(DbStatement st, long[] ids, long n)
        {
            if (ids != null && n > 1 && st.Kind == DbStatementKind.Insert)
                Array.Sort(ids, 0, (int)Math.Min(n, ids.Length));
        }

        /// <summary>
        /// Read the generated ids of an open RETURNING result (into ids when given, in order) and close it: the affected rows and the first id
        /// </summary>
        async ValueTask<(long Affected, long First)> FinishReturningAsync(DbResult res, long[] ids, CancellationToken ct)
        {
            try
            {
                var r = res.Reader;
                var n = 0;
                long first = 0;
                while (await r.ReadAsync(ct))
                {
                    if (r.FieldCount > 0 && !r.IsDBNull(0))
                    {
                        if (n == 0)
                            first = DbPositional<long>.Scalar(r, 0);
                        if (ids != null && n < ids.Length)
                            ids[n] = n == 0 ? first : DbPositional<long>.Scalar(r, 0);
                    }
                    ++n;
                }
                res.Rows = n;
                var affected = r.RecordsAffected;
                return (affected >= 0 ? affected : n, first);
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                throw res.Fail(ex);
            }
            finally
            {
                await res.CloseAsync();
                SpareResult = res;
            }
        }

        /// <summary>
        /// Read the one row of a single row upsert with the dialect's inserted flag as its last column (and the identity first when hasId):
        /// affected 1 = inserted, 2 = updated (the MySql convention UpsertCoreAsync maps to DbUpsertResult)
        /// </summary>
        async ValueTask<(long Affected, long Id)> FinishUpsertAsync(DbResult res, bool hasId, CancellationToken ct)
        {
            try
            {
                var r = res.Reader;
                long affected = 0, id = 0;
                if (await r.ReadAsync(ct))
                {
                    if (hasId && !r.IsDBNull(0))
                        id = DbPositional<long>.Scalar(r, 0);
                    affected = r.GetBoolean(r.FieldCount - 1) ? 1 : 2;
                    res.Rows = 1;
                    while (await r.ReadAsync(ct))
                    {
                    }
                }
                else
                    affected = Math.Max(0, r.RecordsAffected);      // no row (the fake's scripted Affects(n)): the MySql convention as given
                return (affected, id);
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                throw res.Fail(ex);
            }
            finally
            {
                await res.CloseAsync();
                SpareResult = res;
            }
        }

        ValueTask<(long Affected, long Id)> RowWriteAsync<T>(DbTable<T> table, T row, DbWriteKind kind, DbColumnSet columns, DbUpsertBuilder<T> ub, String file, int line, CancellationToken ct)
            => RowWriteAsync<T, (long, long)>(table, row, kind, columns, ub, file, line, ct);

        /// <summary>
        /// The result of a row write as the public method returns it (no extra async frame to convert it): bool = affected &gt; 0, long = the
        /// generated id, (long, long) = both
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static TR WriteResult<TR>(long affected, long id)
        {
            if (typeof(TR) == typeof(bool))
            {
                var b = affected > 0;
                return Unsafe.As<bool, TR>(ref b);
            }
            if (typeof(TR) == typeof(long))
                return Unsafe.As<long, TR>(ref id);
            var t = (affected, id);
            return Unsafe.As<(long, long), TR>(ref t);
        }

        async ValueTask<TR> RowWriteAsync<T, TR>(DbTable<T> table, T row, DbWriteKind kind, DbColumnSet columns, DbUpsertBuilder<T> ub, String file, int line, CancellationToken ct)
        {
            table = TableOf(table);
            Enter(file, line);
            try
            {
                await ReadyAsync(table, ct);
                var st = DbRowWrites.Statement(table, kind, ref row, columns, ub, 1);
                var plan = (DbRowPlan<T>)st.Extra;
                plan.Validate(ref row, TheDb.LogValues);
                var explicitId = kind != DbWriteKind.Update && kind != DbWriteKind.Delete && HasExplicitIdentity(table, ref row);
                var v = DbParamValues.Rent();
                try
                {
                    DbRowWrites.Bind(st, ref row, v, 0);
                    if (explicitId)
                        await ExplicitIdentityAsync(table, true, file, line, ct);
                    long affected, id = 0;
                    if ((plan.Identity != null && ReturningIdentity) || plan.InsertedFlag)
                    {
                        // RETURNING: the execution is awaited here (one async frame), the id read without an array
                        var cmd = StartReader(st, v, null, file, line, ct, out var res, out var prepare);
                        if (cmd == null)
                            res = await ReaderAsync(st, v, null, file, line, Testing.DbFakeExpect.Rows, ct);
                        else
                        {
                            try
                            {
                                await prepare;
                                res.Reader = await cmd.ExecuteReaderAsync(ct);
                            }
                            catch (Exception ex)
                            {
                                var w = ReaderDone(res, ex);
                                if (w != null)
                                    throw w;
                                throw;
                            }
                        }
                        if (plan.InsertedFlag)
                            (affected, id) = await FinishUpsertAsync(res, plan.Identity != null && ReturningIdentity, ct);
                        else
                            (affected, id) = await FinishReturningAsync(res, null, ct);
                    }
                    else
                    {
                        var cmd = StartNonQuery(st, v, null, file, line, ct, out var prepare, out var start);
                        if (cmd == null)
                            affected = await NonQueryAsync(st, v, null, file, line, ct);
                        else
                        {
                            int n;
                            try
                            {
                                await prepare;
                                n = await cmd.ExecuteNonQueryAsync(ct);
                            }
                            catch (Exception ex)
                            {
                                var w = NonQueryFailed(st, v, file, line, start, ex);
                                if (w != null)
                                    throw w;
                                throw;
                            }
                            affected = NonQueryDone(st, v, file, line, start, cmd, n);
                        }
                        if (plan.Identity != null)
                            id = LastInsertId;
                    }
                    if (explicitId)
                    {
                        await ExplicitIdentityAsync(table, false, file, line, ct);
                        id = DbMemberOps<T>.GetLong(table.Def.Identity.Member)(ref row);
                    }
                    if (plan.Identity != null && id != 0)
                        SetIdentity(ref row, plan.Identity, id);
                    if (plan.Version != null)
                    {
                        if (affected == 0)
                            throw new DbConcurrencyException(String.Concat("The row of ", table.Ref.Quoted, " was changed or deleted by someone else since it was read (", plan.Version.Name, " check failed)"));
                        DbMemberOps<T>.Increment(plan.Version)(ref row);
                    }
                    return WriteResult<TR>(affected, id);
                }
                finally
                {
                    DbParamValues.Return(v);
                }
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// A multi row write of a list: an array and the array of a List are written as they are (the rows must not change during the write),
        /// other lists are copied once into a pooled work array (up to DbRowCollector.MaxBuffer rows, returned after the write: its chunk pipeline is
        /// flushed or failed inside ManyCoreAsync)
        /// </summary>
        ValueTask<long> ManyListAsync<T>(DbTable<T> table, IReadOnlyList<T> rows, DbWriteKind kind, DbUpsertBuilder<T> ub, DbWriteOptions o, String file, int line, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(rows);
            if (rows is T[] a)
                return ManyCoreAsync(table, a, kind, ub, o, file, line, ct);
            if (rows is List<T> l)
                return ManyCoreAsync(table, DbListArray<T>.Of(l), kind, ub, o, file, line, ct);
            var n = rows.Count;
            if (n == 0 || n > DbRowCollector<T>.MaxBuffer)
                return ManyCoreAsync(table, ToArray(rows), kind, ub, o, file, line, ct);
            var buf = System.Buffers.ArrayPool<T>.Shared.Rent(n);
            for (var i = 0; i < n; ++i)
                buf[i] = rows[i];
            return ManyPooledAsync(table, buf, n, kind, ub, o, file, line, ct);
        }

        async ValueTask<long> ManyPooledAsync<T>(DbTable<T> table, T[] buf, int n, DbWriteKind kind, DbUpsertBuilder<T> ub, DbWriteOptions o, String file, int line, CancellationToken ct)
        {
            try
            {
                return await ManyCoreAsync(table, new ReadOnlyMemory<T>(buf, 0, n), kind, ub, o, file, line, ct);
            }
            finally
            {
                System.Buffers.ArrayPool<T>.Shared.Return(buf, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            }
        }
        static T[] ToArray<T>(IReadOnlyList<T> rows)
        {
            ArgumentNullException.ThrowIfNull(rows);
            if (rows is T[] a)
                return a;
            var r = new T[rows.Count];
            for (var i = 0; i < r.Length; ++i)
                r[i] = rows[i];
            return r;
        }

        int ChunkRows(int perRow, DbWriteOptions o, bool preferred = true)
        {
            var caps = TheDb.Dialect.Caps;
            var n = Math.Max(1, o.MaxBatchRows);
            if (!caps.ListParameters && caps.MaxParameters > 0 && perRow > 0)
                n = Math.Min(n, Math.Max(1, (preferred && TheDb.Dialect.ChunkParameters is > 0 and var c && c < caps.MaxParameters ? c : caps.MaxParameters) / perRow));
            if (caps.MaxRowsPerInsert > 0)
                n = Math.Min(n, caps.MaxRowsPerInsert);
            return n;
        }

        /// <summary>
        /// Validate rows for a multi row write (every row, before anything is sent). Returns the single row statement of the first row and
        /// whether a row has an explicit identity value.
        /// </summary>
        (DbStatement St1, bool ExplicitId) ManyValidate<T>(DbTable<T> table, ReadOnlySpan<T> span, DbWriteKind kind, DbUpsertBuilder<T> ub)
        {
            var first = span[0];
            var st1 = DbRowWrites.Statement(table, kind, ref first, default, ub, 1);
            var plan1 = (DbRowPlan<T>)st1.Extra;
            var logValues = TheDb.LogValues;
            var explicitId = false;
            for (var i = 0; i < span.Length; ++i)
            {
                var r = span[i];
                plan1.Validate(ref r, logValues);
                explicitId |= HasExplicitIdentity(table, ref r);
            }
            return (st1, explicitId);
        }

        /// <summary>
        /// The native bulk loader when the strategy picks it for these rows (null = statements). Throws for Native with identities to return.
        /// </summary>
        IDbBulkLoader ManyLoader<T>(DbTable<T> table, DbStatement st1, int rows, DbWriteKind kind, DbWriteOptions o, String file, int line)
        {
            var identity = ((DbRowPlan<T>)st1.Extra).Identity != null;
            if (identity && o.ReturnIdentities && o.Strategy == DbBulkStrategy.Native)
                throw new DbUsageException(String.Concat("Native bulk load into ", table.Ref.Quoted, " can't return identities: pass ReturnIdentities = false (DbWriteOptions.Import)"), DbUsageRule.NativeWithIdentities, DbCallers.Text(file, line));
            if (kind == DbWriteKind.Insert && !(identity && o.ReturnIdentities) && (o.Strategy == DbBulkStrategy.Native || (o.Strategy == DbBulkStrategy.Auto && rows >= (o.NativeThreshold > 0 ? o.NativeThreshold : TheDb.Dialect.NativeBulkThreshold))))
            {
                var loader = TheDb.Provider.GetBulkLoader();
                if (loader != null && loader.CanLoad(table))
                    return loader;
                if (o.Strategy == DbBulkStrategy.Native)
                    TheDb.Msg?.AddMessage(String.Concat(TheDb.LogPrefix, "No native bulk loader for ", table.Ref.Quoted, ": using statements"), MessageLevels.Debug);
            }
            return null;
        }

        /// <summary>
        /// Run a native bulk load: a provider failure (PostgresException ...) is the layer's classified DbStatementException like the failure of
        /// any statement (loaders may throw their own, cancellation is never wrapped)
        /// </summary>
        async ValueTask<long> LoadNativeAsync<T>(IDbBulkLoader loader, DbTable<T> table, ReadOnlyMemory<T> rows, String file, int line, CancellationToken ct)
        {
            try
            {
                return await loader.LoadAsync(this, table, rows, ct);
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                throw LoadFailure(table, ex, file, line);
            }
        }

        DbStatementException LoadFailure(DbTable table, Exception ex, String file, int line)
        {
            var kind = DbErrorKind.Unknown;
            try
            {
                kind = Provider.Classify(ex);
            }
            catch (Exception)
            {
            }
            if (kind == DbErrorKind.ConnectionLost || kind == DbErrorKind.CommandTimeout)
                NoPool = true;
            // a load that fails in the middle of its data can leave a broken connection
            if (RawConnection is { State: not System.Data.ConnectionState.Open })
                NoPool = true;
            var code = Provider.ErrorCode(ex);
            var caller = DbCallers.Text(file, line);
            var text = String.Concat("The bulk load into ", table.Ref.Quoted, " failed", code == null ? "" : String.Concat(" (", Provider.Name, " ", code, ")"), caller == null ? "" : " at " + caller);
            // the server's message can contain values (PostgreSql DETAIL is redacted by the connector)
            if (TheDb.LogValues)
                text = String.Concat(text, ": ", ex.Message);
            return new DbStatementException(text, ex, kind, "BulkLoad:" + table.Ref.Quoted, caller, table.Ref, code);
        }

        /// <summary>
        /// Multi row insert / insert ignore / upsert of rows (validated first, then chunked, identities written back when asked). The chunks
        /// are pipelined (one round trip per window, see DbSession.Chunks.cs); outside a transaction a write of more than one statement is ONE
        /// transaction (a failed chunk leaves nothing written).
        /// </summary>
        async ValueTask<long> ManyCoreAsync<T>(DbTable<T> table, ReadOnlyMemory<T> rows, DbWriteKind kind, DbUpsertBuilder<T> ub, DbWriteOptions o, String file, int line, CancellationToken ct)
        {
            table = TableOf(table);
            o ??= DbWriteOptions.Default;
            Enter(file, line);
            ChunkPipe<T> pipe = null;
            OwnTxBox box = null;
            try
            {
                DbShapeBuilder.CheckWritable(table);
                if (rows.Length == 0)
                    return 0;
                await ReadyAsync(table, ct);
                var (st1, explicitId) = ManyValidate(table, rows.Span, kind, ub);
                var loader = ManyLoader(table, st1, rows.Length, kind, o, file, line);
                if (loader != null)
                {
                    // a pending BEGIN (sent lazily with the first statement) must reach the server before the loader writes on the connection
                    await FlushAsync(file, line, ct);
                    var n = await LoadNativeAsync(loader, table, rows, file, line, ct);
                    o.OnProgress?.Invoke(n);
                    return n;
                }
                if (CanStage(table, st1, rows.Length, kind, ub, o, explicitId, out var stager))
                {
                    box = new OwnTxBox();
                    await StagedWriteAsync(stager, table, rows, kind, ub, o, box, file, line, ct);
                    rows = default;
                }
                else if (CanProveIds(table, st1, rows.Length, kind, ub, o, explicitId))
                {
                    box = new OwnTxBox();
                    var written = await ProvenInsertAsync(table, rows, st1, o, box, file, line, ct);
                    rows = rows.Slice(written);
                }
                if (rows.Length > 0)
                {
                    // (the rows from a block that could not be proven on: one statement per row, in the own transaction of the blocks before it)
                    pipe = new ChunkPipe<T>(this, table, kind, ub, o, st1, true, file, line);
                    if (box != null)
                        pipe.Total = box.Total;
                    if (explicitId)
                        await pipe.ExplicitAsync(ct);
                    await pipe.AddAsync(rows, st1, ct);
                    await pipe.CompleteAsync(ct);
                }
                var total = pipe != null ? pipe.Total : box.Total;
                if (box?.Own != null)
                {
                    var own = box.Own;
                    await EndProvenAsync(own, true, file, line, ct);
                    box.Own = null;
                }
                return total;
            }
            catch
            {
                if (pipe != null)
                    await pipe.FailAsync();
                if (box?.Own != null && box.Own.State == 0)
                    await EndProvenAsync(box.Own, false, file, line, CancellationToken.None);
                throw;
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// Streaming multi row write: rows are pulled in parts of MaxBatchRows (an upsert part is sorted and de-duplicated), validated per part
        /// and added to one chunk pipeline, a full window is sent (one round trip, atomic outside a transaction: the source is never pulled
        /// while an own transaction is open). The session is busy only while a part is added / a window is sent.
        /// </summary>
        async ValueTask<long> ManyStreamAsync<T>(DbTable<T> table, IAsyncEnumerable<T> rows, DbWriteKind kind, DbUpsertBuilder<T> ub, DbWriteOptions o, String file, int line, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(rows);
            table = TableOf(table);
            o ??= DbWriteOptions.Default;
            var size = Math.Max(1, o.MaxBatchRows);
            var buf = new List<T>(size);
            var state = new StreamState<T>();
            try
            {
                await foreach (var r in rows.WithCancellation(ct))
                {
                    buf.Add(r);
                    if (buf.Count < size)
                        continue;
                    await StreamPartAsync(state, table, buf.ToArray(), kind, ub, o, file, line, ct);
                    buf.Clear();
                }
                if (buf.Count > 0)
                    await StreamPartAsync(state, table, buf.ToArray(), kind, ub, o, file, line, ct);
                if (state.Pipe != null)
                {
                    Enter(file, line);
                    try
                    {
                        await state.Pipe.CompleteAsync(ct);
                    }
                    finally
                    {
                        Exit();
                    }
                    state.Total += state.Pipe.Total;
                }
                return state.Total;
            }
            catch
            {
                // the pending chunks are dropped (no own transaction is open between windows: nothing to roll back here)
                if (state.Pipe != null)
                    await state.Pipe.FailAsync();
                throw;
            }
        }

        sealed class StreamState<T>
        {
            public ChunkPipe<T> Pipe;
            public long Total;
        }

        async ValueTask StreamPartAsync<T>(StreamState<T> state, DbTable<T> table, T[] part, DbWriteKind kind, DbUpsertBuilder<T> ub, DbWriteOptions o, String file, int line, CancellationToken ct)
        {
            if (kind == DbWriteKind.Upsert)
            {
                DbShapeBuilder.CheckWritable(table);
                part = UpsertPrepare(table, part, ub, o);
            }
            Enter(file, line);
            try
            {
                DbShapeBuilder.CheckWritable(table);
                await ReadyAsync(table, ct);
                var (st1, explicitId) = ManyValidate(table, part, kind, ub);
                var loader = ManyLoader(table, st1, part.Length, kind, o, file, line);
                if (loader != null)
                {
                    await FlushAsync(file, line, ct);
                    state.Total += await LoadNativeAsync(loader, table, (ReadOnlyMemory<T>)part, file, line, ct);
                    o.OnProgress?.Invoke(state.Total + (state.Pipe?.Total ?? 0));
                    return;
                }
                var pipe = state.Pipe ??= new ChunkPipe<T>(this, table, kind, ub, o, st1, false, file, line);
                if (explicitId)
                    await pipe.ExplicitAsync(ct);
                await pipe.AddAsync(part, st1, ct);
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// Bulk upsert rows sorted by key with the rows of the same key pre-merged (incoming values combined with the merge rules). The
        /// caller's instances are never changed: a row that absorbs duplicates is a copy. Returns the input array when nothing changes it.
        /// </summary>
        T[] UpsertPrepare<T>(DbTable<T> table, T[] a, DbUpsertBuilder<T> ub, DbWriteOptions o)
        {
            var n = UpsertPrepare(table, a, a.Length, ub, o);
            if (n < a.Length)
                Array.Resize(ref a, n);
            return a;
        }

        static bool Sorted<T>(T[] a, int count, IComparer<T> cmp)
        {
            for (var i = 1; i < count; ++i)
                if (cmp.Compare(a[i - 1], a[i]) > 0)
                    return false;
            return true;
        }

        /// <summary>
        /// UpsertPrepare of the first count rows of a (the caller's copy), in place: returns the row count after de-duplication
        /// </summary>
        int UpsertPrepare<T>(DbTable<T> table, T[] a, int count, DbUpsertBuilder<T> ub, DbWriteOptions o)
        {
            var def = table.Def;
            if (o.SortByKey || count > 1)
            {
                var cmp = DbRowKeys<T>.Comparer(def, TheDb.Dialect);
                if (cmp != null)
                {
                    // rows that come in key order (often: ids generated in order) are not sorted again: n - 1 compares instead of n log n
                    if (o.SortByKey && !Sorted(a, count, cmp))
                        Array.Sort(a, 0, count, cmp);
                    var plan = ub == null ? DbMergePlan<T>.Of(def) : DbMergePlan<T>.Build(def, ub);
                    // which kept rows are copies already (a row that absorbs duplicates is cloned once): pooled, every read index was written first
                    var cloned = typeof(T).IsValueType ? null : System.Buffers.ArrayPool<bool>.Shared.Rent(count);
                    try
                    {
                        var n = 0;
                        for (var i = 0; i < count; ++i)
                        {
                            if (n > 0 && cmp.Compare(a[n - 1], a[i]) == 0)
                            {
                                if (cloned != null && !cloned[n - 1])
                                {
                                    a[n - 1] = DbRowOps<T>.Clone(a[n - 1]);
                                    cloned[n - 1] = true;
                                }
                                plan.Combine(ref a[n - 1], in a[i]);
                                continue;
                            }
                            if (cloned != null)
                                cloned[n] = false;
                            a[n++] = a[i];
                        }
                        return n;
                    }
                    finally
                    {
                        if (cloned != null)
                            System.Buffers.ArrayPool<bool>.Shared.Return(cloned);
                    }
                }
            }
            return count;
        }

        /// <summary>
        /// Bulk upsert: sorted by key, rows with the same key pre-merged (incoming values combined with the merge rules), then written.
        /// The rows are copied ONCE into a work array (pooled up to DbRowCollector.MaxBuffer rows: the caller's list / array is never reordered).
        /// </summary>
        ValueTask<long> UpsertListAsync<T>(DbTable<T> table, IReadOnlyList<T> rows, DbUpsertBuilder<T> ub, DbWriteOptions o, String file, int line, CancellationToken ct)
        {
            var n = rows.Count;
            if (n == 0)
                return UpsertWorkAsync(table, null, 0, false, ub, o, file, line, ct);
            var pooled = n <= DbRowCollector<T>.MaxBuffer;
            var a = pooled ? System.Buffers.ArrayPool<T>.Shared.Rent(n) : new T[n];
            if (rows is T[] src)
                Array.Copy(src, a, n);
            else if (rows is List<T> list)
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list).CopyTo(a);
            else
                for (var i = 0; i < n; ++i)
                    a[i] = rows[i];
            return UpsertWorkAsync(table, a, n, pooled, ub, o, file, line, ct);
        }

        ValueTask<long> UpsertListAsync<T>(DbTable<T> table, ReadOnlyMemory<T> rows, DbUpsertBuilder<T> ub, DbWriteOptions o, String file, int line, CancellationToken ct)
        {
            var n = rows.Length;
            if (n == 0)
                return UpsertWorkAsync(table, null, 0, false, ub, o, file, line, ct);
            var pooled = n <= DbRowCollector<T>.MaxBuffer;
            var a = pooled ? System.Buffers.ArrayPool<T>.Shared.Rent(n) : new T[n];
            rows.Span.CopyTo(a);
            return UpsertWorkAsync(table, a, n, pooled, ub, o, file, line, ct);
        }

        /// <summary>
        /// The bulk upsert of the work array a (n rows, returned to the pool when pooled: nothing keeps the rows after ManyCoreAsync, its chunk
        /// pipeline is flushed or failed inside it)
        /// </summary>
        async ValueTask<long> UpsertWorkAsync<T>(DbTable<T> table, T[] a, int n, bool pooled, DbUpsertBuilder<T> ub, DbWriteOptions o, String file, int line, CancellationToken ct)
        {
            try
            {
                table = TableOf(table);
                o ??= DbWriteOptions.Default;
                DbShapeBuilder.CheckWritable(table);
                if (n == 0)
                    return 0;
                n = UpsertPrepare(table, a, n, ub, o);
                return await ManyCoreAsync(table, new ReadOnlyMemory<T>(a, 0, n), DbWriteKind.Upsert, ub, o, file, line, ct);
            }
            finally
            {
                if (pooled)
                    System.Buffers.ArrayPool<T>.Shared.Return(a, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            }
        }

        #endregion//Row writes (core)

        #region Insert

        /// <summary>
        /// Insert ONE row. If the table has an identity column the generated value is returned AND written back to the row (class rows).
        /// Returns 0 if there's no identity column. Many rows: <see cref="InsertManyAsync{T}(DbTable{T}, IReadOnlyList{T}, DbWriteOptions, CancellationToken, string, int)"/>.
        /// </summary>
        public ValueTask<long> InsertAsync<T>(DbTable<T> table, T row, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            if (table == null)
                return ValueTask.FromException<long>(new ArgumentNullException(nameof(table)));
            return RowWriteAsync<T, long>(table, row, DbWriteKind.Insert, default, null, file, line, ct);
        }

        /// <summary>
        /// Insert ONE row into the default table of T, returns the generated id (0 without an identity column)
        /// </summary>
        public ValueTask<long> InsertAsync<T>(T row, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => RowWriteAsync<T, long>(null, row, DbWriteKind.Insert, default, null, file, line, ct);

        /// <summary>
        /// Insert many rows, see DbWriteOptions.Strategy (chunks of MaxBatchRows rows / MaxParameters on MySql, MaxBatchRows array rows on
        /// PostgreSql, pipelined: one round trip per window of chunks, see <see cref="DbWriteOptions"/>). Returns the number of rows inserted.
        /// Atomic: outside a transaction a write of more than one statement runs in its own transaction (BEGIN / COMMIT travel with the batch),
        /// a failed chunk leaves nothing written; inside a transaction the chunks are part of it.
        /// Identities are written back when options.ReturnIdentities (the default): RETURNING (PostgreSql / MariaDB / SQL Server OUTPUT) read
        /// per chunk; MySql with innodb_autoinc_lock_mode 0 / 1 (DbCapabilities.IdentityContiguous): one multi row INSERT per chunk, ids = first
        /// id + row index; lock mode 2 (the 8.x default): multi row INSERTs whose ids are proven from the first ids of consecutive statements
        /// (DbSession.ProvenIds.cs), else (other sessions' inserts interleave, fewer than 8 rows, stream forms) single row INSERTs with an id probe
        /// each (for big imports pass ReturnIdentities = false).
        /// </summary>
        public ValueTask<long> InsertManyAsync<T>(DbTable<T> table, IReadOnlyList<T> rows, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyListAsync(table ?? throw new ArgumentNullException(nameof(table)), rows, DbWriteKind.Insert, null, options, file, line, ct);

        /// <summary>
        /// Insert from (a slice of) a pooled / reused buffer, ex: struct rows in an array rented from ArrayPool. Rows are read, never copied.
        /// An advanced path: the ReadOnlyMemory forms of the *Many writes take a table (the default table forms take IReadOnlyList / IAsyncEnumerable).
        /// </summary>
        public ValueTask<long> InsertManyAsync<T>(DbTable<T> table, ReadOnlyMemory<T> rows, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), rows, DbWriteKind.Insert, null, options, file, line, ct);

        /// <summary>
        /// Streaming insert of any number of rows (imports, copies): rows are pulled, written in batches / streamed to the native loader,
        /// and never all held in memory. Returns the number of rows inserted. Outside a transaction each pipelined window is atomic (one
        /// transaction per round trip, see <see cref="DbWriteOptions"/>): a failure leaves the earlier windows written.
        /// </summary>
        public ValueTask<long> InsertManyAsync<T>(DbTable<T> table, IAsyncEnumerable<T> rows, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyStreamAsync(table ?? throw new ArgumentNullException(nameof(table)), rows, DbWriteKind.Insert, null, options, file, line, ct);

        /// <summary>
        /// Insert many rows into the default table of T, returns the number of rows inserted
        /// </summary>
        public ValueTask<long> InsertManyAsync<T>(IReadOnlyList<T> rows, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyListAsync<T>(null, rows, DbWriteKind.Insert, null, options, file, line, ct);

        /// <summary>
        /// Streaming insert into the default table of T, returns the number of rows inserted
        /// </summary>
        public ValueTask<long> InsertManyAsync<T>(IAsyncEnumerable<T> rows, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyStreamAsync<T>(null, rows, DbWriteKind.Insert, null, options, file, line, ct);

        /// <summary>
        /// Insert ONE row, ignore it if its key exists. Returns true if inserted. One atomic statement (no try / catch per
        /// row). MySql: INSERT IGNORE after client side validation of every value (length, range, NOT NULL: IGNORE would otherwise
        /// turn those errors into warnings and write truncated values), PostgreSql: ON CONFLICT DO NOTHING.
        /// </summary>
        public ValueTask<bool> InsertIgnoreAsync<T>(DbTable<T> table, T row, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            if (table == null)
                return ValueTask.FromException<bool>(new ArgumentNullException(nameof(table)));
            return RowWriteAsync<T, bool>(table, row, DbWriteKind.InsertIgnore, default, null, file, line, ct);
        }

        /// <summary>
        /// Insert ONE row into the default table of T, ignore it if its key exists. Returns true if inserted (same rules as the table form).
        /// </summary>
        public ValueTask<bool> InsertIgnoreAsync<T>(T row, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => RowWriteAsync<T, bool>(null, row, DbWriteKind.InsertIgnore, default, null, file, line, ct);

        /// <summary>
        /// Insert many rows, skipping rows whose key exists. Returns the number of rows INSERTED (skipped rows don't count), the same on every
        /// provider. Same validation rules as InsertIgnoreAsync.
        /// </summary>
        public ValueTask<long> InsertIgnoreManyAsync<T>(DbTable<T> table, IReadOnlyList<T> rows, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyListAsync(table ?? throw new ArgumentNullException(nameof(table)), rows, DbWriteKind.InsertIgnore, null, options, file, line, ct);

        /// <summary>
        /// Insert rows from a buffer, skipping rows whose key exists, returns the number of rows inserted
        /// (an advanced path: a table is required, like every ReadOnlyMemory form)
        /// </summary>
        public ValueTask<long> InsertIgnoreManyAsync<T>(DbTable<T> table, ReadOnlyMemory<T> rows, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), rows, DbWriteKind.InsertIgnore, null, options, file, line, ct);

        /// <summary>
        /// Streaming insert, skipping rows whose key exists, returns the number of rows inserted
        /// </summary>
        public ValueTask<long> InsertIgnoreManyAsync<T>(DbTable<T> table, IAsyncEnumerable<T> rows, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyStreamAsync(table ?? throw new ArgumentNullException(nameof(table)), rows, DbWriteKind.InsertIgnore, null, options, file, line, ct);

        /// <summary>
        /// Insert many rows into the default table of T, skipping rows whose key exists, returns the number of rows inserted
        /// </summary>
        public ValueTask<long> InsertIgnoreManyAsync<T>(IReadOnlyList<T> rows, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyListAsync<T>(null, rows, DbWriteKind.InsertIgnore, null, options, file, line, ct);

        /// <summary>
        /// Streaming insert into the default table of T, skipping rows whose key exists, returns the number of rows inserted
        /// </summary>
        public ValueTask<long> InsertIgnoreManyAsync<T>(IAsyncEnumerable<T> rows, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyStreamAsync<T>(null, rows, DbWriteKind.InsertIgnore, null, options, file, line, ct);

        #endregion//Insert

        #region Upsert

        static DbUpsertBuilder<T> Merge<T>(Action<IDbUpsert<T>> merge)
        {
            if (merge == null)
                return null;
            var ub = new DbUpsertBuilder<T>();
            merge(ub);
            return ub;
        }

        async ValueTask<DbUpsertResult> UpsertCoreAsync<T>(DbTable<T> table, T row, Action<IDbUpsert<T>> merge, String file, int line, CancellationToken ct)
        {
            var (affected, id) = await RowWriteAsync(table, row, DbWriteKind.Upsert, default, Merge(merge), file, line, ct);
            return new DbUpsertResult(affected == 1, affected == 2, id);
        }

        /// <summary>
        /// Insert ONE row or merge it into the existing row using [DbMerge] semantics (or per call overrides), one atomic statement.
        /// Use instead of get-then-insert/update pairs, insert-ignore + update pairs or read-modify-write counters.
        /// Columns without [DbMerge] are Set: on conflict they are OVERWRITTEN with the new row's values (Created would be reset too):
        /// use [DbMerge(DbMergeOp.Keep)] for "only on insert" columns, or m => m.Only(x => new { x.Name }) to update just some columns.
        /// Which existing row conflicts: see <see cref="IDbUpsert{T}.OnConflict{TCols}"/> (the one place the rule is stated).
        /// Result: Inserted or Updated, plus the identity for identity tables (see DbUpsertResult).
        /// </summary>
        public ValueTask<DbUpsertResult> UpsertAsync<T>(DbTable<T> table, T row, Action<IDbUpsert<T>> merge = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => UpsertCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), row, merge, file, line, ct);

        /// <summary>
        /// Insert ONE row into the default table of T or merge it into the existing row (same semantics and result as the table form)
        /// </summary>
        public ValueTask<DbUpsertResult> UpsertAsync<T>(T row, Action<IDbUpsert<T>> merge = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => UpsertCoreAsync<T>(null, row, merge, file, line, ct);

        /// <summary>
        /// Bulk upsert: rows are sorted by key (deadlock avoidance), de-duplicated (PostgreSql can't touch a row twice in one statement: rows with the
        /// same key are pre-merged client side with the same merge semantics, on every provider), batched by parameter limit / statement size.
        /// Returns the number of rows written AFTER de-duplication (inserted + updated), the same number on every provider.
        /// </summary>
        public ValueTask<long> UpsertManyAsync<T>(DbTable<T> table, IReadOnlyList<T> rows, Action<IDbUpsert<T>> merge = null, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => UpsertListAsync(table ?? throw new ArgumentNullException(nameof(table)), rows ?? throw new ArgumentNullException(nameof(rows)), Merge(merge), options, file, line, ct);

        /// <summary>
        /// Bulk upsert from (a slice of) a pooled buffer, rows are read, never copied. Returns the rows written after de-duplication.
        /// An advanced path (a table is required, like every ReadOnlyMemory form).
        /// </summary>
        public ValueTask<long> UpsertManyAsync<T>(DbTable<T> table, ReadOnlyMemory<T> rows, Action<IDbUpsert<T>> merge = null, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => UpsertListAsync(table ?? throw new ArgumentNullException(nameof(table)), rows, Merge(merge), options, file, line, ct);

        /// <summary>
        /// Streaming bulk upsert: rows are pulled in chunks of MaxBatchRows, each chunk sorted and de-duplicated (a key repeated in two chunks is
        /// merged twice, in order, by the server: the same result as one pass for every DbMergeOp). Returns the rows written after de-duplication.
        /// </summary>
        public ValueTask<long> UpsertManyAsync<T>(DbTable<T> table, IAsyncEnumerable<T> rows, Action<IDbUpsert<T>> merge = null, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyStreamAsync(table ?? throw new ArgumentNullException(nameof(table)), rows, DbWriteKind.Upsert, Merge(merge), options, file, line, ct);

        /// <summary>
        /// Bulk upsert into the default table of T, returns the rows written after de-duplication
        /// </summary>
        public ValueTask<long> UpsertManyAsync<T>(IReadOnlyList<T> rows, Action<IDbUpsert<T>> merge = null, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => UpsertListAsync<T>(null, rows ?? throw new ArgumentNullException(nameof(rows)), Merge(merge), options, file, line, ct);

        /// <summary>
        /// Streaming bulk upsert into the default table of T, returns the rows written after de-duplication
        /// </summary>
        public ValueTask<long> UpsertManyAsync<T>(IAsyncEnumerable<T> rows, Action<IDbUpsert<T>> merge = null, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ManyStreamAsync<T>(null, rows, DbWriteKind.Upsert, Merge(merge), options, file, line, ct);

        /// <summary>
        /// Flush an accumulator (rows pre-merged in memory with [DbMerge] semantics) into its table, see <see cref="DbAccumulator{TKey, T}"/>.
        /// Does NOT clear it (a retried transaction must write the same rows again): call acc.Clear() once the transaction committed.
        /// Returns the rows written.
        /// </summary>
        public ValueTask<long> UpsertManyAsync<TKey, T>(DbAccumulator<TKey, T> rows, DbWriteOptions options = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) where TKey : IEquatable<TKey>
        {
            ArgumentNullException.ThrowIfNull(rows);
            return ManyCoreAsync(rows.Table, rows.GetSorted(), DbWriteKind.Upsert, null, options, file, line, ct);
        }

        #endregion//Upsert

        #region Update

        ValueTask<bool> UpdateRowAsync<T>(DbTable<T> table, T row, DbColumnSet columns, String file, int line, CancellationToken ct)
        {
            // no async frame of its own: the usage errors go into the returned task, as from an async method
            if (row == null)
                return ValueTask.FromException<bool>(new ArgumentNullException(nameof(row)));
            if (columns.IsEmpty && !typeof(T).IsValueType && PartialRows.TryGetValue(row, out _))
                return ValueTask.FromException<bool>(new DbUsageException(String.Concat("UpdateAsync(row) of a ", typeof(T).Name, " read with Columns(...): the other members are not the stored values (update only the read columns: UpdateAsync(t, row, x => new { ... }))"), DbUsageRule.PartialRowUpdate, DbCallers.Text(file, line)));
            return RowWriteAsync<T, bool>(table, row, DbWriteKind.Update, columns, null, file, line, ct);
        }

        /// <summary>
        /// Update all value columns of a row by primary key. Returns false if there is no such row (use UpsertAsync if that's not an error).
        /// The row counts when it MATCHES, even if no value changed (matched rows on every provider).
        /// [DbVersion] members are checked and incremented, a mismatch throws <see cref="DbConcurrencyException"/>. An instance read with
        /// Columns(...) throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.PartialRowUpdate"/>).
        /// </summary>
        public ValueTask<bool> UpdateAsync<T>(DbTable<T> table, T row, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => UpdateRowAsync(table ?? throw new ArgumentNullException(nameof(table)), row, default, file, line, ct);

        /// <summary>
        /// Partial update with a column set kept in a static field (no expression tree per call): static readonly DbColumnSet PriceOnly = DbColumns&lt;Product&gt;.Of(x => x.Price);
        /// </summary>
        public ValueTask<bool> UpdateAsync<T>(DbTable<T> table, T row, DbColumnSet columns, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(table);
            if (columns.IsEmpty)
                throw new ArgumentException("The column set is empty", nameof(columns));
            return UpdateRowAsync(table, row, columns, file, line, ct);
        }

        /// <summary>
        /// Partial update by primary key: UpdateAsync(users, user, x => new { x.Pwd, x.MustResetPassword }).
        /// </summary>
        public ValueTask<bool> UpdateAsync<T, TCols>(DbTable<T> table, T row, Expression<Func<T, TCols>> columns, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(columns);
            return UpdateRowAsync(table, row, table.Map.ResolveSet(columns), file, line, ct);
        }

        /// <summary>
        /// Update all value columns of a row in the default table of T (by primary key), false if the row doesn't exist
        /// </summary>
        public ValueTask<bool> UpdateAsync<T>(T row, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => UpdateRowAsync<T>(null, row, default, file, line, ct);

        /// <summary>
        /// Partial update of a row in the default table of T (by primary key), false if the row doesn't exist
        /// </summary>
        public ValueTask<bool> UpdateAsync<T, TCols>(T row, Expression<Func<T, TCols>> columns, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(columns);
            return UpdateRowAsync<T>(null, row, DbTypeMap<T>.Instance.ResolveSet(columns), file, line, ct);
        }

        async ValueTask<long> UpdateWhereCoreAsync<T>(DbTable<T> table, Action<IDbUpdate<T>> update, String file, int line, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(update);
            Enter(file, line);
            try
            {
                var b = DbBuilderPool<DbUpdateBuilder<T>>.Rent();
                var v = DbParamValues.Rent();
                try
                {
                    DbStatement st;
                    int? timeout;
                    try
                    {
                        b.Init(TheDb, TableOf(table));
                        update(b);
                        await ReadyAsync(b.Table, ct);
                        st = DbShapeBuilder.Update(b, v);
                        timeout = b.Timeout;
                    }
                    finally
                    {
                        b.Reset();
                        DbBuilderPool<DbUpdateBuilder<T>>.Return(b);
                    }
                    var cmd = StartNonQuery(st, v, timeout, file, line, ct, out var prepare, out var start);
                    if (cmd == null)
                        return await NonQueryAsync(st, v, timeout, file, line, ct);
                    int n;
                    try
                    {
                        await prepare;
                        n = await cmd.ExecuteNonQueryAsync(ct);
                    }
                    catch (Exception ex)
                    {
                        var w = NonQueryFailed(st, v, file, line, start, ex);
                        if (w != null)
                            throw w;
                        throw;
                    }
                    return NonQueryDone(st, v, file, line, start, cmd, n);
                }
                finally
                {
                    DbParamValues.Return(v);
                }
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// Set based update on the default table of T: s.UpdateWhereAsync&lt;Customer&gt;(x => { x.Set(y => y.Email, "x"); x.Where(...); })
        /// </summary>
        public ValueTask<long> UpdateWhereAsync<T>(Action<IDbUpdate<T>> update, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => UpdateWhereCoreAsync<T>(null, update, file, line, ct);

        /// <summary>
        /// Set based update (atomic increments, bulk state changes), returns the rows MATCHED by the Where (also those whose values didn't change:
        /// MySql runs with found rows, so the count is the same on every provider).
        /// </summary>
        public ValueTask<long> UpdateWhereAsync<T>(DbTable<T> table, Action<IDbUpdate<T>> update, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => UpdateWhereCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), update, file, line, ct);

        /// <summary>
        /// Add a delta to a counter column of the rows matching a predicate, one atomic statement (UPDATE .. SET c = c + @d WHERE ..: the same
        /// SQL as UpdateWhereAsync with Add, a nullable column counts NULL as 0). The where is required (use UpdateWhereAsync with AllRows() to
        /// change every row). Returns the rows MATCHED (also when the delta is 0).
        /// <code>
        /// await s.IncrementAsync(questions, x => x.UseCount, 1, x => x.Id == id);
        /// </code>
        /// </summary>
        public ValueTask<long> IncrementAsync<T, TValue>(DbTable<T> table, Expression<Func<T, TValue>> member, TValue delta, Expression<Func<T, bool>> where, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(member);
            ArgumentNullException.ThrowIfNull(where);
            return IncrementCoreAsync(table, member, delta, where, file, line, ct);
        }

        async ValueTask<long> IncrementCoreAsync<T, TValue>(DbTable<T> table, Expression<Func<T, TValue>> member, TValue delta, Expression<Func<T, bool>> where, String file, int line, CancellationToken ct)
        {
            Enter(file, line);
            try
            {
                var b = DbBuilderPool<DbUpdateBuilder<T>>.Rent();
                var v = DbParamValues.Rent();
                try
                {
                    DbStatement st;
                    try
                    {
                        b.Init(TheDb, table);
                        b.Add(member, delta);
                        b.Where(where);
                        await ReadyAsync(table, ct);
                        st = DbShapeBuilder.Update(b, v);
                    }
                    finally
                    {
                        b.Reset();
                        DbBuilderPool<DbUpdateBuilder<T>>.Return(b);
                    }
                    var cmd = StartNonQuery(st, v, null, file, line, ct, out var prepare, out var start);
                    if (cmd == null)
                        return await NonQueryAsync(st, v, null, file, line, ct);
                    int n;
                    try
                    {
                        await prepare;
                        n = await cmd.ExecuteNonQueryAsync(ct);
                    }
                    catch (Exception ex)
                    {
                        var w = NonQueryFailed(st, v, file, line, start, ex);
                        if (w != null)
                            throw w;
                        throw;
                    }
                    return NonQueryDone(st, v, file, line, start, cmd, n);
                }
                finally
                {
                    DbParamValues.Return(v);
                }
            }
            finally
            {
                Exit();
            }
        }

        #endregion//Update

        #region Delete

        async ValueTask<long> DeleteCoreAsync<T>(DbTable<T> table, Action<IDbDelete<T>> delete, Expression<Func<T, bool>> where, String file, int line, CancellationToken ct)
        {
            Enter(file, line);
            try
            {
                var b = DbBuilderPool<DbDeleteBuilder<T>>.Rent();
                var v = DbParamValues.Rent();
                try
                {
                    DbStatement st;
                    int? timeout;
                    int chunk;
                    try
                    {
                        b.Init(TheDb, TableOf(table));
                        if (where != null)
                            b.Where(where);
                        delete?.Invoke(b);
                        chunk = b.ChunkRows;
                        await ReadyAsync(b.Table, ct);
                        st = DbShapeBuilder.Delete(b, v);
                        timeout = b.Timeout;
                    }
                    finally
                    {
                        b.Reset();
                        DbBuilderPool<DbDeleteBuilder<T>>.Return(b);
                    }
                    if (chunk <= 0)
                    {
                        // one async frame: the connector's execution is awaited here (see StartNonQuery)
                        var cmd = StartNonQuery(st, v, timeout, file, line, ct, out var prepare, out var start);
                        if (cmd == null)
                            return await NonQueryAsync(st, v, timeout, file, line, ct);
                        int rows;
                        try
                        {
                            await prepare;
                            rows = await cmd.ExecuteNonQueryAsync(ct);
                        }
                        catch (Exception ex)
                        {
                            var w = NonQueryFailed(st, v, file, line, start, ex);
                            if (w != null)
                                throw w;
                            throw;
                        }
                        return NonQueryDone(st, v, file, line, start, cmd, rows);
                    }
                    long total = 0;
                    for (; ; )
                    {
                        var n = await NonQueryAsync(st, v, timeout, file, line, ct);
                        total += n;
                        if (n < chunk)
                            return total;
                    }
                }
                finally
                {
                    DbParamValues.Return(v);
                }
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// Delete a row by primary key, returns true if deleted.
        /// </summary>
        public ValueTask<bool> DeleteAsync<T>(DbTable<T> table, T row, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            if (table == null)
                return ValueTask.FromException<bool>(new ArgumentNullException(nameof(table)));
            return RowWriteAsync<T, bool>(table, row, DbWriteKind.Delete, default, null, file, line, ct);
        }

        /// <summary>
        /// Delete by predicate, returns rows affected.
        /// </summary>
        public ValueTask<long> DeleteAsync<T>(DbTable<T> table, Expression<Func<T, bool>> where, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => DeleteCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), null, where ?? throw new ArgumentNullException(nameof(where)), file, line, ct);

        /// <summary>
        /// Delete with a builder (Chunked, KeepFirst, Limit, AllRows), returns rows affected
        /// </summary>
        public ValueTask<long> DeleteAsync<T>(DbTable<T> table, Action<IDbDelete<T>> delete, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => DeleteCoreAsync(table ?? throw new ArgumentNullException(nameof(table)), delete ?? throw new ArgumentNullException(nameof(delete)), null, file, line, ct);

        /// <summary>
        /// Delete a row of the default table of T by primary key, true if deleted
        /// </summary>
        public ValueTask<bool> DeleteAsync<T>(T row, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => RowWriteAsync<T, bool>(null, row, DbWriteKind.Delete, default, null, file, line, ct);

        /// <summary>
        /// Delete the rows of the default table of T matching a predicate, returns rows affected
        /// </summary>
        public ValueTask<long> DeleteAsync<T>(Expression<Func<T, bool>> where, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => DeleteCoreAsync<T>(null, null, where ?? throw new ArgumentNullException(nameof(where)), file, line, ct);

        /// <summary>
        /// Empty a table instantly (TRUNCATE). Not transactional on every provider (MySql: DDL; others: different locking), so it throws
        /// <see cref="DbUsageException"/> (<see cref="DbUsageRule.TruncateInTransaction"/>) inside a transaction on EVERY provider (portable rule). Inside a transaction use DeleteAsync(t, x => x.AllRows()).
        /// </summary>
        public async ValueTask TruncateAsync(DbTable table, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(table);
            Enter(file, line);
            try
            {
                if (Tx != null)
                    throw new DbUsageException(String.Concat("TruncateAsync(", table.Ref.Quoted, ") inside a transaction: TRUNCATE isn't transactional on every provider, use DeleteAsync(t, x => x.AllRows())"), DbUsageRule.TruncateInTransaction, DbCallers.Text(file, line));
                DbShapeBuilder.CheckWritable(table);
                await ReadyAsync(table, ct);
                await NonQueryAsync(TheDb.TextStatement(TheDb.Dialect.Truncate(table.Def), DbStatementKind.Ddl, table.Ref), NoValues, null, file, line, ct);
            }
            finally
            {
                Exit();
            }
        }

        #endregion//Delete

        #region Raw SQL

        // The public methods taking a DbSqlHandler (a ref struct) are NOT async: they build the DbStatement synchronously from the handler,
        // then return the ValueTask of an async helper (a ref struct can't live in an async state machine).

        void CheckRaw(DbStatement st, IReadOnlyList<String> providers, bool write, String file, int line)
        {
            var p = TheDb.Params;
            if (write && p.ReadOnly)
                throw new DbStatementException(String.Concat("The Database is read only: raw SQL writes (ExecuteAsync) are rejected before anything is sent (at ", DbCallers.Text(file, line), ")"), null, DbErrorKind.ReadOnly, st.Id, DbCallers.Text(file, line), st.Table, null);
            var variants = providers != null && providers.Count > 0;
            if (!variants && p.RawSql == DbRawSqlPolicy.PerProviderOnly)
                throw new DbUsageException("Single text raw SQL is not allowed (DbParams.RawSql = PerProviderOnly): use per provider variants (sql => sql.For(\"MySql\", $\"...\"))", DbUsageRule.RawSqlNotAllowed, DbCallers.Text(file, line));
            var first = TheDb.TheDiagnostics.RawSql(file, line, st, providers);
            if (first && !variants && p.RawSql == DbRawSqlPolicy.Warn)
                TheDb.Msg?.AddMessage(String.Concat(TheDb.LogPrefix, "Single text raw SQL at ", DbCallers.Text(file, line), " (DbParams.RawSql = Warn): ", st.Text), MessageLevels.Warning);
            if (TheDb.Dialect.ChangesSessionState(st.Text))
                Changes |= DbSessionChanges.Unknown;
        }

        async ValueTask<long> ExecuteRawAsync(DbSql sql, IReadOnlyList<String> providers, bool owned, String file, int line, CancellationToken ct)
        {
            try
            {
                Enter(file, line);
                try
                {
                    CheckRaw(sql.Statement, providers, true, file, line);
                    var st = sql.Statement;
                    var v = sql.Values ?? NoValues;
                    var cmd = StartNonQuery(st, v, sql.TimeoutSeconds, file, line, ct, out var prepare, out var start);
                    if (cmd == null)
                        return await NonQueryAsync(st, v, sql.TimeoutSeconds, file, line, ct);
                    int rows;
                    try
                    {
                        await prepare;
                        rows = await cmd.ExecuteNonQueryAsync(ct);
                    }
                    catch (Exception ex)
                    {
                        var w = NonQueryFailed(st, v, file, line, start, ex);
                        if (w != null)
                            throw w;
                        throw;
                    }
                    return NonQueryDone(st, v, file, line, start, cmd, rows);
                }
                finally
                {
                    Exit();
                }
            }
            finally
            {
                if (owned)
                    sql.Dispose();
            }
        }

        async ValueTask<List<T>> QueryRawAsync<T>(DbSql sql, IReadOnlyList<String> providers, int max, String file, int line, CancellationToken ct)
        {
            try
            {
                Enter(file, line);
                try
                {
                    CheckRaw(sql.Statement, providers, false, file, line);
                    return await RawRowsAsync<T>(sql.Statement, sql.Values ?? NoValues, sql.TimeoutSeconds, file, line, max, ct);
                }
                finally
                {
                    Exit();
                }
            }
            finally
            {
                sql.Dispose();
            }
        }

        /// <summary>
        /// Raw QueryFirstOrDefaultAsync in one async frame that waits for the server (like the single row reads of DbSession.Single.cs): no
        /// QueryRawAsync + RawRowsAsync + a one element list
        /// </summary>
        async ValueTask<T> QueryFirstRawAsync<T>(DbSql sql, String file, int line, CancellationToken ct)
        {
            try
            {
                Enter(file, line);
                try
                {
                    var st = sql.Statement;
                    CheckRaw(st, null, false, file, line);
                    var v = sql.Values ?? NoValues;
                    var timeout = sql.TimeoutSeconds;
                    var cmd = StartReader(st, v, timeout, file, line, ct, out var res, out var prepare);
                    if (cmd == null)
                        res = await ReaderAsync(st, v, timeout, file, line, Testing.DbFakeExpect.Rows, ct);
                    else
                    {
                        try
                        {
                            await prepare;
                            res.Reader = await cmd.ExecuteReaderAsync(ct);
                        }
                        catch (Exception ex)
                        {
                            var w = ReaderDone(res, ex);
                            if (w != null)
                                throw w;
                            throw;
                        }
                    }
                    return await RawFirstAsync<T>(res, st, ct);
                }
                finally
                {
                    Exit();
                }
            }
            finally
            {
                sql.Dispose();
            }
        }

        async ValueTask<T> QueryScalarRawAsync<T>(DbSql sql, String file, int line, CancellationToken ct)
        {
            try
            {
                Enter(file, line);
                try
                {
                    CheckRaw(sql.Statement, null, false, file, line);
                    // one async frame: the execution is awaited here, the value read by FinishScalarAsync (synchronous when buffered)
                    var st = sql.Statement;
                    var v = sql.Values ?? NoValues;
                    var cmd = StartReader(st, v, sql.TimeoutSeconds, file, line, ct, out var res, out var prepare);
                    if (cmd == null)
                        res = await ReaderAsync(st, v, sql.TimeoutSeconds, file, line, Testing.DbFakeExpect.Scalar, ct);
                    else
                    {
                        try
                        {
                            await prepare;
                            res.Reader = await cmd.ExecuteReaderAsync(ct);
                        }
                        catch (Exception ex)
                        {
                            var w = ReaderDone(res, ex);
                            if (w != null)
                                throw w;
                            throw;
                        }
                    }
                    return ScalarResult(await FinishScalarAsync<T>(res, ct), st);
                }
                finally
                {
                    Exit();
                }
            }
            finally
            {
                sql.Dispose();
            }
        }

        async ValueTask<DbReader> ReaderRawAsync(DbSql sql, bool owned, String file, int line, CancellationToken ct)
        {
            Enter(file, line);
            try
            {
                CheckRaw(sql.Statement, null, false, file, line);
                var res = await ReaderAsync(sql.Statement, sql.Values ?? NoValues, sql.TimeoutSeconds, file, line, Testing.DbFakeExpect.Rows, ct);
                return new DbReader(this, res, owned ? sql : null);
            }
            catch
            {
                if (owned)
                    sql.Dispose();
                Exit();
                throw;
            }
        }

        /// <summary>
        /// Execute raw SQL (interpolated: values become parameters, tables / columns are quoted), returns rows affected.
        /// <code>
        /// await s.ExecuteAsync($"UPDATE {t} SET {t.Col(x => x.DiscSize)} = {t.Col(x => x.DiscSize)} + {delta} WHERE {t.Col(x => x.Id)} = {id}");
        /// </code>
        /// </summary>
        public ValueTask<long> ExecuteAsync([InterpolatedStringHandlerArgument("")] DbSqlHandler sql, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ExecuteRawAsync(sql.ToStatement(DbStatementKind.Raw), null, true, file, line, ct);

        /// <summary>
        /// Raw SQL with one variant per provider (see DbProviderSql)
        /// </summary>
        public ValueTask<long> ExecuteAsync(Action<DbProviderSql> variants, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            var sql = DbProviderSql.ToStatement(this, variants, DbStatementKind.Raw, out var providers);
            return ExecuteRawAsync(sql, providers, true, file, line, ct);
        }

        /// <summary>
        /// Raw query with one variant per provider (see DbProviderSql), mapped like <see cref="QueryAsync{T}(DbSqlHandler, CancellationToken, string, int)"/>
        /// </summary>
        public ValueTask<List<T>> QueryAsync<T>(Action<DbProviderSql> variants, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            var sql = DbProviderSql.ToStatement(this, variants, DbStatementKind.Raw, out var providers);
            return QueryRawAsync<T>(sql, providers, int.MaxValue, file, line, ct);
        }

        /// <summary>
        /// Execute a pre built statement
        /// </summary>
        public ValueTask<long> ExecuteAsync(DbSql sql, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(sql);
            return ExecuteRawAsync(sql, null, false, file, line, ct);
        }

        /// <summary>
        /// Raw query mapped to T by column name (row types, DTOs, records: the safe choice) or by position (value tuples, scalars: element names are
        /// compile time only). Positional mapping checks the column COUNT and types, and throws <see cref="DbUsageException"/>
        /// (<see cref="DbUsageRule.ResultShape"/>) on a mismatch, but two columns of the same type
        /// swapped in the SQL can't be detected: prefer a record for more than two columns.
        /// <code>
        /// var top = await s.QueryAsync&lt;(long MemberId, long Wins)&gt;($"SELECT {b.Col(x => x.MemberId)}, COUNT(*) FROM {b} GROUP BY 1 ORDER BY 2 DESC LIMIT {n}");
        /// </code>
        /// Big raw results: ReaderAsync (forward only, nothing buffered).
        /// </summary>
        public ValueTask<List<T>> QueryAsync<T>([InterpolatedStringHandlerArgument("")] DbSqlHandler sql, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => QueryRawAsync<T>(sql.ToStatement(DbStatementKind.Raw), null, int.MaxValue, file, line, ct);

        /// <summary>
        /// First row of a raw query mapped to T, or default
        /// </summary>
        public ValueTask<T> QueryFirstOrDefaultAsync<T>([InterpolatedStringHandlerArgument("")] DbSqlHandler sql, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => QueryFirstRawAsync<T>(sql.ToStatement(DbStatementKind.Raw), file, line, ct);

        /// <summary>
        /// First column of the first row. Same rule as ScalarAsync: no row / NULL gives null for a nullable T and throws <see cref="DbUsageException"/>
        /// (<see cref="DbUsageRule.NullScalar"/>) for a non nullable T
        /// </summary>
        public ValueTask<T> QueryScalarAsync<T>([InterpolatedStringHandlerArgument("")] DbSqlHandler sql, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => QueryScalarRawAsync<T>(sql.ToStatement(DbStatementKind.Raw), file, line, ct);

        /// <summary>
        /// A reader for anything else (multiple result sets, reading several row types per row with offsets).
        /// The reader owns the command, disposing it frees the connection for the next statement.
        /// </summary>
        public ValueTask<DbReader> ReaderAsync([InterpolatedStringHandlerArgument("")] DbSqlHandler sql, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => ReaderRawAsync(sql.ToStatement(DbStatementKind.Raw), true, file, line, ct);

        /// <summary>
        /// A reader for a pre built statement (DbSql.Create / DbSqlFragment, ex: SQL assembled in several steps)
        /// </summary>
        public ValueTask<DbReader> ReaderAsync(DbSql sql, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0)
        {
            ArgumentNullException.ThrowIfNull(sql);
            return ReaderRawAsync(sql, false, file, line, ct);
        }

        #endregion//Raw SQL

        #region Dynamic tables

        /// <summary>
        /// Select from a table without a row type (see Database.DynTableAsync). Filters / order / columns by column name, values are typed per column
        /// from the catalog. Rows are buffered in one columnar <see cref="DbDynRows"/> (one typed array per column, no object per row, no boxing).
        /// </summary>
        public ValueTask<DbDynRows> SelectAsync(DbDynTable table, Action<IDbDynSelect> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => DbDynExec.SelectAsync(this, table, query, file, line, ct);

        /// <summary>
        /// Stream rows of a dynamic table. Each <see cref="DbDynRow"/> is a view over the reader, valid until the next row (copy values you keep
        /// with CopyTo / Get).
        /// </summary>
        public IAsyncEnumerable<DbDynRow> StreamAsync(DbDynTable table, Action<IDbDynSelect> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => DbDynExec.StreamAsync(this, table, query, file, line, ct);

        /// <summary>
        /// Count the rows of a dynamic table (with the query's filter)
        /// </summary>
        public ValueTask<long> CountAsync(DbDynTable table, Action<IDbDynSelect> query = null, CancellationToken ct = default,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => DbDynExec.CountAsync(this, table, query, file, line, ct);

        #endregion//Dynamic tables

        #region Diagnostics

        /// <summary>
        /// EXPLAIN (FORMAT=JSON / ANALYZE optional) for a typed query, returns the plan as text.
        /// </summary>
        [DbSupport(DbTargets.MsSql, DbSupportLevel.None, "estimated plans only", Argument = "analyze")]
        [DbSupport(DbTargets.Sqlite | DbTargets.Oracle | DbTargets.Db2, DbSupportLevel.None, "estimated plans only", Argument = "analyze")]
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "EXPLAIN QUERY PLAN has no costs")]
        public async ValueTask<String> ExplainAsync<T>(DbTable<T> table, Action<IDbSelect<T>> query, bool analyze = false, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(table);
            Enter(null, 0);
            try
            {
                var b = await SelectStatementAsync(table, query, null, DbSelectMode.Rows, null, 0, 0, ct);
                try
                {
                    var d = TheDb.Dialect;
                    if (d.PlanMode != null)
                    {
                        // a plan mode instead of a prefix (SQL Server SHOWPLAN_XML): the estimated plan as XML, nothing runs
                        if (analyze)
                            throw new DbUsageException(String.Concat("ExplainAsync(analyze: true) is not supported by ", d.GetType().Name, ": the estimated plan only (analyze: false)"), DbUsageRule.NotSupportedByProvider);
                        return await PlanTextAsync(b.St, b.V.ToArray(), ct);
                    }
                    var w = new DbSqlWriter(d, b.St.Text.Length + 32);
                    String text;
                    try
                    {
                        d.Explain(ref w, analyze);
                        w.Append(b.St.Text);
                        text = w.ToText();
                    }
                    finally
                    {
                        w.Dispose();
                    }
                    var st = new DbStatement(text, DbStatementKind.Raw, b.St.Params, b.St.Table, DbStatement.MakeId(DbStatementKind.Raw, b.St.Table, text), 0, null) { Dialect = d, Sensitive = b.St.Sensitive };
                    if (d.ExplainRows)
                    {
                        // (id, parent, notused, detail) rows (SQLite EXPLAIN QUERY PLAN): the details as an indented tree
                        var rows = await RawRowsAsync<DbExplainRow>(st, b.V, b.Timeout, null, 0, int.MaxValue, ct);
                        return DbExplainRow.ToText(rows);
                    }
                    var lines = await RawRowsAsync<String>(st, b.V, b.Timeout, null, 0, int.MaxValue, ct);
                    return String.Join("\n", lines);
                }
                finally
                {
                    DbParamValues.Return(b.V);
                }
            }
            finally
            {
                Exit();
            }
        }

        #endregion//Diagnostics

        /// <summary>
        /// Undo the session's changes (see the class rules) and return the connection to the pool (or close it, see rule 4)
        /// </summary>
        public ValueTask DisposeAsync() => DisposeCoreAsync();

#if DEBUG
        /// <summary>
        /// Debug only: session id, state, transaction and what holds it
        /// </summary>
        public override String ToString() => !IsOpen ? "Session (closed)" : String.Concat("Session #", SessionId.ToString(), Tx == null ? "" : " in " + Tx.ToString(), BusyFlag != 0 ? " busy at " + DbCallers.Text(BusyFile, BusyLine) : "", Changes == DbSessionChanges.None ? "" : " changes " + Changes.ToString(), CurrentStatement == null ? "" : " running " + CurrentStatement.Id);
#endif//DEBUG
    }


    /// <summary>
    /// A transaction (or savepoint when nested). Rollback on dispose if not committed.
    /// </summary>
    /// <remarks>
    /// Lifetime: from <see cref="DbSession.BeginAsync"/> to its disposal / commit / rollback; don't keep a reference past that.
    /// Everyday code does not use it directly: <c>db.RunAsync(mode, work)</c> begins, commits, rolls back and retries for you. Thread safety: none
    /// (it belongs to its session). Relation: <see cref="DbTxMode"/> picks the isolation; nested transactions are savepoints of the outermost one.
    /// </remarks>
    public sealed class DbTx : IAsyncDisposable
    {
        internal DbTx(DbSession s, DbTx parent, DbTxMode mode, String savepoint)
        {
            S = s;
            Parent = parent;
            TheMode = mode;
            Savepoint = savepoint;
            Root = parent?.Root ?? this;
            Depth = parent == null ? 0 : parent.Depth + 1;
            Generation = s.Generation;
        }

        internal readonly DbSession S;
        internal readonly DbTx Parent;
        internal readonly DbTx Root;
        internal readonly String Savepoint;
        internal readonly int Depth;
        readonly DbTxMode TheMode;
        int Generation;

        /// <summary>
        /// An own transaction of a write (WriteBatchAsync, a bulk write): reused by the session for its next own transaction (never handed
        /// out by BeginAsync / RunAsync: an application reference to a reused instance would act on a later transaction)
        /// </summary>
        internal bool Internal;

        /// <summary>
        /// Reuse an ended internal transaction for the next own transaction of its session
        /// </summary>
        internal void Reuse()
        {
            Generation = S.Generation;
            BeginSent = false;
            State = 0;
            Committed = null;
            RolledBack = null;
            FailedWith = null;
        }

        /// <summary>
        /// The BEGIN was sent (lazily, with the first statement)
        /// </summary>
        internal bool BeginSent;

        /// <summary>
        /// 0 = active, 1 = committed / released, 2 = rolled back
        /// </summary>
        internal int State;

        /// <summary>
        /// The kind of the first statement that failed while this was the innermost transaction / savepoint (null = none): on a server where
        /// an error ends the transaction, its commit is refused
        /// </summary>
        internal DbErrorKind? FailedWith;

        internal List<Func<DbSession, ValueTask>> Committed;
        internal List<Action> RolledBack;

        void Check()
        {
            if (S.Generation != Generation)
                throw new DbUsageException("The transaction belongs to a session that was disposed", DbUsageRule.Disposed);
        }

        /// <summary>
        /// The mode this transaction was started with (a nested savepoint reports the mode of its outermost transaction).
        /// </summary>
        public DbTxMode Mode => TheMode;

        /// <summary>
        /// True for a nested "transaction" (savepoint)
        /// </summary>
        public bool IsSavepoint => Parent != null;

        /// <summary>
        /// Commit (a savepoint is released instead). Runs the OnCommitted actions after the outermost commit.
        /// </summary>
        public ValueTask CommitAsync(CancellationToken ct = default)
        {
            Check();
            return S.CommitTxAsync(this, null, 0, ct);
        }

        /// <summary>
        /// Roll back explicitly (a savepoint rolls back to itself). Runs the OnRolledBack actions.
        /// </summary>
        public ValueTask RollbackAsync(CancellationToken ct = default)
        {
            Check();
            return S.RollbackTxAsync(this, null, 0, ct);
        }

        /// <summary>
        /// Work to run after a successful commit (on the same session, outside the transaction), ex: hot row upserts after commit.
        /// Exceptions are logged and rethrown as an AggregateException after all actions ran.
        /// </summary>
        /// <remarks>On a savepoint (nested BeginAsync) the action is attached to the OUTERMOST transaction: it runs after the real COMMIT, never at
        /// RELEASE SAVEPOINT, and is dropped if the savepoint is rolled back.</remarks>
        public void OnCommitted(Func<DbSession, ValueTask> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            Check();
            if (State != 0)
                throw new DbUsageException("The transaction already ended", DbUsageRule.Disposed);
            (Committed ??= new()).Add(action);
        }

        /// <summary>
        /// Work to run if the transaction is rolled back (clean up caches etc).
        /// </summary>
        public void OnRolledBack(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            Check();
            if (State != 0)
                throw new DbUsageException("The transaction already ended", DbUsageRule.Disposed);
            (RolledBack ??= new()).Add(action);
        }

        /// <summary>
        /// End the transaction: an uncommitted one is rolled back (never committed implicitly).
        /// </summary>
        public ValueTask DisposeAsync()
        {
            if (State != 0 || S.Generation != Generation)
                return ValueTask.CompletedTask;
            return S.RollbackTxAsync(this, null, 0, CancellationToken.None);
        }

#if DEBUG
        /// <summary>
        /// Debug only: mode, depth and state
        /// </summary>
        public override String ToString() => String.Concat(IsSavepoint ? "Savepoint " + Savepoint : "Transaction", " ", TheMode.ToString(), " depth ", Depth.ToString(), State == 0 ? (Root.BeginSent ? " (begun)" : " (pending)") : State == 1 ? " (committed)" : " (rolled back)");
#endif//DEBUG
    }


    /// <summary>
    /// Raw reader wrapper (owns the command), with typed row reads at offsets.
    /// </summary>
    /// <remarks>
    /// Lifetime: from <c>ReaderAsync</c> until disposed; while open the session is busy (no other statement on it). Not thread safe.
    /// For hand written SQL whose result is not one table (joins, several result sets); everything that maps to one row type is easier
    /// with <c>QueryAsync&lt;T&gt;</c> or a cursor.
    /// </remarks>
    public sealed class DbReader : IAsyncDisposable
    {
        internal DbReader(DbSession s, DbSession.DbResult res, DbSql owned)
        {
            S = s;
            Res = res;
            Owned = owned;
            Generation = s.Generation;
        }

        readonly DbSession S;
        readonly DbSession.DbResult Res;
        readonly DbSql Owned;
        readonly int Generation;
        bool Disposed;
        Dictionary<(Type, int, int), Object> Readers;

        DbDataReader R
        {
            get
            {
                if (Disposed || S.Generation != Generation)
                    throw new DbUsageException("The reader was disposed", DbUsageRule.Disposed);
                return Res.Reader;
            }
        }

        /// <summary>
        /// The underlying ADO.NET reader, for provider specific reads. Reading through it is allowed; closing it is not (dispose this wrapper).
        /// </summary>
        public DbDataReader Inner => R;

        /// <summary>
        /// Advance to the next row of the current result set. False at its end.
        /// </summary>
        public async ValueTask<bool> ReadAsync(CancellationToken ct = default)
        {
            var r = R;
            try
            {
                if (!await r.ReadAsync(ct))
                    return false;
                ++Res.Rows;
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not DbException)
            {
                throw Res.Fail(ex);
            }
        }

        /// <summary>
        /// Advance to the next result set (several statements in one command). False when there is none.
        /// </summary>
        public async ValueTask<bool> NextResultAsync(CancellationToken ct = default)
        {
            var r = R;
            Readers = null;
            try
            {
                return await r.NextResultAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not DbException)
            {
                throw Res.Fail(ex);
            }
        }

        DbRowReader<T> ReaderOf<T>(int offset, int count)
        {
            var key = (typeof(T), offset, count);
            Readers ??= new();
            if (Readers.TryGetValue(key, out var o))
                return (DbRowReader<T>)o;
            var rr = DbMaterializer<T>.Build(R, offset, count, null, S.TheDb.Params.Converters);
            Readers.Add(key, rr);
            return rr;
        }

        /// <summary>
        /// Read the current row (from column offset, mapping by name within [offset, offset + count of T's columns))
        /// </summary>
        public T Read<T>(int offset = 0)
        {
            T row = default;
            ReadInto(ref row, offset);
            return row;
        }

        /// <summary>
        /// Read the current row into an existing instance (class: filled in place; struct: by ref), the same mapping rules as <see cref="Read{T}(int)"/>.
        /// </summary>
        public void ReadInto<T>(ref T row, int offset = 0)
        {
            var r = R;
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            var count = Math.Min(DbTypeMap<T>.Instance.Members.Count, r.FieldCount - offset);
            ReaderOf<T>(offset, Math.Max(0, count)).Read(r, ref row);
        }

        /// <summary>
        /// A join row of two types, for SQL written with the tables' column lists (so the offsets are known, never a.* / b.*):
        ///  SELECT {a.ColumnList("a")}, {b.ColumnList("b")} FROM {a} a JOIN {b} b ON ..." then var (x, y) = r.Read&lt;A, B&gt;();
        /// Columns are matched by name inside each type's range, a count mismatch throws <see cref="DbUsageException"/>
        /// (<see cref="DbUsageRule.ResultShape"/>, no silent misalignment).
        /// </summary>
        public (T1, T2) Read<T1, T2>()
        {
            var r = R;
            var n1 = DbTypeMap<T1>.Instance.Members.Count;
            var n2 = DbTypeMap<T2>.Instance.Members.Count;
            if (n1 + n2 != r.FieldCount)
                throw new DbUsageException(String.Concat("The result has ", r.FieldCount.ToString(), " columns, ", typeof(T1).Name, " + ", typeof(T2).Name, " have ", (n1 + n2).ToString()), DbUsageRule.ResultShape);
            T1 a = default;
            T2 b = default;
            ReaderOf<T1>(0, n1).Read(r, ref a);
            ReaderOf<T2>(n1, n2).Read(r, ref b);
            return (a, b);
        }

        /// <summary>
        /// Number of columns a table's ColumnList writes (the offset of the next type in a joined row)
        /// </summary>
        public static int ColumnCount<T>(DbTable<T> table)
        {
            ArgumentNullException.ThrowIfNull(table);
            return table.Def.Columns.Count;
        }

        /// <summary>
        /// Typed column read, null safe (default for DBNull)
        /// </summary>
        public T Get<T>(int ordinal) => DbPositional<T>.Scalar(R, ordinal);

        /// <summary>
        /// Close the reader (unread rows are discarded) and make the session usable again.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (Disposed)
                return;
            Disposed = true;
            try
            {
                await Res.CloseAsync();
            }
            finally
            {
                Owned?.Dispose();
                if (S.Generation == Generation)
                    S.Exit();
            }
        }
    }


    /// <summary>
    /// Per row callback for ForEachAsync: the row is passed by readonly ref (no struct copies), valid only during the call.
    /// </summary>
    public delegate void DbRowAction<T, TState>(TState state, in T row);

    /// <summary>
    /// Result of a single row upsert, the same meaning on every provider (the providers' affected row counts, MySql 1 = inserted / 2 = updated,
    /// are normalized). One named deviation: MySql reports an existing row with IDENTICAL values as Inserted for tables without an identity
    /// column (DbDeviations.UpsertUnchangedAmbiguous).
    /// </summary>
    /// <param name="Inserted">A new row was inserted</param>
    /// <param name="Updated">An existing row was merged</param>
    /// <param name="Identity">The identity of the row for identity tables (inserted or existing, MySql: LastInsertedId), else 0</param>
    public readonly record struct DbUpsertResult(bool Inserted, bool Updated, long Identity);

    /// <summary>
    /// One page of rows plus the total number of matching rows (DbSession.PageAsync)
    /// </summary>
    public sealed class DbPage<T>
    {
        /// <summary>
        /// The rows of the page (at most PageSize)
        /// </summary>
        public List<T> Rows { get; init; }

        /// <summary>
        /// All rows matching the filter (without paging)
        /// </summary>
        public long Total { get; init; }

        /// <summary>
        /// The 0 based index of this page
        /// </summary>
        public int PageIndex { get; init; }

        /// <summary>
        /// The requested page size
        /// </summary>
        public int PageSize { get; init; }

        /// <summary>
        /// Number of pages (ceiling of Total / PageSize, 0 when there are no rows)
        /// </summary>
        public long PageCount => PageSize <= 0 ? 0 : (Total + PageSize - 1) / PageSize;

        /// <summary>
        /// True if a page after this one exists
        /// </summary>
        public bool HasMore => (long)(PageIndex + 1) * PageSize < Total;

#if DEBUG
        /// <summary>
        /// Debug only: page, rows and total
        /// </summary>
        public override String ToString() => String.Concat("Page ", PageIndex.ToString(), " (", Rows?.Count.ToString() ?? "0", " of ", PageSize.ToString(), "), total ", Total.ToString(), ", ", PageCount.ToString(), " pages");
#endif//DEBUG
    }

    /// <summary>
    /// Options for multi row writes (InsertManyAsync / InsertIgnoreManyAsync / UpsertManyAsync).
    /// How Statements writes travel and fail:
    /// - Rows are written in chunks (one statement of up to MaxBatchRows rows each); the chunks are PIPELINED: sent in windows of up to 4096
    ///   statements / ~4 MB of values (at most half of the server's max statement size: MySql max_allowed_packet), one round trip per window
    ///   (MySqlBatch / NpgsqlBatch). Memory per round trip stays bounded for any input size.
    /// - Atomicity outside a transaction: a write of more than one statement runs in an OWN transaction (BEGIN with the first window, COMMIT
    ///   with the last, in the same round trips), so a failing chunk leaves NOTHING of the write behind (list and memory forms: the whole write;
    ///   IAsyncEnumerable forms: each window, the windows already committed stay: the source is never pulled while a transaction is open).
    ///   A write of one statement commits on its own. Inside a caller transaction the chunks are part of it (no own BEGIN / COMMIT).
    /// - The native loader (Strategy Native / Auto above NativeThreshold) is not wrapped: see the provider's loader.
    /// - SQL Server, Strategy Auto: inserts with identities, insert ignores and upserts of 500 rows or more are staged in a temporary table and written by
    ///   one statement per 4000 rows; the same atomicity (several statements are one own transaction).
    /// The rows of an array or a List are not copied: don't change the list during the write.
    /// </summary>
    public sealed class DbWriteOptions
    {
        /// <summary>
        /// The default options
        /// </summary>
        public static readonly DbWriteOptions Default = new DbWriteOptions();

        /// <summary>
        /// Max rows per statement (also limited by parameters and statement size)
        /// </summary>
        public int MaxBatchRows { get; init; } = 4096;

        /// <summary>
        /// Sort rows by primary key before writing (deadlock avoidance when concurrent writers touch overlapping keys), all multi row writes
        /// </summary>
        public bool SortByKey { get; init; } = true;

        /// <summary>
        /// How rows travel to the server, Auto picks per provider and row count (see <see cref="DbBulkStrategy"/> and 08_Performance.md).
        /// </summary>
        public DbBulkStrategy Strategy { get; init; } = DbBulkStrategy.Auto;

        /// <summary>
        /// Auto uses the native loader (LOAD DATA LOCAL / binary COPY / SqlBulkCopy) from this many rows on, when allowed by the server / params.
        /// 0 (default) = the provider's break even point (DbDialect.NativeBulkThreshold: MySql / PostgreSql 20000, where multi row statements
        /// are fast; SQL Server 256, where SqlBulkCopy beats parameter heavy statements from a few hundred rows on).
        /// </summary>
        public int NativeThreshold { get; init; }

        /// <summary>
        /// Write back generated identities to the rows (default true: InsertManyAsync(rows) then reading row.Id must never silently give 0).
        /// Auto only picks the Native loader when no identity has to be written back (or the table has none); set false for big imports.
        /// Strategy = Native together with ReturnIdentities = true on a table with an identity throws <see cref="DbUsageException"/>
        /// (<see cref="DbUsageRule.NativeWithIdentities"/>) at the call (the loaders return no ids:
        /// never a silent row.Id == 0), pass ReturnIdentities = false with Native.
        /// Rows with explicit ids (any strategy): PostgreSql's identity sequence is moved past the max in the same transaction (setval, only ever
        /// forward).
        /// </summary>
        public bool ReturnIdentities { get; init; } = true;

        /// <summary>
        /// A preset for big imports: ReturnIdentities = false (so Auto may pick the native loader above NativeThreshold), Strategy = Auto,
        /// the other options at their defaults. To change more, create options with the same two settings plus yours.
        /// </summary>
        public static readonly DbWriteOptions Import = new DbWriteOptions { ReturnIdentities = false, Strategy = DbBulkStrategy.Auto };

        /// <summary>
        /// Called after each chunk with the rows written so far
        /// </summary>
        public Action<long> OnProgress { get; init; }
    }

    /// <summary>
    /// Bulk write transport. All strategies read member values with the compiled typed accessors (no boxing) straight from the rows.
    /// </summary>
    public enum DbBulkStrategy
    {
        /// <summary>
        /// The provider decides per write (row count, identities needed, server support): the right default, and portable.
        /// </summary>
        Auto,
        /// <summary>
        /// Plain statements (multi row VALUES, list parameters where the provider has them), pipelined: one batch round trip per window of
        /// chunks, atomic outside a transaction (see <see cref="DbWriteOptions"/>). Works everywhere and returns identities.
        /// </summary>
        Statements,
        /// <summary>
        /// The provider's bulk loader (LOAD DATA LOCAL / binary COPY / SqlBulkCopy), falls back to Statements with a warning when unavailable.
        /// For imports: no identities (requires ReturnIdentities = false on identity tables). Upserts go through a session staging table (with
        /// the adopted charset / collation of every string column) and ONE INSERT ... SELECT / MERGE.
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "no bulk loader: statements are used")]
        [DbSupport(DbTargets.Oracle, DbSupportLevel.Partial, "a direct path load is not part of the transaction")]
        Native,
    }

    // How each provider implements them (provider internals, user code never names them):
    //   MySql      Statements: multi row INSERT ... VALUES (@p..), (@p..) chunks (MaxBatchRows, MaxParameters / columns), pipelined in MySqlBatch windows
    //                          (<= 4096 chunks, ~4 MB of values, <= max_allowed_packet / 2) with a SELECT ROW_COUNT(), LAST_INSERT_ID() probe per chunk;
    //                          identities with innodb_autoinc_lock_mode 2: proven multi row blocks (DbSession.ProvenIds.cs), else one single row INSERT +
    //                          probe per row in the same windows.
    //              Native:     MySqlBulkCopy (AllowBulkLoad + local_infile + binlog_format ROW / MIXED), upserts through a session staging table
    //                          (its existence is session state: no check per use).
    //   PostgreSql Statements: INSERT ... SELECT * FROM unnest($1::type[], ...) at ANY size (one text, typed binary arrays, no parameter per value),
    //                          chunked by MaxBatchRows and pipelined in NpgsqlBatch windows (affected rows / RETURNING per batch command).
    //                          Native: binary COPY (typed Write<T>), ANALYZE of the staging table.
    //   SQL Server Statements: multi row VALUES (<= 1000 rows, <= 360 parameters preferred), MERGE for upserts.  Native: SqlBulkCopy.
    //              Auto:       inserts with identities, insert ignores and upserts of 500 rows or more: SqlBulkCopy into a temporary table, then one set
    //                          based statement per 4000 rows (DbSession.Staged.cs).

    // DbConcurrencyException (a [DbVersion] check failed) lives in Diagnostics/DbExceptions.cs with the other exceptions.
}
