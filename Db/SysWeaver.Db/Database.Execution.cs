using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Db.Testing;

namespace SysWeaver.Db
{
    // The execution part of the Database: init (Ready), the session pool, transactions with retry (RunAsync), adoption / ensure, the cached
    // control statements (BEGIN / COMMIT / ROLLBACK / SAVEPOINT / settings), diagnostics and dispose.
    public sealed partial class Database
    {
        internal DbDiagnostics TheDiagnostics;
        PerfMonitor ThePerf;
        CancellationTokenSource Life;
        Task TheReady;
        int DisposedFlag;
        long NextSession;
        readonly DbOpenSessions Open = new();

        /// <summary>
        /// Closed sessions kept for reuse (their command caches survive): bounded, allocates nothing per open / close. Stack mode: the most
        /// recently returned session first, so consecutive operations of a caller get the same session object and its warm caches (statement
        /// commands, the chunk batch's write commands); with the per thread start slot an operation that resumed on another thread got
        /// another object, whose chunk cache held other statements (a 10k Import allocated 9 KB or 4.7 MB depending on the run order).
        /// </summary>
        readonly DbFreeList<DbSession> SessionPool = new(256, true);

        partial void StartExecution()
        {
            Life = new CancellationTokenSource();
            TheDiagnostics = new DbDiagnostics(this);
            ThePerf = new PerfMonitor(String.Concat("Db ", TheProvider.Name, " ", TheSchema));
            TheReady = InitAsync();
            if (!TheReady.IsCompletedSuccessfully)
                TheReady.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            StartMaintenance();
        }

        async Task InitAsync()
        {
            try
            {
                await TheProvider.InitAsync(TheParams, Msg, Life.Token);
                await CheckFunctionsAsync(Life.Token);
                ReportProfile();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Msg?.AddMessage(String.Concat(TheLogPrefix, "Init failed, retrying in the background: ", ex.Message), ex, MessageLevels.Error);
                _ = RetryInitAsync();
                throw;
            }
        }

        /// <summary>
        /// After init: the provider's named deviations (portable rules it only approximates, 07_Portability.md) and a server where readers wait
        /// for writers are logged once, so they are visible at start and not only in the docs
        /// </summary>
        void ReportProfile()
        {
            var m = Msg;
            var caps = Dialect.Caps;
            if (m == null || caps == null)
                return;
            if (caps.Deviations != DbDeviations.None)
                m.AddMessage(String.Concat(TheLogPrefix, TheProvider.Name, " deviates from the portable rules: ", caps.Deviations.ToString()), MessageLevels.Info);
            if (!caps.ReadersNeverBlock)
                m.AddMessage(String.Concat(TheLogPrefix, "Readers can wait for writers on this database (no row versioning for READ COMMITTED): DbTxMode.Default reads may block"), MessageLevels.Warning);
        }

        async Task RetryInitAsync()
        {
            var delay = TimeSpan.FromSeconds(1);
            var time = TheParams.Time;
            while (!Life.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(delay, time, Life.Token);
                    await TheProvider.InitAsync(TheParams, Msg, Life.Token);
                    await CheckFunctionsAsync(Life.Token);
                    ReportProfile();
                    TheReady = Task.CompletedTask;
                    Msg?.AddMessage(String.Concat(TheLogPrefix, "Init succeeded after a retry"), MessageLevels.Info);
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Msg?.AddMessage(String.Concat(TheLogPrefix, "Init retry failed: ", ex.Message), MessageLevels.Debug);
                }
                if (delay < TimeSpan.FromMinutes(1))
                    delay = TimeSpan.FromTicks(Math.Min(TimeSpan.FromMinutes(1).Ticks, delay.Ticks * 2));
            }
        }

        /// <summary>
        /// The clock of this db (DbParams.Time)
        /// </summary>
        internal TimeProvider Time => TheParams.Time ?? TimeProvider.System;

        /// <summary>
        /// The current UTC time of the clock
        /// </summary>
        internal DateTime Now() => Time.GetUtcNow().UtcDateTime;

        internal long NextSessionId() => Interlocked.Increment(ref NextSession);

        /// <summary>
        /// The open sessions (diagnostics: Active)
        /// </summary>
        internal List<DbSession> OpenSessions => Open.Snapshot();

        internal void SessionClosed(DbSession s) => Open.Remove(s);

        /// <summary>
        /// A closed session goes back to the pool (false = dropped, the pool is full)
        /// </summary>
        internal bool SessionReturned(DbSession s) => SessionPool.Return(s);

        /// <summary>
        /// DisposeAsync started
        /// </summary>
        internal bool IsDisposed => Volatile.Read(ref DisposedFlag) != 0;

        void ThrowIfDisposed()
        {
            if (Volatile.Read(ref DisposedFlag) != 0)
                throw new DbUsageException(String.Concat(TheLogPrefix, "The Database was disposed"), DbUsageRule.Disposed);
        }

        #region Held connections

        // A clean session keeps its open connection for DbSession.HoldIdleMs after its dispose (DbProvider.HoldsConnections), so a
        // per operation session (open, one statement, dispose) reuses it instead of a pool return + lease. A held connection is leased from the
        // connector's pool: the reaper gives the idle ones back, an open at the pool limit gives one back first, the dispose gives all back.

        /// <summary>
        /// Pooled sessions holding an open connection (approximate between the Exchange and the count update)
        /// </summary>
        int HeldCount;

        /// <summary>
        /// 1 = the reaper timer is scheduled
        /// </summary>
        int ReapScheduled;

        /// <summary>
        /// The reaper (one shot, scheduled while connections are held)
        /// </summary>
        Timer ReapTimer;

        internal void HeldAdded()
        {
            Interlocked.Increment(ref HeldCount);
            if (Volatile.Read(ref ReapScheduled) == 0 && Interlocked.CompareExchange(ref ReapScheduled, 1, 0) == 0)
                ScheduleReap();
        }

        internal void HeldTaken() => Interlocked.Decrement(ref HeldCount);

        /// <summary>
        /// Opens leasing a physical connection from the connector's pool right now (some may wait there for a free one)
        /// </summary>
        int Leasing;

        /// <summary>
        /// An open is leasing a connection: a closing session gives its connection back instead of holding it (a held connection must never
        /// make an open wait in the connector's pool: its waiters would starve while the holders reuse their connections)
        /// </summary>
        internal bool LeaseWaiting => Volatile.Read(ref Leasing) != 0;

        internal void LeaseStarted() => Interlocked.Increment(ref Leasing);

        internal void LeaseEnded() => Interlocked.Decrement(ref Leasing);

        void ScheduleReap()
        {
            var t = Volatile.Read(ref ReapTimer);
            if (t == null)
            {
                // no ExecutionContext (AsyncLocal captures of the first holder) in the timer
                using (ExecutionContext.SuppressFlow())
                    t = new Timer(static x => ((Database)x).Reap(), this, Timeout.Infinite, Timeout.Infinite);
                var had = Interlocked.CompareExchange(ref ReapTimer, t, null);
                if (had != null)
                {
                    t.Dispose();
                    t = had;
                }
            }
            try
            {
                t.Change(DbSession.HoldIdleMs, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
                // the Database was disposed (it released the held connections)
            }
        }

        /// <summary>
        /// The reaper: release the connections held longer than HoldIdleMs (all of them while an open is leasing), run again while any are held
        /// </summary>
        void Reap()
        {
            var now = Environment.TickCount64;
            var idle = LeaseWaiting ? 0 : DbSession.HoldIdleMs;
            var pool = SessionPool;
            for (var i = 0; i < pool.Capacity; ++i)
            {
                var s = pool.Peek(i);
                if (s != null && s.HoldsConnection)
                {
                    var t = s.ReleaseHeldAsync(this, now, idle);
                    if (!t.IsCompleted)
                        _ = t.AsTask();
                }
            }
            // reset first, then check: a hold that saw the flag set has counted itself before this reads the count
            Volatile.Write(ref ReapScheduled, 0);
            if (Volatile.Read(ref HeldCount) > 0 && !IsDisposed && Interlocked.CompareExchange(ref ReapScheduled, 1, 0) == 0)
                ScheduleReap();
        }

        /// <summary>
        /// Before a lease: when the open sessions + the held connections reach MaxPoolSize, give one held connection back (an open must not
        /// wait in the connector's pool for a connection another session merely holds). The fast path is one read.
        /// </summary>
        internal ValueTask ReleaseHeldAtLimitAsync()
        {
            var held = Volatile.Read(ref HeldCount);
            if (held <= 0 || Open.Count + held < TheParams.MaxPoolSize)
                return ValueTask.CompletedTask;
            var pool = SessionPool;
            for (var i = 0; i < pool.Capacity; ++i)
            {
                var s = pool.Peek(i);
                if (s != null && s.HoldsConnection)
                    return s.ReleaseHeldAsync(this, 0, 0);
            }
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Dispose: give every held connection back (after DisposedFlag: a session returned later sees the flag and releases its own)
        /// </summary>
        async ValueTask ReleaseAllHeldAsync()
        {
            Volatile.Read(ref ReapTimer)?.Dispose();
            var pool = SessionPool;
            for (var i = 0; i < pool.Capacity; ++i)
            {
                var s = pool.Peek(i);
                if (s != null)
                    await s.ReleaseHeldAsync(this, 0, 0);
            }
        }

        #endregion//Held connections

        ValueTask<DbSession> OpenCore(CancellationToken ct)
        {
            ThrowIfDisposed();
            return OpenSlowAsync(ct);
        }

        async ValueTask<DbSession> OpenSlowAsync(CancellationToken ct)
        {
            var r = TheReady;
            if (!r.IsCompletedSuccessfully)
                await r;
            ct.ThrowIfCancellationRequested();
            var s = SessionPool.Rent() ?? new DbSession();
            try
            {
                await s.OpenCoreAsync(this, ct);
            }
            catch
            {
                SessionPool.Return(s);
                throw;
            }
            Open.Add(s);
            return s;
        }

        async ValueTask DisposeCoreAsync()
        {
            if (Interlocked.Exchange(ref DisposedFlag, 1) != 0)
                return;
            RunningDbs.Remove(this);
            Life.Cancel();
            var time = Time;
            var start = time.GetTimestamp();
            var limit = TimeSpan.FromSeconds(Math.Max(1, TheParams.TimeoutSeconds));
            while (!Open.IsEmpty && time.GetElapsedTime(start) < limit)
                await Task.Delay(TimeSpan.FromMilliseconds(10), time);
            if (!Open.IsEmpty)
                Msg?.AddMessage(String.Concat(TheLogPrefix, Open.Count.ToString(), " sessions were still open at dispose"), MessageLevels.Warning);
            await ReleaseAllHeldAsync();
            try
            {
                await TheProvider.DisposeAsync();
            }
            catch (Exception ex)
            {
                Msg?.AddMessage(String.Concat(TheLogPrefix, "Disposing the provider failed"), ex, MessageLevels.Warning);
            }
            SessionPool.Clear();
        }

        #region RunAsync

        static bool RetryOn(DbErrorKind[] kinds, DbErrorKind kind)
        {
            if (kinds == null)
                return false;
            foreach (var k in kinds)
                if (k == kind)
                    return true;
            return false;
        }

        async ValueTask<TResult> RunCoreAsync<TState, TResult>(DbTxMode mode, TState state, Func<DbSession, TState, ValueTask<TResult>> work, DbRunOptions o, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(work);
            ct.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            o ??= DbRunOptions.Default;
            var s = await OpenCore(ct);
            try
            {
                for (var attempt = 1; ; ++attempt)
                {
                    BeginAttempt(s, attempt, o, ct);
                    var tx = await s.BeginTxAsync(mode, null, 0, ct);
                    try
                    {
                        var r = await work(s, state);
                        if (tx.State == 0)
                            await EndAttempt(s, tx, ct);
                        return r;
                    }
                    catch (Exception ex)
                    {
                        if (!await FailedAttemptAsync(s, tx, ex, attempt, mode, o, ct))
                            throw;
                    }
                }
            }
            finally
            {
                await s.DisposeAsync();
            }
        }

        /// <summary>
        /// RunCoreAsync of work without a result: its own loop (not an adapter that returns a dummy result), so the void forms run in one async
        /// frame like the others instead of three (a frame costs ~100 B for every round trip the work waits for)
        /// </summary>
        async ValueTask RunCoreAsync<TState>(DbTxMode mode, TState state, Func<DbSession, TState, ValueTask> work, DbRunOptions o, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(work);
            ct.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            o ??= DbRunOptions.Default;
            var s = await OpenCore(ct);
            try
            {
                for (var attempt = 1; ; ++attempt)
                {
                    BeginAttempt(s, attempt, o, ct);
                    var tx = await s.BeginTxAsync(mode, null, 0, ct);
                    try
                    {
                        await work(s, state);
                        if (tx.State == 0)
                            await EndAttempt(s, tx, ct);
                        return;
                    }
                    catch (Exception ex)
                    {
                        if (!await FailedAttemptAsync(s, tx, ex, attempt, mode, o, ct))
                            throw;
                    }
                }
            }
            finally
            {
                await s.DisposeAsync();
            }
        }

        void BeginAttempt(DbSession s, int attempt, DbRunOptions o, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            s.Attempt = attempt;
            s.AbortRequested = false;
            s.TimeoutSeconds = o.TimeoutSeconds ?? TheParams.TimeoutSeconds;
            if (o.LockWaitSeconds.HasValue)
                s.LockWaitSeconds = o.LockWaitSeconds;
        }

        /// <summary>
        /// The work returned: commit (or roll back after Abort)
        /// </summary>
        static ValueTask EndAttempt(DbSession s, DbTx tx, CancellationToken ct) => s.AbortRequested ? s.RollbackTxAsync(tx, null, 0, ct) : s.CommitTxAsync(tx, null, 0, ct);

        /// <summary>
        /// The attempt failed: roll back, wait for the retry delay. True = run it again, false = rethrow.
        /// </summary>
        async ValueTask<bool> FailedAttemptAsync(DbSession s, DbTx tx, Exception ex, int attempt, DbTxMode mode, DbRunOptions o, CancellationToken ct)
        {
            if (tx.State == 0)
            {
                try
                {
                    await s.RollbackTxAsync(tx, null, 0, CancellationToken.None);
                }
                catch (Exception rex)
                {
                    Msg?.AddMessage(String.Concat(TheLogPrefix, "Rollback of a failed RunAsync attempt failed"), rex, MessageLevels.Warning);
                }
            }
            if (tx.State == 1 || ex is not DbStatementException dse || attempt > o.Retries || !RetryOn(o.RetryOn, dse.Kind))
                return false;
            s.RecordEvent(DbEventKind.Retry, mode);
            o.OnRetry?.Invoke(attempt, dse.Kind);
            var ms = o.RetryDelayMs;
            if (ms > 0)
            {
                var d = Math.Min(ms * Math.Pow(2, attempt - 1), 5000.0);
                d += d * 0.5 * Random.Shared.NextDouble();
                await Task.Delay(TimeSpan.FromMilliseconds(d), Time, ct);
            }
            return true;
        }

        #endregion//RunAsync

        #region Control statements

        sealed class ControlCache
        {
            public DbDialect D;
            public readonly DbStatement[] Begin = new DbStatement[4];
            public readonly DbStatement[] Commit = new DbStatement[4];
            public readonly DbStatement[] Rollback = new DbStatement[4];
            public readonly ConcurrentDictionary<(String, DbSavepointOp), DbStatement> Savepoints = new();
            public readonly ConcurrentDictionary<int, DbStatement> LockWaits = new();
            public readonly ConcurrentDictionary<(String, DbStatementKind, DbTableRef), DbStatement> Texts = new();
        }

        ControlCache TheControl;

        ControlCache Control
        {
            get
            {
                var d = Dialect;
                var c = TheControl;
                if (c != null && ReferenceEquals(c.D, d))
                    return c;
                c = new ControlCache { D = d };
                TheControl = c;
                return c;
            }
        }

        delegate void WriteText(ref DbSqlWriter w);

        static String Render(DbDialect d, WriteText write)
        {
            var w = new DbSqlWriter(d, 64);
            try
            {
                write(ref w);
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        DbStatement Make(String text, DbStatementKind kind, DbTableRef table) => new DbStatement(text, kind, null, table, DbStatement.MakeId(kind, table, text), 0, null) { Dialect = Dialect };

        /// <summary>
        /// The statement that starts a transaction in a mode (dialect: isolation + begin)
        /// </summary>
        internal DbStatement BeginStatement(DbTxMode mode)
        {
            var c = Control;
            var i = (int)mode & 3;
            return c.Begin[i] ?? MakeBegin(c, i, mode);
        }

        // (methods of their own: the closures would be allocated at the start of the callers, on every call)
        DbStatement MakeBegin(ControlCache c, int i, DbTxMode mode)
            => c.Begin[i] ??= Make(Render(c.D, (ref DbSqlWriter w) => c.D.BeginTransaction(ref w, mode)), DbStatementKind.Raw, null);

        DbStatement MakeEnd(ControlCache c, DbStatement[] to, int i, bool commit, DbTxMode mode)
            => to[i] ??= Make(Render(c.D, (ref DbSqlWriter w) => c.D.EndTransaction(ref w, commit, mode)), DbStatementKind.Raw, null);

        DbStatement MakeSavepoint(ControlCache c, String name, DbSavepointOp op)
            => c.Savepoints.GetOrAdd((name, op), k => Make(Render(c.D, (ref DbSqlWriter w) => c.D.Savepoint(ref w, k.Item1, k.Item2)), DbStatementKind.Raw, null));

        DbStatement MakeLockWait(ControlCache c, int seconds)
            => c.LockWaits.GetOrAdd(seconds, s =>
            {
                var text = Render(c.D, (ref DbSqlWriter w) => c.D.LockWaitSetting(ref w, s));
                return text.Length == 0 ? null : Make(text, DbStatementKind.Raw, null);
            });

        DbStatement MakeText(ControlCache c, String text, DbStatementKind kind, DbTableRef table)
            => c.Texts.GetOrAdd((text, kind, table), k => Make(k.Item1, k.Item2, k.Item3));

        /// <summary>
        /// The statement that commits a root transaction of a mode (dialect EndTransaction: COMMIT; SQL Server also restores the isolation level)
        /// </summary>
        internal DbStatement CommitStatement(DbTxMode mode)
        {
            var c = Control;
            var i = (int)mode & 3;
            return c.Commit[i] ?? MakeEnd(c, c.Commit, i, true, mode);
        }

        /// <summary>
        /// The statement that rolls a root transaction of a mode back (dialect EndTransaction: ROLLBACK; SQL Server only while one is open)
        /// </summary>
        internal DbStatement RollbackStatement(DbTxMode mode)
        {
            var c = Control;
            var i = (int)mode & 3;
            return c.Rollback[i] ?? MakeEnd(c, c.Rollback, i, false, mode);
        }

        internal DbStatement SavepointStatement(String name, DbSavepointOp op)
        {
            var c = Control;
            return c.Savepoints.TryGetValue((name, op), out var st) ? st : MakeSavepoint(c, name, op);
        }

        /// <summary>
        /// The statement that sets the row lock wait timeout (null when the dialect has none)
        /// </summary>
        internal DbStatement LockWaitStatement(int seconds)
        {
            var c = Control;
            return c.LockWaits.TryGetValue(seconds, out var st) ? st : MakeLockWait(c, seconds);
        }

        /// <summary>
        /// The statement that reverts a session setting to its default (dialect SetSession with the value DEFAULT: MySql SET SESSION x = DEFAULT,
        /// PostgreSql SET x = DEFAULT)
        /// </summary>
        internal DbStatement SetDefaultStatement(String name)
        {
            var c = Control;
            return TextStatement(Render(c.D, (ref DbSqlWriter w) => c.D.SetSession(ref w, name, null)), DbStatementKind.Raw, null);
        }

        /// <summary>
        /// A statement of a fixed text (TRUNCATE, DDL, setval ...), cached per text
        /// </summary>
        internal DbStatement TextStatement(String text, DbStatementKind kind, DbTableRef table)
        {
            var c = Control;
            return c.Texts.TryGetValue((text, kind, table), out var st) ? st : MakeText(c, text, kind, table);
        }

        #endregion//Control statements

        IEnumerable<Stats> StatsCore()
        {
            var system = String.Concat("Db.", TheProvider.Name, ".", TheSchema);
            foreach (var s in Statements.GetStats(system))
                yield return s;
            yield return new Stats(system, "Open sessions", Open.Count, "Sessions open right now (one pooled connection each)");
            var n = 0;
            foreach (var st in TheDiagnostics.Statements)
            {
                if (++n > 20)
                    break;
                yield return new Stats(system, String.Concat("Statement ", st.Id), String.Concat(st.Count.ToString(), "x, ", st.TotalMs.ToString("0.0"), " ms total, ", st.MaxMs.ToString("0.0"), " ms max, ", st.Errors.ToString(), " errors"), st.Sql);
            }
        }
    }

    /// <summary>
    /// A binding that is a view of another table (DbTable.As): ensure / adoption work on the table it was made from
    /// </summary>
    internal interface IDbViewSource
    {
        DbTable ViewSource { get; }
    }
}
