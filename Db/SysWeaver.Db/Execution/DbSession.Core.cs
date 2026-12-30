using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Db.Testing;

namespace SysWeaver.Db
{
    // The execution core of a session: open / busy check / statement execution (through the fake or ADO.NET) / diagnostics / transactions.
    // The public operations (DbSession.cs) are thin: build the statement (shape builder / row writes / raw handler), then call these.
    public sealed partial class DbSession
    {
        internal DbSession()
        {
        }

        internal Database TheDb;
        DbProvider Provider;
        DbFakeProvider Fake;
        DbConnection Con;
        /// <summary>
        /// The closed connection object of the previous open, reopened by the next open (DbProvider.CloseConnectionAsync with keep), null = none
        /// </summary>
        DbConnection KeptCon;
        /// <summary>
        /// The connection a clean dispose kept OPEN for a short idle hold (DbProvider.HoldsConnections): the next open of this pooled session
        /// takes it (Interlocked.Exchange: the open or the reaper, never both), null = none
        /// </summary>
        DbConnection HeldCon;
        /// <summary>
        /// Environment.TickCount64 when HeldCon was held
        /// </summary>
        long HeldAt;
        /// <summary>
        /// Environment.TickCount64 when the physical connection was leased (a held reuse keeps it)
        /// </summary>
        long LeaseAt;
        /// <summary>
        /// The id of the physical connection lease (the SessionId of the open that leased it, kept by a held reuse): PreparedOn refers to it
        /// </summary>
        long LeaseId;
        /// <summary>
        /// Idle hold of a clean session's open connection, ms: an open within this time reuses it, the reaper (Database.ReapHeld) releases it
        /// after it. Short: a held connection is leased from the connector's pool (counted against MaxPoolSize; an open that would hit the limit
        /// releases a held one first)
        /// </summary>
        internal const int HoldIdleMs = 100;
        /// <summary>
        /// The longest a physical connection stays leased across held reuses, ms: then it really goes back to the pool (the connector's pool
        /// generation / ClearPool and ConnectionLifeTime are checked on return: they apply at most this late)
        /// </summary>
        internal const int HoldLeaseMs = 1000;
        /// <summary>
        /// Links of the Database's open session list (<see cref="DbOpenSessions"/>)
        /// </summary>
        internal DbSession OpenPrev, OpenNext;
        bool IsOpen;
        int BusyFlag;
        String BusyFile;
        int BusyLine;
        bool NoPool;
        DbCommand[] Commands;
        DbSlotType[][] CommandTypes;
        /// <summary>
        /// Per command slot: the LeaseId (unique per pooled connection lease; a held reuse keeps it) the command was prepared on, 0 = not
        /// prepared. Not the connection object: a reopened object (KeptCon) may lease another physical connection.
        /// </summary>
        long[] PreparedOn;
        int? AppliedLockWait;

        /// <summary>
        /// Raw SQL, DDL, a session setting, a rollback or a failure since the open: the connection's state is only known to be clean after the
        /// server's own reset (see DbProvider.HoldsOnlyUntouched)
        /// </summary>
        internal bool Touched;

        /// <summary>
        /// AppliedLockWait of a connection whose lock wait is the server's default, not the DbParams one (PoolKeepsSessionState false)
        /// </summary>
        const int UnknownLockWait = int.MinValue;
        DbResult SpareResult;

        /// <summary>
        /// The settings changed through SetSessionAsync (first change first), reverted on dispose
        /// </summary>
        internal List<String> SetNames;

        /// <summary>
        /// The session id (unique per open, shown in diagnostics and fake events)
        /// </summary>
        internal long SessionId;

        /// <summary>
        /// The RunAsync attempt (1 outside RunAsync)
        /// </summary>
        internal int Attempt = 1;

        /// <summary>
        /// The innermost open transaction / savepoint (null = none)
        /// </summary>
        internal DbTx Tx;

        /// <summary>
        /// Abort() was called inside RunAsync
        /// </summary>
        internal bool AbortRequested;

        /// <summary>
        /// The session state changed on the connection (undone by CleanUpAsync on dispose)
        /// </summary>
        internal DbSessionChanges Changes;

        /// <summary>
        /// Bumped when the session goes back to the pool: cursors / readers / callbacks of an older generation throw Disposed
        /// </summary>
        internal int Generation;

        /// <summary>
        /// The generated id reported by the last insert (DbIdentityStrategy.LastInsertId)
        /// </summary>
        internal long LastInsertId;

        /// <summary>
        /// The statement executing right now (diagnostics Active), null = none
        /// </summary>
        internal volatile DbStatement CurrentStatement;
        internal long CurrentStart;
        internal String CurrentFile;
        internal int CurrentLine;

        /// <summary>
        /// The mode of the open transaction (null outside a transaction)
        /// </summary>
        internal DbTxMode? TxModeOrNull => Tx?.Mode;

        /// <summary>
        /// The transaction mode statements are rendered for (Locked: locking reads)
        /// </summary>
        internal DbTxMode RenderMode => Tx?.Mode ?? DbTxMode.Default;

        /// <summary>
        /// Instances read with Columns(...): UpdateAsync(row) of them throws PartialRowUpdate
        /// </summary>
        internal static readonly ConditionalWeakTable<Object, Object> PartialRows = new();

        /// <summary>
        /// The most rows of ONE read that are marked as partial (the guard is for a coding mistake, which the first rows of a read reveal):
        /// marking every row of a read of millions of rows (an id list read with Columns(...)) cost a locked table insert per row and kept the
        /// table's arrays at hundreds of MB.
        /// </summary>
        internal const int MaxPartialMarks = 1024;

        #region Open / busy / dispose

        internal async ValueTask OpenCoreAsync(Database db, CancellationToken ct)
        {
            TheDb = db;
            Provider = db.Provider;
            Fake = Provider as DbFakeProvider;
            SessionId = db.NextSessionId();
            TimeoutSeconds = db.Params.TimeoutSeconds;
            LockWaitSeconds = null;
            // a pool that resets the session on reuse (SQL Server sp_reset_connection, PoolKeepsSessionState false) loses the prologue's lock
            // wait: an "unknown" applied value makes the first statement send the DbParams default (FlushAsync), like any changed setting
            var lockWaitReset = db.Dialect.Caps?.PoolKeepsSessionState == false && db.Dialect.LockWaitResetByPool;
            Touched = false;
            Attempt = 1;
            Changes = DbSessionChanges.None;
            NoPool = false;
            Tx = null;
            AbortRequested = false;
            BusyFlag = 0;
            var held = Volatile.Read(ref HeldCon) == null ? null : Interlocked.Exchange(ref HeldCon, null);
            if (held != null)
            {
                db.HeldTaken();
                // the held connection of this session's previous open: reused while the hold is fresh and the connection is open
                if (Environment.TickCount64 - HeldAt <= HoldIdleMs && held.State == System.Data.ConnectionState.Open)
                {
                    // a held connection was not reset: the lock wait of the previous open is still the server's (AppliedLockWait stays)
                    if (!lockWaitReset)
                        AppliedLockWait = null;
                    Con = held;
                    IsOpen = true;
                    return;
                }
                await ReleaseHeldAsync(db, held);
            }
            AppliedLockWait = lockWaitReset ? UnknownLockWait : null;
            var kept = KeptCon;
            KeptCon = null;
            // while this leases, closing sessions don't hold (they give their connections to the pool, where this may wait for one); a lease
            // at the pool limit gives a held connection back first
            if (!Provider.HoldsConnections)
                Con = await Provider.OpenConnectionAsync(kept, ct);
            else
            {
                db.LeaseStarted();
                try
                {
                    await db.ReleaseHeldAtLimitAsync();
                    Con = await Provider.OpenConnectionAsync(kept, ct);
                }
                finally
                {
                    db.LeaseEnded();
                }
            }
            LeaseId = SessionId;
            LeaseAt = Environment.TickCount64;
            IsOpen = true;
        }

        /// <summary>
        /// Give a held connection back to the pool (never throws). The object is disposed, not kept: the session may be open again by now.
        /// </summary>
        internal static async ValueTask ReleaseHeldAsync(Database db, DbConnection con)
        {
            try
            {
                await db.Provider.CloseConnectionAsync(con, false);
            }
            catch (Exception ex)
            {
                db.Msg?.AddMessage(String.Concat(db.LogPrefix, "Closing a held connection failed"), ex, MessageLevels.Warning);
            }
        }

        /// <summary>
        /// The reaper / the Database's dispose: release this pooled session's held connection if it is idle for at least idleMs (0 = any)
        /// </summary>
        internal ValueTask ReleaseHeldAsync(Database db, long now, int idleMs)
        {
            if (Volatile.Read(ref HeldCon) == null || (idleMs > 0 && now - Volatile.Read(ref HeldAt) < idleMs))
                return ValueTask.CompletedTask;
            var c = Interlocked.Exchange(ref HeldCon, null);
            if (c == null)
                return ValueTask.CompletedTask;
            db.HeldTaken();
            return ReleaseHeldAsync(db, c);
        }

        /// <summary>
        /// True while this pooled session holds an open connection
        /// </summary>
        internal bool HoldsConnection => Volatile.Read(ref HeldCon) != null;

        void ThrowDisposed() => throw new DbUsageException("The session was disposed (or went back to the pool)", DbUsageRule.Disposed);

        /// <summary>
        /// Start an operation: the session must be open and free (ConcurrentUse otherwise, naming the call site that holds it)
        /// </summary>
        internal void Enter(String file, int line)
        {
            if (!IsOpen)
                ThrowDisposed();
            if (Interlocked.CompareExchange(ref BusyFlag, 1, 0) != 0)
                throw new DbUsageException(String.Concat("The session is busy: ", DbCallers.Text(BusyFile, BusyLine) ?? "another operation", " holds it (one operation at a time: a second session for parallel work, and for writes while a cursor / stream / reader is open)"),
                    DbUsageRule.ConcurrentUse, DbCallers.Text(file, line));
            BusyFile = file;
            BusyLine = line;
        }

        /// <summary>
        /// The statement as executed by the current operation: with DbTagMode.Caller the variant of its call site (the tag names it), else the
        /// statement itself
        /// </summary>
        DbStatement Tagged(DbStatement st) => st.Taggable ? st.ForCaller(TheDb, BusyFile, BusyLine) : st;

        /// <summary>
        /// End an operation
        /// </summary>
        internal void Exit() => Volatile.Write(ref BusyFlag, 0);

        internal void CheckOpen()
        {
            if (!IsOpen)
                ThrowDisposed();
        }

        /// <summary>
        /// The connection for provider internals (bulk loader, schema reader): unlike <see cref="Connection"/> it does NOT mark the session's
        /// changes Unknown; the provider records what it changes itself (<see cref="Changes"/>)
        /// </summary>
        internal DbConnection RawConnection
        {
            get
            {
                CheckOpen();
                return Con;
            }
        }

        async ValueTask DisposeCoreAsync()
        {
            if (!IsOpen)
                return;
            var db = TheDb;
            if (Tx != null)
            {
                var root = Tx;
                while (root.Parent != null)
                    root = root.Parent;
                if (root.BeginSent)
                    NoPool = true;
                try
                {
                    Exit();
                    await RollbackTxAsync(root, null, 0, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    NoPool = true;
                    db.Msg?.AddMessage(String.Concat(db.LogPrefix, "Rollback of a session disposed in a transaction failed"), ex, MessageLevels.Warning);
                }
            }
            if (BusyFlag != 0)
                NoPool = true;
            else if (SetNames != null && SetNames.Count > 0 && !NoPool)
            {
                // the core reverts its own SetSessionAsync changes (SET name = DEFAULT, in reverse order); CleanUpAsync re-applies the pinned
                // prologue on top (DbSessionChanges.Settings)
                try
                {
                    for (var i = SetNames.Count - 1; i >= 0; --i)
                        await ControlAsync(DbEventKind.Statement, db.SetDefaultStatement(SetNames[i]), null, null, 0, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    // never back to the driver's pool with the setting: a full reset by the provider's clean up (which discards the physical
                    // connection when that fails too); NoPool here would skip the clean up and pool the changed connection
                    Changes |= DbSessionChanges.Unknown;
                    db.Msg?.AddMessage(String.Concat(db.LogPrefix, "Reverting session settings failed: the connection is reset"), ex, MessageLevels.Warning);
                }
            }
            SetNames?.Clear();
            IsOpen = false;
            ++Generation;
            db.SessionClosed(this);
            var con = Con;
            Con = null;
            try
            {
                if (!NoPool && Changes != DbSessionChanges.None)
                    await Provider.CleanUpAsync(con, Changes, CancellationToken.None);
            }
            catch (Exception ex)
            {
                NoPool = true;
                db.Msg?.AddMessage(String.Concat(db.LogPrefix, "Session clean up failed: the connection is closed instead of pooled"), ex, MessageLevels.Warning);
            }
            if (con != null)
            {
                // a reset connection (Unknown changes: DISCARD ALL / COM_RESET_CONNECTION) dropped the server side prepared statements, the
                // cached command objects may still reference them (Npgsql keeps the auto prepared statement on the command): new ones next time
                var drop = NoPool || (Changes & DbSessionChanges.Unknown) != 0;
                if (drop && Commands != null)
                {
                    foreach (var c in Commands)
                        c?.Dispose();
                    Commands = null;
                    CommandTypes = null;
                }
                if (drop && ControlCommand != null)
                {
                    ControlCommand.Dispose();
                    ControlCommand = null;
                }
                if (drop)
                    DropChunkBatch();
                // the connection object is kept for the next open of this pooled session unless something went wrong (NoPool: disposed, a fresh
                // object next time) or the application was handed it (session.Connection: it may still hold a reference)
                var keep = !NoPool && (Changes & DbSessionChanges.Unknown) == 0;
                // a clean session holds its open connection briefly (DbProvider.HoldsConnections): the next open of this pooled session reuses
                // it (its state is the clean up's: what the connector's pool would hand out, ConnectionReset=false). Not past HoldLeaseMs since
                // the lease, not while the Database is disposed, not after a connection reset (temp tables / locks: the reset also dropped the
                // server side prepared statements PreparedOn counts for this lease), not while an open is leasing (it may wait for this one).
                if (keep && (Changes & (DbSessionChanges.TempTables | DbSessionChanges.Locks)) == 0 && Provider.HoldsConnections && !(Touched && Provider.HoldsOnlyUntouched) && !db.LeaseWaiting
                    && Environment.TickCount64 - LeaseAt < HoldLeaseMs && con.State == System.Data.ConnectionState.Open && !db.IsDisposed)
                {
                    HeldAt = Environment.TickCount64;
                    Volatile.Write(ref HeldCon, con);
                    db.HeldAdded();
                    // a lease that started meanwhile: either it counted this hold (and releases a held one at the limit) or this sees it
                    // (HeldAdded and LeaseStarted are both interlocked)
                    if (db.LeaseWaiting)
                        await ReleaseHeldAsync(db, 0, 0);
                }
                else
                {
                    try
                    {
                        if (await Provider.CloseConnectionAsync(con, keep))
                            KeptCon = con;
                    }
                    catch (Exception ex)
                    {
                        db.Msg?.AddMessage(String.Concat(db.LogPrefix, "Closing a connection failed"), ex, MessageLevels.Warning);
                    }
                }
            }
            Tx = null;
            BusyFlag = 0;
            CurrentStatement = null;
            Changes = DbSessionChanges.None;
            TheDb = null;
            Fake = null;
            Provider = null;
            // a held connection of a session the pool dropped (full) or of a Database being disposed (its dispose releases what is pooled
            // after it set the flag: either it sees this session in the pool or this sees the flag) goes back now; the Exchange makes this
            // and an open of the session that rented it meanwhile exclusive
            if (!db.SessionReturned(this) || db.IsDisposed)
                await ReleaseHeldAsync(db, 0, 0);
        }

        #endregion//Open / busy / dispose

        #region Tables

        /// <summary>
        /// The table is adopted before its first statement (the fast path is one volatile read)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ValueTask ReadyAsync(DbTable t, CancellationToken ct)
        {
            var st = t.State;
            if (st == null || st.Adopted)
                return ValueTask.CompletedTask;
            return TheDb.AdoptAsync(t, ct);
        }

        internal DbTable<T> TableOf<T>(DbTable<T> table) => table ?? TheDb.Table<T>();

        #endregion//Tables

        #region Execution

        /// <summary>
        /// Wraps a provider failure (never cancellation, never the layer's own exceptions)
        /// </summary>
        static bool Wrappable(Exception ex) => ex is not OperationCanceledException && ex is not DbException;

        DbStatementException Failure(Exception ex, DbStatement st, DbParamValues v, String file, int line)
        {
            var kind = DbErrorKind.Unknown;
            try
            {
                kind = Provider.Classify(ex);
            }
            catch (Exception)
            {
            }
            if (kind == DbErrorKind.TableMissing && st != null && st.SelectsPartitions)
                kind = DbErrorKind.PartitionMissing;       // a named partition that doesn't exist (PostgreSql: its child table)
            if (kind == DbErrorKind.ConnectionLost || kind == DbErrorKind.CommandTimeout)
                NoPool = true;
            Touched = true;
            if (Tx != null)
                Tx.FailedWith ??= kind;
            Unproven(st);
            return TheDb.TheDiagnostics.Failure(ex, kind, st, v, file, line);
        }

        long Start(DbStatement st, String file, int line)
        {
            var ts = TheDb.Time.GetTimestamp();
            CurrentStart = ts;
            CurrentFile = file;
            CurrentLine = line;
            CurrentStatement = st;
            if (st.Kind >= DbStatementKind.Ddl)     // Ddl, Raw
                Touched = true;
            return ts;
        }

        void Done(DbStatement st, DbParamValues v, String file, int line, long start, long rows, DbStatementException error)
        {
            CurrentStatement = null;
            TheDb.TheDiagnostics.Statement(this, st, v, file, line, start, rows, error);
        }

        struct AddVisitor : IDbParamVisitor
        {
            public DbProvider P;
            public DbParameterCollection C;
            public IReadOnlyList<DbParamInfo> Infos;

            /// <summary>
            /// The command text has positional placeholders (DbStatement.SendText differs from Text): the parameters are bound by position and
            /// get no name (MySqlConnector normalizes every name into a new string and indexes it in a dictionary: ~100 B per parameter, 2.6 MB
            /// for the odd last chunk of a 10k row import)
            /// </summary>
            public bool Positional;

            public void Visit<T>(int index, T value)
            {
                var info = Infos[index];
                P.AddParameter(C, Positional ? null : info.Name, value, info.DbType);
            }
        }

        /// <summary>
        /// The command of a statement on this session: created once per statement slot, reused with new parameter values
        /// </summary>
        DbCommand Command(DbStatement st, DbParamValues v, int? timeout)
        {
            var slot = st.SlotId;
            var n = st.Params.Count;
            DbCommand cmd = null;
            DbSlotType[] types = null;
            if (slot > 0 && Commands != null && slot < Commands.Length)
            {
                cmd = Commands[slot];
                types = CommandTypes[slot];
            }
            var same = cmd != null && types.Length == n;
            if (same)
                for (var i = 0; i < n && same; ++i)
                    same = ReferenceEquals(types[i], v.SlotTypeOf(i));
            if (!same)
            {
                cmd?.Dispose();
                cmd = Provider.CreateCommand(Con);
                var text = st.SendText(Provider);
                cmd.CommandText = text;
                var add = new AddVisitor { P = Provider, C = cmd.Parameters, Infos = st.Params, Positional = !ReferenceEquals(text, st.Text) };
                v.Visit(ref add);
                if (slot > 0)
                {
                    if (Commands == null || slot >= Commands.Length)
                    {
                        var size = Math.Max(slot + 1, (Commands?.Length ?? 8) * 2);
                        Array.Resize(ref Commands, size);
                        Array.Resize(ref CommandTypes, size);
                        Array.Resize(ref PreparedOn, size);
                    }
                    types = new DbSlotType[n];
                    for (var i = 0; i < n; ++i)
                        types[i] = v.SlotTypeOf(i);
                    Commands[slot] = cmd;
                    CommandTypes[slot] = types;
                    PreparedOn[slot] = 0;
                }
            }
            else
            {
                if (cmd.Connection != Con)
                    cmd.Connection = Con;
                v.SetParameters(Provider, cmd.Parameters);
            }
            cmd.CommandTimeout = timeout ?? TimeoutSeconds;
            return cmd;
        }

        /// <summary>
        /// Executions of a cached statement before it is prepared on the server (one shot statements are never prepared)
        /// </summary>
        const int PrepareAfter = 3;

        bool Preparable(DbStatement st) => (st.Rows <= 1 || Provider.PreparesMultiRow) && st.Kind is DbStatementKind.Select or DbStatementKind.Insert or DbStatementKind.InsertIgnore
            or DbStatementKind.Upsert or DbStatementKind.Update or DbStatementKind.Delete;

        /// <summary>
        /// Server side prepare of a hot statement's cached command on the current connection (once per connection lease: the provider's
        /// prepare is a no op when the server session has it already). The fast path is a few field reads.
        /// </summary>
        ValueTask PrepareAsync(DbStatement st, DbCommand cmd, CancellationToken ct)
        {
            var state = st.PrepareState;
            if (state < 0)
                return ValueTask.CompletedTask;
            var slot = st.SlotId;
            if (slot <= 0 || PreparedOn == null || slot >= PreparedOn.Length || Commands[slot] != cmd)
                return ValueTask.CompletedTask;
            var on = PreparedOn[slot];
            if (on == LeaseId)
                return ValueTask.CompletedTask;
            if (on == -LeaseId)
            {
                // the first execution after the prepare succeeded (a failed one removes the command: Unproven)
                PreparedOn[slot] = LeaseId;
                return ValueTask.CompletedTask;
            }
            if (state == 0)
            {
                if (++st.Uses < PrepareAfter)
                    return ValueTask.CompletedTask;
                if (!Preparable(st) || Interlocked.Increment(ref TheDb.PreparedStatements) > Provider.PrepareLimit)
                {
                    st.PrepareState = -1;
                    return ValueTask.CompletedTask;
                }
                st.PrepareState = 1;
            }
            return PrepareSlowAsync(st, cmd, slot, ct);
        }

        /// <summary>
        /// The first execution of a command after its prepare failed (a deadlock, a cancellation ...) on a provider that prepares with that
        /// execution: the server's handle never arrived, the command would fail forever (SQL Server 8179). It is forgotten, the next use makes a new one.
        /// </summary>
        void Unproven(DbStatement st)
        {
            if (st != null)
                st = Tagged(st);
            var slot = st?.SlotId ?? 0;
            if (slot <= 0 || PreparedOn == null || slot >= PreparedOn.Length || PreparedOn[slot] != -LeaseId)
                return;
            PreparedOn[slot] = 0;
            Commands[slot] = null;
            CommandTypes[slot] = null;
        }

        async ValueTask PrepareSlowAsync(DbStatement st, DbCommand cmd, int slot, CancellationToken ct)
        {
            try
            {
                await Provider.PrepareAsync(cmd, ct);
                PreparedOn[slot] = Provider.PreparesOnExecute ? -LeaseId : LeaseId;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the statement can't be prepared (or the connection failed: the execution reports that): run it as text from now on
                st.PrepareState = -1;
            }
        }

        DbBatchList BeginList;

        /// <summary>
        /// The command ControlAsync reuses for its texts (kept with the session like the statement commands)
        /// </summary>
        DbCommand ControlCommand;

        /// <summary>
        /// BEGIN + a write in one batch without a probe: the affected rows are the batch's total (BEGIN affects none), the generated id is the
        /// last one of the batch (inserts / upserts: only with DbProvider.BatchLastId)
        /// </summary>
        async ValueTask<long> BeginNonQueryAsync(DbStatement st, DbParamValues v, String file, int line, CancellationToken ct)
        {
            var root = Tx.Root;
            var begin = TheDb.BeginStatement(root.Mode);
            // the session's chunk batch with its cached BEGIN and write command (a RunAsync of the same statements creates no batch objects)
            BeginChunkWrite();
            var batch = RentChunkBatch();
            batch.Timeout = TimeoutSeconds;
            AddChunkControl(batch, begin.Text, true);
            batch.BatchCommands.Add(ChunkCommand(batch, 0, st, v));
            var start = Start(st, file, line);
            root.BeginSent = true;      // from here on a failure must roll back on the server
            long rows = 0;
            DbStatementException err = null;
            try
            {
                rows = await batch.ExecuteNonQueryAsync(ct);
                LastInsertId = rows > 0 && st.Kind is DbStatementKind.Insert or DbStatementKind.InsertIgnore or DbStatementKind.Upsert ? Provider.LastInsertedId(batch.BatchCommands[0]) : 0;
                return rows;
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                DropChunkBatch();
                throw err = Failure(ex, st, v, file, line);
            }
            catch (Exception)
            {
                DropChunkBatch();
                throw;
            }
            finally
            {
                CurrentStatement = null;
                TheDb.TheDiagnostics.Event(DbEventKind.Begin, this, begin, file, line, root.Mode);
                TheDb.TheDiagnostics.Statement(this, st, v, file, line, start, rows, err);
            }
        }

        /// <summary>
        /// The first insert / upsert of a transaction (updates and deletes, and all writes with DbProvider.BatchLastId: BeginNonQueryAsync): the pending BEGIN travels with it in one round trip (a batch: BEGIN, the write, the probe for the
        /// affected rows and the generated id)
        /// </summary>
        async ValueTask<long> BeginWithAsync(DbStatement st, DbParamValues v, String file, int line, CancellationToken ct)
        {
            var l = BeginList ?? new DbBatchList();
            BeginList = null;
            l.Add(st, v, false);
            try
            {
                await BatchAsync(l, false, file, line, ct);
                // the probe's LAST_INSERT_ID() is sticky on the connection: only an insert / upsert reports a generated id (as the OK packet would)
                LastInsertId = st.Kind is DbStatementKind.Insert or DbStatementKind.InsertIgnore or DbStatementKind.Upsert ? l.Ids[0] : 0;
                return l.Affected[0];
            }
            finally
            {
                l.Clear();
                BeginList = l;
            }
        }

        /// <summary>
        /// Execute a statement that returns no rows; LastInsertId is set from the provider. Sends a pending BEGIN / setting first.
        /// </summary>
        internal async ValueTask<long> NonQueryAsync(DbStatement st, DbParamValues v, int? timeout, String file, int line, CancellationToken ct)
        {
            st = Tagged(st);
            var tx = Tx;
            if (tx != null && !tx.Root.BeginSent && timeout == null && LockWaitSeconds == AppliedLockWait && CanBatch && !TheDb.Dialect.BatchContinuesAfterError && st.Kind is not (DbStatementKind.Raw or DbStatementKind.Ddl))
                return Provider.BatchLastId || st.Kind is DbStatementKind.Update or DbStatementKind.Delete ? await BeginNonQueryAsync(st, v, file, line, ct) : await BeginWithAsync(st, v, file, line, ct);
            await FlushAsync(file, line, ct);
            var start = Start(st, file, line);
            long rows = 0;
            DbStatementException err = null;
            try
            {
                if (Fake != null)
                {
                    var a = await Fake.ExecuteAsync(this, st, v, DbFakeExpect.NonQuery, DbCallers.Text(file, line), ct);
                    LastInsertId = a.LastInsertId;
                    rows = a.Affected;
                    return rows;
                }
                var cmd = Command(st, v, timeout);
                await PrepareAsync(st, cmd, ct);
                rows = await cmd.ExecuteNonQueryAsync(ct);
                LastInsertId = Provider.LastInsertedId(cmd);
                if (st.SlotId == 0)
                    await cmd.DisposeAsync();
                return rows;
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                throw err = Failure(ex, st, v, file, line);
            }
            finally
            {
                Done(st, v, file, line, start, rows, err);
            }
        }

        /// <summary>
        /// The synchronous start of <see cref="NonQueryAsync"/> for the common case (a server, a cached statement, no pending BEGIN / lock wait
        /// setting): the caller awaits the prepare (usually completed) and cmd.ExecuteNonQueryAsync itself and finishes with
        /// <see cref="NonQueryDone"/> / <see cref="NonQueryFailed"/> (one async frame less per write, see StartReader). null = use NonQueryAsync.
        /// </summary>
        DbCommand StartNonQuery(DbStatement st, DbParamValues v, int? timeout, String file, int line, CancellationToken ct, out ValueTask prepare, out long start)
        {
            st = Tagged(st);
            prepare = default;
            start = 0;
            if (Fake != null || NeedsFlush || st.SlotId == 0)
                return null;
            var ts = Start(st, file, line);
            start = ts;
            try
            {
                var cmd = Command(st, v, timeout);
                prepare = PrepareAsync(st, cmd, ct);
                return cmd;
            }
            catch (Exception ex)
            {
                var w = NonQueryFailed(st, v, file, line, ts, ex);
                if (w != null)
                    throw w;
                throw;
            }
        }

        /// <summary>
        /// The end of a write started by StartNonQuery: LastInsertId and the diagnostics, returns the affected rows
        /// </summary>
        long NonQueryDone(DbStatement st, DbParamValues v, String file, int line, long start, DbCommand cmd, int rows)
        {
            LastInsertId = Provider.LastInsertedId(cmd);
            Done(st, v, file, line, start, rows, null);
            return rows;
        }

        /// <summary>
        /// A write started by StartNonQuery failed: recorded, the wrapped error to throw (null = rethrow the original: cancellation, the layer's own)
        /// </summary>
        DbStatementException NonQueryFailed(DbStatement st, DbParamValues v, String file, int line, long start, Exception ex)
        {
            DbStatementException err = null;
            if (Wrappable(ex))
                err = Failure(ex, st, v, file, line);
            else
                Unproven(st);
            Done(st, v, file, line, start, 0, err);
            return err;
        }

        /// <summary>
        /// An open result of a statement: the reader plus what the diagnostics record when it is closed
        /// </summary>
        internal sealed class DbResult
        {
            public DbSession S;
            public DbStatement Statement;
            public DbParamValues Values;
            public DbDataReader Reader;
            public String File;
            public int Line;
            public long Start;
            public long Rows;
            public DbStatementException Error;
            bool Closed;

            public DbStatementException Fail(Exception ex) => Error = S.Failure(ex, Statement, Values, File, Line);

            /// <summary>
            /// Reuse a closed result of the same session (internal reads that own their result recycle it after closing, never a cursor)
            /// </summary>
            public void Reuse(DbStatement st, DbParamValues v, String file, int line)
            {
                Statement = st;
                Values = v;
                File = file;
                Line = line;
                Rows = 0;
                Error = null;
                Reader = null;
                Closed = false;
            }

            public async ValueTask CloseAsync()
            {
                if (Closed)
                    return;
                Closed = true;
                var r = Reader;
                Reader = null;
                try
                {
                    if (r != null)
                        await r.DisposeAsync();
                }
                catch (Exception ex) when (Wrappable(ex))
                {
                    Error ??= Fail(ex);
                }
                finally
                {
                    S.Done(Statement, Values, File, Line, Start, Rows, Error);
                }
            }
        }

        /// <summary>
        /// Execute a statement that returns rows. The caller reads the result and closes it (CloseAsync records the diagnostics).
        /// </summary>
        internal async ValueTask<DbResult> ReaderAsync(DbStatement st, DbParamValues v, int? timeout, String file, int line, DbFakeExpect expect, CancellationToken ct)
        {
            st = Tagged(st);
            await FlushAsync(file, line, ct);
            var res = RentResult(st, v, file, line);
            try
            {
                if (Fake != null)
                {
                    var a = await Fake.ExecuteAsync(this, st, v, expect, DbCallers.Text(file, line), ct);
                    LastInsertId = a.LastInsertId;
                    res.Reader = (DbDataReader)a.Reader ?? new DbFakeReader([], [], []) { Affected = a.Affected };
                }
                else
                {
                    var cmd = Command(st, v, timeout);
                    await PrepareAsync(st, cmd, ct);
                    res.Reader = await cmd.ExecuteReaderAsync(ct);
                }
                return res;
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                throw ReaderFailed(res, ex);
            }
            catch (Exception)
            {
                CurrentStatement = null;
                throw;
            }
        }

        /// <summary>
        /// The session's spare result (or a new one) for a statement, its start recorded
        /// </summary>
        DbResult RentResult(DbStatement st, DbParamValues v, String file, int line)
        {
            var res = SpareResult;
            if (res != null)
            {
                SpareResult = null;
                res.Reuse(st, v, file, line);
            }
            else
                res = new DbResult { S = this, Statement = st, Values = v, File = file, Line = line };
            res.Start = Start(st, file, line);
            return res;
        }

        /// <summary>
        /// A statement that failed before its result was open: the wrapped error, recorded (the result is not closed: there is none)
        /// </summary>
        DbStatementException ReaderFailed(DbResult res, Exception ex)
        {
            res.Fail(ex);
            CurrentStatement = null;
            TheDb.TheDiagnostics.Statement(this, res.Statement, res.Values, res.File, res.Line, res.Start, 0, res.Error);
            return res.Error;
        }

        /// <summary>
        /// The synchronous start of ReaderAsync (statement form) for the common case (a server, no pending BEGIN / lock wait setting): the caller
        /// awaits the prepare (usually completed) and cmd.ExecuteReaderAsync itself (catch: <see cref="ReaderDone"/>), one async frame less per
        /// read: a frame that waits for the server costs a continuation. The execution is awaited directly in the caller (not returned as a Task
        /// from here: with runtime async that materializes a Task the direct await doesn't). null = use ReaderAsync (res is null then).
        /// </summary>
        DbCommand StartReader(DbStatement st, DbParamValues v, int? timeout, String file, int line, CancellationToken ct, out DbResult res, out ValueTask prepare)
        {
            st = Tagged(st);
            res = null;
            prepare = default;
            if (Fake != null || NeedsFlush)
                return null;
            var r = RentResult(st, v, file, line);
            res = r;
            try
            {
                var cmd = Command(st, v, timeout);
                prepare = PrepareAsync(st, cmd, ct);
                return cmd;
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                throw ReaderFailed(r, ex);
            }
            catch (Exception)
            {
                CurrentStatement = null;
                throw;
            }
        }

        /// <summary>
        /// The failure of an execution started by StartReader (the caller awaits it in a try: catch (Exception ex) => throw ReaderDone(res, ex))
        /// </summary>
        Exception ReaderDone(DbResult res, Exception ex)
        {
            if (Wrappable(ex))
                return ReaderFailed(res, ex);
            Unproven(res.Statement);
            CurrentStatement = null;
            return null;
        }

        /// <summary>
        /// Read rows into a list (max: stop after that many rows, into: the first row is read into this instance)
        /// </summary>
        internal async ValueTask<long> RowsAsync<T>(DbStatement st, DbParamValues v, int? timeout, String file, int line, List<T> target, int max, bool partial, IReadOnlyList<DbColumnBinding> bindings, CancellationToken ct)
        {
            var cmd = StartReader(st, v, timeout, file, line, ct, out var res, out var prepare);
            if (cmd == null)
                res = await ReaderAsync(st, v, timeout, file, line, DbFakeExpect.Rows, ct);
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
            await FinishRowsAsync(res, st, target, max, partial, bindings, ct);
            return res.Rows;
        }

        /// <summary>
        /// Read the rows of an open result into a list and close the result
        /// </summary>
        async ValueTask<List<T>> FinishRowsAsync<T>(DbResult res, DbStatement st, List<T> target, int max, bool partial, IReadOnlyList<DbColumnBinding> bindings, CancellationToken ct)
        {
            try
            {
                var r = res.Reader;
                var mat = DbMaterializer<T>.Of(st, r, bindings, TheDb.Params.Converters);
                var markPartial = partial && !typeof(T).IsValueType;
                if (target.Count == 0 && max > 1)
                {
                    await BufferedRowsAsync(res, mat, target, max, markPartial, ct);
                    return target;
                }
                var marks = 0;
                while (res.Rows < max && await r.ReadAsync(ct))
                {
                    T row = default;
                    mat.Read(r, ref row);
                    if (markPartial && ++marks <= MaxPartialMarks)
                        PartialRows.AddOrUpdate(row, PartialMarker);
                    target.Add(row);
                    ++res.Rows;
                }
                return target;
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

        static readonly Object PartialMarker = new();

        /// <summary>
        /// Rows of an unknown count into an empty list: read into pooled segments, copied once into the list sized to the row count
        /// (<see cref="DbRowCollector{T}"/>). A list with enough capacity (pre-sized from a Limit / page size) is not reallocated.
        /// </summary>
        async ValueTask<long> BufferedRowsAsync<T>(DbResult res, DbRowReader<T> mat, List<T> target, int max, bool markPartial, CancellationToken ct)
        {
            var r = res.Reader;
            var rows = new DbRowCollector<T>();
            rows.Expect(target.Capacity);
            try
            {
                var marks = 0;
                while (res.Rows < max && await r.ReadAsync(ct))
                {
                    T row = default;
                    mat.Read(r, ref row);
                    if (markPartial && ++marks <= MaxPartialMarks)
                        PartialRows.AddOrUpdate(row, PartialMarker);
                    rows.Add(row);
                    ++res.Rows;
                }
                rows.CopyTo(target);
                return rows.Count;
            }
            finally
            {
                rows.Release();
            }
        }

        /// <summary>
        /// The first column of the first row (Found = false: no row or NULL)
        /// </summary>
        internal async ValueTask<(bool Found, TV Value)> ScalarCoreAsync<TV>(DbStatement st, DbParamValues v, int? timeout, String file, int line, CancellationToken ct)
        {
            var cmd = StartReader(st, v, timeout, file, line, ct, out var res, out var prepare);
            if (cmd == null)
                res = await ReaderAsync(st, v, timeout, file, line, DbFakeExpect.Scalar, ct);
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
            return await FinishScalarAsync<TV>(res, ct);
        }

        /// <summary>
        /// ScalarAsync semantics: no row / NULL gives null for a nullable TV, throws NullScalar for a non nullable TV
        /// </summary>
        internal static TV ScalarResult<TV>((bool Found, TV Value) r, DbStatement st)
        {
            if (r.Found || default(TV) == null)
                return r.Value;
            throw new DbUsageException(String.Concat("Statement ", st.Id, " returned no row or NULL for the non nullable ", typeof(TV).Name, ": use a nullable type, ex: (long?)Sql.Max(x.Id)"), DbUsageRule.NullScalar);
        }

        /// <summary>
        /// Read a projection (positional: the parts of the projection are the columns in order) and close the result
        /// </summary>
        async ValueTask<List<TR>> FinishProjectionAsync<TR>(DbResult res, DbStatement st, LambdaExpression projection, int max, CancellationToken ct)
        {
            var rows = new DbRowCollector<TR>();
            try
            {
                var r = res.Reader;
                if (r.FieldCount == 0)
                    return new List<TR>();
                Func<DbDataReader, TR> read;
                if (st.Materializer is DbCachedProjection<TR> c)
                    read = c.Read;
                else
                {
                    read = DbPositional<TR>.Projection(projection, r);
                    st.Materializer = new DbCachedProjection<TR> { Read = read };
                }
                while (res.Rows < max && await r.ReadAsync(ct))
                {
                    rows.Add(read(r));
                    ++res.Rows;
                }
                return rows.ToList();
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                throw res.Fail(ex);
            }
            finally
            {
                rows.Release();
                await res.CloseAsync();
                SpareResult = res;
            }
        }

        /// <summary>
        /// The first row of an open raw result (default = no row), mapped like RawRowsAsync; closes the result. Completes synchronously when
        /// the row is buffered.
        /// </summary>
        internal async ValueTask<T> RawFirstAsync<T>(DbResult res, DbStatement st, CancellationToken ct)
        {
            try
            {
                var r = res.Reader;
                if (DbPositional<T>.IsScalar)
                {
                    if (r.FieldCount != 1 && !(r.FieldCount == 0 && !r.HasRows))
                        throw new DbUsageException(String.Concat("The result has ", r.FieldCount.ToString(), " columns, ", typeof(T).Name, " reads one (positional mapping)"), DbUsageRule.ResultShape);
                    if (!await r.ReadAsync(ct))
                        return default;
                    ++res.Rows;
                    return DbPositional<T>.Scalar(r, 0);
                }
                if (DbPositional<T>.TupleTypes != null)
                {
                    if (r.FieldCount == 0)
                        return default;
                    Func<DbDataReader, T> read;
                    if (st.Materializer is DbCachedProjection<T> c)
                        read = c.Read;
                    else
                    {
                        read = DbPositional<T>.Tuple(r);
                        st.Materializer = new DbCachedProjection<T> { Read = read };
                    }
                    if (!await r.ReadAsync(ct))
                        return default;
                    ++res.Rows;
                    return read(r);
                }
                var mat = DbMaterializer<T>.Of(st, r, null, TheDb.Params.Converters);
                if (!await r.ReadAsync(ct))
                    return default;
                T row = default;
                mat.Read(r, ref row);
                ++res.Rows;
                return row;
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
        /// Raw query rows: by position for scalars and value tuples, by column name for row types
        /// </summary>
        internal async ValueTask<List<T>> RawRowsAsync<T>(DbStatement st, DbParamValues v, int? timeout, String file, int line, int max, CancellationToken ct)
        {
            var cmd = StartReader(st, v, timeout, file, line, ct, out var res, out var prepare);
            if (cmd == null)
                res = await ReaderAsync(st, v, timeout, file, line, DbFakeExpect.Rows, ct);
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
            var rows = new DbRowCollector<T>();
            try
            {
                var r = res.Reader;
                if (DbPositional<T>.IsScalar)
                {
                    if (r.FieldCount != 1 && !(r.FieldCount == 0 && !r.HasRows))
                        throw new DbUsageException(String.Concat("The result has ", r.FieldCount.ToString(), " columns, ", typeof(T).Name, " reads one (positional mapping)"), DbUsageRule.ResultShape);
                    while (res.Rows < max && await r.ReadAsync(ct))
                    {
                        rows.Add(DbPositional<T>.Scalar(r, 0));
                        ++res.Rows;
                    }
                    return rows.ToList();
                }
                if (DbPositional<T>.TupleTypes != null)
                {
                    if (r.FieldCount == 0)
                        return new List<T>();
                    Func<DbDataReader, T> read;
                    if (st.Materializer is DbCachedProjection<T> c)
                        read = c.Read;
                    else
                    {
                        read = DbPositional<T>.Tuple(r);
                        st.Materializer = new DbCachedProjection<T> { Read = read };
                    }
                    while (res.Rows < max && await r.ReadAsync(ct))
                    {
                        rows.Add(read(r));
                        ++res.Rows;
                    }
                    return rows.ToList();
                }
                var mat = DbMaterializer<T>.Of(st, r, null, TheDb.Params.Converters);
                while (res.Rows < max && await r.ReadAsync(ct))
                {
                    T row = default;
                    mat.Read(r, ref row);
                    rows.Add(row);
                    ++res.Rows;
                }
                return rows.ToList();
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                throw res.Fail(ex);
            }
            finally
            {
                rows.Release();
                await res.CloseAsync();
                SpareResult = res;
            }
        }

        /// <summary>
        /// Execute a transaction control / setting / DDL text (not a statement of the application: Executed of the fake doesn't list it)
        /// </summary>
        /// <summary>
        /// Switch the dialect's plan mode (DbDialect.PlanMode, SQL Server SET SHOWPLAN_XML) on / off: while on, statements return their estimated
        /// plan instead of running. Pending BEGIN / settings are sent first (they must run, not be planned). The caller switches it off in a finally.
        /// </summary>
        internal async ValueTask PlanModeAsync(bool on, CancellationToken ct)
        {
            var m = TheDb.Dialect.PlanMode ?? throw new NotSupportedException(String.Concat(TheDb.Dialect.GetType().Name, " has no plan mode"));
            if (on)
                await FlushAsync(null, 0, ct);
            await ControlAsync(DbEventKind.Statement, TheDb.TextStatement(on ? m.On : m.Off, DbStatementKind.Raw, null), TxModeOrNull, null, 0, ct);
        }

        /// <summary>
        /// The estimated plan of a statement in the dialect's plan mode (SQL Server SHOWPLAN_XML): the values inlined as literals (a plan only,
        /// nothing runs), the plan's text rows joined; the mode is switched off again in any case
        /// </summary>
        internal async ValueTask<String> PlanTextAsync(DbStatement st, Object[] values, CancellationToken ct)
        {
            var d = TheDb.Dialect;
            var text = d.InlineValues(st.Text, values) ?? throw new NotSupportedException(String.Concat(d.GetType().Name, " can't inline values for a plan"));
            var plan = new DbStatement(text, DbStatementKind.Raw, Array.Empty<DbParamInfo>(), st.Table, DbStatement.MakeId(DbStatementKind.Raw, st.Table, text), 0, null) { Dialect = d, Sensitive = st.Sensitive };
            var none = DbParamValues.Rent();
            await PlanModeAsync(true, ct);
            try
            {
                var rows = await RawRowsAsync<String>(plan, none, null, null, 0, int.MaxValue, ct);
                return String.Join("\n", rows);
            }
            finally
            {
                DbParamValues.Return(none);
                await PlanModeAsync(false, CancellationToken.None);
            }
        }

        internal async ValueTask ControlAsync(DbEventKind kind, DbStatement st, DbTxMode? mode, String file, int line, CancellationToken ct)
        {
            // a control the dialect has no statement for (SQL Server: no savepoint release): nothing is sent, the event is still raised
            if (st.Text.Length == 0)
            {
                Fake?.Event(kind, this, st, mode, DbCallers.Text(file, line));
                TheDb.TheDiagnostics.Event(kind, this, st, file, line, mode);
                return;
            }
            if (Fake != null)
            {
                Fake.Event(kind, this, st, mode, DbCallers.Text(file, line));
                TheDb.TheDiagnostics.Event(kind, this, st, file, line, mode);
                return;
            }
            // a control of the layer itself (BEGIN, COMMIT, SAVEPOINT, the lock wait) leaves nothing behind that the layer doesn't know
            var touched = Touched || kind is DbEventKind.Ddl or DbEventKind.Rollback;
            var start = Start(st, file, line);
            Touched = touched;
            try
            {
                // one command object per session for all control texts (BEGIN / COMMIT / ROLLBACK / SAVEPOINT / SET), no parameters
                var cmd = ControlCommand;
                if (cmd == null)
                    ControlCommand = cmd = Provider.CreateCommand(Con);
                else if (cmd.Connection != Con)
                    cmd.Connection = Con;
                cmd.CommandText = st.Text;
                cmd.CommandTimeout = TimeoutSeconds;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                var err = Failure(ex, st, null, file, line);
                CurrentStatement = null;
                TheDb.TheDiagnostics.Statement(this, st, null, file, line, start, 0, err);
                throw err;
            }
            finally
            {
                if (kind == DbEventKind.Ddl)
                    TheDb.StructuresChanged();
            }
            CurrentStatement = null;
            TheDb.TheDiagnostics.Event(kind, this, st, file, line, mode);
        }

        /// <summary>
        /// Record an event that sends nothing (Retry of a RunAsync attempt)
        /// </summary>
        internal void RecordEvent(DbEventKind kind, DbTxMode? mode)
        {
            Fake?.Event(kind, this, null, mode, null);
            TheDb.TheDiagnostics.Event(kind, this, null, null, 0, mode);
        }

        /// <summary>
        /// Before a statement: the pending BEGIN of the transaction (sent lazily: a transaction without statements costs nothing) and a changed
        /// lock wait timeout
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ValueTask FlushAsync(String file, int line, CancellationToken ct)
        {
            if (!NeedsFlush)
                return ValueTask.CompletedTask;
            return FlushSlowAsync(file, line, ct);
        }

        /// <summary>
        /// A BEGIN or a lock wait setting is pending (FlushAsync sends it)
        /// </summary>
        bool NeedsFlush
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                var tx = Tx;
                return (tx != null && !tx.Root.BeginSent) || LockWaitSeconds != AppliedLockWait;
            }
        }

        async ValueTask FlushSlowAsync(String file, int line, CancellationToken ct)
        {
            if (LockWaitSeconds != AppliedLockWait)
            {
                var want = LockWaitSeconds;
                AppliedLockWait = want;
                var st = TheDb.LockWaitStatement(want ?? TheDb.Params.LockWaitSeconds);
                if (st != null)
                {
                    await ControlAsync(DbEventKind.Statement, st, TxModeOrNull, file, line, ct);
                    Changes |= DbSessionChanges.Settings;
                }
            }
            var tx = Tx;
            if (tx != null && !tx.Root.BeginSent)
            {
                var root = tx.Root;
                root.BeginSent = true;
                await ControlAsync(DbEventKind.Begin, TheDb.BeginStatement(root.Mode), root.Mode, file, line, ct);
            }
        }

        #endregion//Execution

        #region Transactions

        DbTx SpareOwnTx;

        /// <summary>
        /// A root transaction (Default mode) owned by a write of the session itself (WriteBatchAsync, a bulk write): the spare one of an earlier
        /// own write or a new one. Never handed to the application (BeginAsync / RunAsync create theirs).
        /// </summary>
        internal DbTx OwnTx()
        {
            var t = SpareOwnTx;
            if (t == null)
                return new DbTx(this, null, DbTxMode.Default, null) { Internal = true };
            SpareOwnTx = null;
            t.Reuse();
            return t;
        }

        /// <summary>
        /// An own transaction ended (committed or rolled back, no longer the session's Tx): kept for the next one
        /// </summary>
        internal void ReturnOwnTx(DbTx t)
        {
            if (t != null && t.Internal && t.State != 0 && Tx != t)
                SpareOwnTx = t;
        }

        internal ValueTask<DbTx> BeginTxAsync(DbTxMode mode, String file, int line, CancellationToken ct)
        {
            CheckOpen();
            ct.ThrowIfCancellationRequested();
            if (mode == DbTxMode.Snapshot && !TheDb.Dialect.Caps.Snapshot)
                throw new DbUsageException("DbTxMode.Snapshot is not supported by this server", DbUsageRule.TxModeUnsupported, DbCallers.Text(file, line));
            if (Tx == null)
            {
                var root = new DbTx(this, null, mode, null);
                Tx = root;
                return ValueTask.FromResult(root);
            }
            return SavepointAsync(file, line, ct);
        }

        async ValueTask<DbTx> SavepointAsync(String file, int line, CancellationToken ct)
        {
            Enter(file, line);
            try
            {
                var parent = Tx;
                var name = String.Concat("sw_sp", (parent.Depth + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                await FlushAsync(file, line, ct);
                await ControlAsync(DbEventKind.Savepoint, TheDb.SavepointStatement(name, DbSavepointOp.Create), parent.Mode, file, line, ct);
                var tx = new DbTx(this, parent, parent.Root.Mode, name);
                Tx = tx;
                return tx;
            }
            finally
            {
                Exit();
            }
        }

        internal async ValueTask CommitTxAsync(DbTx tx, String file, int line, CancellationToken ct)
        {
            if (tx.State != 0)
                throw new DbUsageException("The transaction already ended", DbUsageRule.Disposed, DbCallers.Text(file, line));
            CheckOpen();
            // a statement failed in it (or in a savepoint still open inside it) on a server where that ends the transaction: the COMMIT would
            // be a rollback that reports success (PostgreSql answers COMMIT with ROLLBACK, no error). Rolled back here and refused.
            if (TheDb.Dialect.Caps.ErrorEndsTransaction)
            {
                for (var t = Tx; t != null; t = t.Parent)
                {
                    if (t.FailedWith is { } failed)
                    {
                        await RollbackTxAsync(tx, file, line, ct);
                        var caller = DbCallers.Text(file, line);
                        throw new DbStatementException(String.Concat("The ", tx.Parent == null ? "transaction" : "savepoint", " can't be committed: a statement in it failed (",
                            failed.ToString(), ") and ", Provider.Name, " ended the transaction; it was rolled back. Catch the error in a savepoint (a nested BeginAsync) to go on after it",
                            caller == null ? "" : " (at " + caller + ")"), null, DbErrorKind.TransactionAborted, "Commit", caller, null, null);
                    }
                    if (t == tx)
                        break;
                }
            }
            List<Func<DbSession, ValueTask>> run = null;
            Enter(file, line);
            try
            {
                // savepoints opened inside it and still open are released with it
                while (Tx != null && Tx != tx && Tx.Parent != null)
                    await ReleaseAsync(Tx, file, line, ct);
                if (tx.Parent != null)
                    await ReleaseAsync(tx, file, line, ct);
                else
                {
                    if (tx.BeginSent)
                        await ControlAsync(DbEventKind.Commit, TheDb.CommitStatement(tx.Mode), tx.Mode, file, line, ct);
                    tx.State = 1;
                    Tx = null;
                    run = tx.Committed;
                }
            }
            finally
            {
                Exit();
            }
            if (run == null || run.Count == 0)
                return;
            List<Exception> errors = null;
            foreach (var a in run)
            {
                try
                {
                    await a(this);
                }
                catch (Exception ex)
                {
                    TheDb.Msg?.AddMessage(String.Concat(TheDb.LogPrefix, "An OnCommitted action failed"), ex, MessageLevels.Warning);
                    (errors ??= new()).Add(ex);
                }
            }
            if (errors != null)
                throw new AggregateException("OnCommitted actions failed (the transaction is committed)", errors);
        }

        async ValueTask ReleaseAsync(DbTx tx, String file, int line, CancellationToken ct)
        {
            await ControlAsync(DbEventKind.Savepoint, TheDb.SavepointStatement(tx.Savepoint, DbSavepointOp.Release), tx.Mode, file, line, ct);
            tx.State = 1;
            var parent = tx.Parent;
            if (tx.Committed != null)
                (parent.Committed ??= new()).AddRange(tx.Committed);
            if (tx.RolledBack != null)
                (parent.RolledBack ??= new()).AddRange(tx.RolledBack);
            Tx = parent;
        }

        internal async ValueTask RollbackTxAsync(DbTx tx, String file, int line, CancellationToken ct)
        {
            if (tx.State != 0)
                return;
            CheckOpen();
            List<Action> actions = null;
            Enter(file, line);
            try
            {
                // the savepoints inside it end with it (their OnRolledBack actions run too, innermost first)
                while (Tx != null && Tx != tx)
                {
                    var inner = Tx;
                    inner.State = 2;
                    if (inner.RolledBack != null)
                        (actions ??= new()).AddRange(inner.RolledBack);
                    Tx = inner.Parent;
                }
                if (tx.RolledBack != null)
                    (actions ??= new()).AddRange(tx.RolledBack);
                tx.State = 2;
                Tx = tx.Parent;
                if (tx.Parent != null)
                    await ControlAsync(DbEventKind.Savepoint, TheDb.SavepointStatement(tx.Savepoint, DbSavepointOp.Rollback), tx.Mode, file, line, ct);
                else if (tx.BeginSent)
                    await ControlAsync(DbEventKind.Rollback, TheDb.RollbackStatement(tx.Mode), tx.Mode, file, line, ct);
            }
            finally
            {
                Exit();
                if (actions != null)
                {
                    foreach (var a in actions)
                    {
                        try
                        {
                            a();
                        }
                        catch (Exception ex)
                        {
                            TheDb.Msg?.AddMessage(String.Concat(TheDb.LogPrefix, "An OnRolledBack action failed"), ex, MessageLevels.Warning);
                        }
                    }
                }
            }
        }

        #endregion//Transactions
    }
}
