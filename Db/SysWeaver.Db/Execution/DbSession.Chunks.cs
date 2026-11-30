using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Db.Testing;

namespace SysWeaver.Db
{
    // Bulk chunks (InsertManyAsync / InsertIgnoreManyAsync / UpsertManyAsync and their stream forms) pipelined in one round trip:
    // - the chunk statements of a write are collected in a window (bounded by statements, estimated bytes and parameters) and sent as ONE DbBatch
    //   (MySql: MySqlBatch with the probe after each chunk; PostgreSql: NpgsqlBatch, affected rows / RETURNING per batch command; the fake: one
    //   recorded batch), a pending BEGIN as its first command;
    // - atomic outside a caller transaction: a write of more than one statement runs in an own transaction (BEGIN with the first window, COMMIT
    //   with the last one), so a failed chunk leaves nothing written. List / memory forms: one transaction for the whole write; stream forms:
    //   one per window (a stream is never held in one open transaction while the source is pulled);
    // - inside a caller transaction the chunks are part of it (no own BEGIN / COMMIT).
    public sealed partial class DbSession
    {
        /// <summary>
        /// The most statements of one pipelined bulk round trip (with the MySql probe that is twice as many batch commands)
        /// </summary>
        internal const int PipelineStatements = 4096;

        /// <summary>
        /// The most estimated bytes of the values of one pipelined bulk round trip (also at most half of MaxStatementBytes: MySqlConnector sends
        /// a MySqlBatch to MySql as one packet, limited by max_allowed_packet). Bounds the memory a huge write holds per round trip.
        /// </summary>
        internal const long PipelineBytes = 4L << 20;

        /// <summary>
        /// The most parameters of one pipelined bulk round trip (bounds the parameter objects held per round trip): the same as the session
        /// keeps in its chunk batch cache, so every window of a big write reuses the parameter objects of the first one
        /// </summary>
        internal const int PipelineParams = 1 << 16;

        /// <summary>
        /// The most write commands the session keeps in its chunk batch cache (with at most PipelineParams parameters in all)
        /// </summary>
        const int RetainCommands = 1024;

        DbBatch ChunkBatch;
        DbStatement[] ChunkSt;
        DbSlotType[][] ChunkTypes;
        DbBatchCommand[] ChunkCmds;
        int ChunkParams;

        /// <summary>
        /// Per cached write command: the number of the last chunk batch that used it (ChunkBatchNo, counted per RentChunkBatch)
        /// </summary>
        int[] ChunkUsed;
        int ChunkBatchNo;

        /// <summary>
        /// The number of the first chunk batch of the current write (BeginChunkWrite: a bulk write / stream, a WriteBatchAsync, BEGIN + a
        /// write). Commands used only by earlier writes are stale even when the last batch of the previous write used them, so a cache filled
        /// by another write's statements still makes room for the first window of the next write.
        /// </summary>
        int ChunkWriteStart;

        /// <summary>
        /// A new write starts on the chunk batch (see ChunkWriteStart)
        /// </summary>
        internal void BeginChunkWrite() => ChunkWriteStart = ChunkBatchNo + 1;

        /// <summary>
        /// The oldest chunk batch number whose commands a miss may not replace: this batch and the previous one, but only batches of the
        /// current write
        /// </summary>
        int ChunkKeep(int no) => Math.Max(no - 1, ChunkWriteStart);

        /// <summary>
        /// The parameterless commands of the chunk batch, cached like the write commands: the probe after the i-th write (ChunkProbes[i]), the
        /// last BEGIN (its text: the mode) and COMMIT. A MySql write of one statement per row (identities) sent a new probe command per row.
        /// </summary>
        DbBatchCommand[] ChunkProbes;
        String ChunkProbeText;
        DbBatchCommand ChunkBegin, ChunkCommit;

        /// <summary>
        /// The statement list and the row parts of the last chunk pipeline (taken while a pipeline runs: a stream pipeline holds them between
        /// its parts, a second write meanwhile makes its own)
        /// </summary>
        DbBatchList SpareChunkList;
        Object SpareChunkParts;

        /// <summary>
        /// The session's chunk batch (created once, emptied per round trip): its write commands are cached by position (statement + value
        /// types) and reused with new values, like the per statement command cache, so pipelining allocates no parameter objects per window
        /// </summary>
        DbBatch RentChunkBatch()
        {
            ++ChunkBatchNo;
            var b = ChunkBatch;
            if (b == null)
                return ChunkBatch = Provider.CreateBatch(Con);
            b.BatchCommands.Clear();
            if (b.Connection != Con)
                b.Connection = Con;
            return b;
        }

        /// <summary>
        /// Forget the chunk batch and its commands (after a failure: their state is unknown; when the connection is closed)
        /// </summary>
        void DropChunkBatch()
        {
            var b = ChunkBatch;
            ChunkBatch = null;
            ChunkSt = null;
            ChunkTypes = null;
            ChunkCmds = null;
            ChunkParams = 0;
            ChunkUsed = null;
            ChunkProbes = null;
            ChunkProbeText = null;
            ChunkCollect = null;
            ChunkBegin = null;
            ChunkCommit = null;
            try
            {
                b?.Dispose();
            }
            catch (Exception)
            {
                // a batch of a broken connection: nothing to release
            }
        }

        /// <summary>
        /// The write command for a statement in the chunk batch being built: a cached one of the same statement and value types not used in this
        /// batch yet (first the entry at the position, the usual hit: windows repeat their statements in order, then any entry), with the new
        /// values; else a new one, cached while the cache holds at most RetainCommands commands / PipelineParams parameters. A full cache makes
        /// room from entries the current write didn't use in this or its previous batch (ChunkKeep: commands of earlier writes are always
        /// replaceable): with windows of different statements (a write of 10k rows: two windows, the 2nd one with the smaller last chunk)
        /// the commands of the full windows stay and only the odd chunk's command is new, the windows don't replace each other's commands
        /// at position 0 on every write.
        /// </summary>
        DbBatchCommand ChunkCommand(DbBatch batch, int pos, DbStatement st, DbParamValues v)
        {
            st = Tagged(st);
            var n = st.Params.Count;
            var cmds = ChunkCmds;
            var no = ChunkBatchNo;
            if (cmds != null)
            {
                var hit = pos < cmds.Length && Reusable(pos, st, v, no) ? pos : -1;
                for (var i = 0; hit < 0 && i < cmds.Length; ++i)
                    if (i != pos && Reusable(i, st, v, no))
                        hit = i;
                if (hit >= 0)
                {
                    ChunkUsed[hit] = no;
                    var c = cmds[hit];
                    v.SetParameters(Provider, c.Parameters);
                    return c;
                }
            }
            var bc = batch.CreateBatchCommand();
            var text = st.SendText(Provider);
            bc.CommandText = text;
            var add = new AddVisitor { P = Provider, C = bc.Parameters, Infos = st.Params, Positional = !ReferenceEquals(text, st.Text) };
            v.Visit(ref add);
            if (cmds == null)
            {
                ChunkCmds = cmds = new DbBatchCommand[RetainCommands];
                ChunkSt = new DbStatement[RetainCommands];
                ChunkTypes = new DbSlotType[RetainCommands][];
                ChunkUsed = new int[RetainCommands];
            }
            // the slot: the position when free or stale, else any free slot, else any stale one (not used by this or the previous batch)
            var slot = pos < cmds.Length && Replaceable(pos, n, no) ? pos : -1;
            for (var i = 0; slot < 0 && i < cmds.Length; ++i)
                if (cmds[i] == null && ChunkParams + n <= PipelineParams)
                    slot = i;
            for (var i = 0; slot < 0 && i < cmds.Length; ++i)
                if (Replaceable(i, n, no))
                    slot = i;
            if (slot < 0 && n <= PipelineParams)
            {
                // make room: drop stale commands (not used by this or the previous batch, ex: the commands of an earlier write of other
                // statements) until the new one fits the parameter budget
                var keep = ChunkKeep(no);
                for (var i = 0; i < cmds.Length && ChunkParams + n > PipelineParams; ++i)
                {
                    var old = ChunkSt[i];
                    if (old == null || ChunkUsed[i] >= keep)
                        continue;
                    ChunkParams -= old.Params.Count;
                    cmds[i] = null;
                    ChunkSt[i] = null;
                    ChunkTypes[i] = null;
                }
                if (ChunkParams + n <= PipelineParams)
                {
                    if (pos < cmds.Length && cmds[pos] == null)
                        slot = pos;
                    for (var i = 0; slot < 0 && i < cmds.Length; ++i)
                        if (cmds[i] == null)
                            slot = i;
                }
            }
            if (slot >= 0)
            {
                var types = new DbSlotType[n];
                for (var i = 0; i < n; ++i)
                    types[i] = v.SlotTypeOf(i);
                ChunkParams += n - (ChunkSt[slot]?.Params.Count ?? 0);
                cmds[slot] = bc;
                ChunkSt[slot] = st;
                ChunkTypes[slot] = types;
                ChunkUsed[slot] = no;
            }
            return bc;
        }

        /// <summary>
        /// The cached command of a slot runs this statement with these value types and is not in the batch being built yet
        /// </summary>
        bool Reusable(int i, DbStatement st, DbParamValues v, int no)
        {
            if (!ReferenceEquals(ChunkSt[i], st) || ChunkUsed[i] == no)
                return false;
            var types = ChunkTypes[i];
            var n = st.Params.Count;
            if (types.Length != n)
                return false;
            for (var k = 0; k < n; ++k)
                if (!ReferenceEquals(types[k], v.SlotTypeOf(k)))
                    return false;
            return true;
        }

        /// <summary>
        /// A slot can take a new command of n parameters: free or stale (unused by this and the previous batch of the current write, see
        /// ChunkKeep), within the parameter budget
        /// </summary>
        bool Replaceable(int i, int n, int no)
        {
            var old = ChunkSt[i];
            if (old != null && ChunkUsed[i] >= ChunkKeep(no))
                return false;
            return ChunkParams - (old?.Params.Count ?? 0) + n <= PipelineParams;
        }

        /// <summary>
        /// Add the probe after the i-th write of the chunk batch (cached per position, up to RetainCommands)
        /// </summary>
        void AddChunkProbe(DbBatch batch, int i, String probe)
        {
            var cmds = ChunkProbes;
            if (!ReferenceEquals(ChunkProbeText, probe))
            {
                cmds = null;
                ChunkProbes = null;
                ChunkProbeText = probe;
            }
            DbBatchCommand c = null;
            if (cmds != null && i < cmds.Length)
                c = cmds[i];
            if (c == null)
            {
                c = batch.CreateBatchCommand();
                c.CommandText = probe;
                if (i < RetainCommands)
                {
                    cmds ??= ChunkProbes = new DbBatchCommand[RetainCommands];
                    cmds[i] = c;
                }
            }
            batch.BatchCommands.Add(c);
        }

        /// <summary>
        /// The collecting commands of the chunk batch (DbBatchCollect): one command object is enough for all writes in the middle of a group,
        /// the first (it carries the mark) and the last ones are cached per group
        /// </summary>
        DbBatchCollect ChunkCollect;
        DbBatchCommand ChunkCollectNext, ChunkCollectLast;
        List<DbBatchCommand> ChunkCollectFirst, ChunkCollectOnly;

        /// <summary>
        /// Add the command after the i-th of n writes that collects its result / returns the collected ones of its group
        /// </summary>
        void AddChunkCollect(DbBatch batch, DbBatchCollect collect, int i, int n, long mark)
        {
            if (!ReferenceEquals(ChunkCollect, collect))
            {
                ChunkCollect = collect;
                ChunkCollectNext = null;
                ChunkCollectLast = null;
                ChunkCollectFirst = null;
                ChunkCollectOnly = null;
            }
            var g = i / BatchCollectWrites;
            var first = i % BatchCollectWrites == 0;
            var last = i == n - 1 || i % BatchCollectWrites == BatchCollectWrites - 1;
            DbBatchCommand c;
            if (first)
            {
                var list = last ? ChunkCollectOnly ??= new() : ChunkCollectFirst ??= new();
                while (list.Count <= g)
                {
                    var m = batch.CreateBatchCommand();
                    m.CommandText = last ? collect.Only : collect.First;
                    var p = m.CreateParameter();
                    p.DbType = System.Data.DbType.Int64;
                    m.Parameters.Add(p);
                    list.Add(m);
                }
                c = list[g];
                c.Parameters[0].Value = mark + i;
            }
            else
            {
                c = last ? ChunkCollectLast : ChunkCollectNext;
                if (c == null)
                {
                    c = batch.CreateBatchCommand();
                    c.CommandText = last ? collect.Last : collect.Next;
                    if (last)
                        ChunkCollectLast = c;
                    else
                        ChunkCollectNext = c;
                }
            }
            batch.BatchCommands.Add(c);
        }

        /// <summary>
        /// Add a BEGIN (begin = true) or COMMIT text to the chunk batch: the cached command when it has this text
        /// </summary>
        void AddChunkControl(DbBatch batch, String text, bool begin)
        {
            var c = begin ? ChunkBegin : ChunkCommit;
            if (c == null || !ReferenceEquals(c.CommandText, text))
            {
                c = batch.CreateBatchCommand();
                c.CommandText = text;
                if (begin)
                    ChunkBegin = c;
                else
                    ChunkCommit = c;
            }
            batch.BatchCommands.Add(c);
        }

        /// <summary>
        /// The value sets of this session's chunk statements (multi row statements of thousands of parameters), kept between writes: from the
        /// shared value set pool (per thread caches in front of it) a chunk would get whatever set the thread has, mostly a small one that grows by
        /// doubling to the chunk's size (2 MB of slot arrays for a 20k parameter chunk) whenever a write resumes on another thread. Bounded: at most SpareValueSets sets with PipelineParams slots in all.
        /// </summary>
        DbParamValues[] SpareChunkValues;
        int SpareChunkValueCount;
        int SpareChunkValueSlots;

        const int SpareValueSets = 64;

        /// <summary>
        /// The bytes of the arrays kept with SpareChunkValues (PostgreSql: one array parameter per column of a chunk)
        /// </summary>
        int SpareChunkArrayBytes;

        const int MaxChunkArrayBytes = 1024 * 1024;

        /// <summary>
        /// Arrays the generated ids of chunk statements are read into (kept: most chunks of a write have the same row count)
        /// </summary>
        long[][] SpareIds;

        const int SpareIdArrays = 8;
        const int MaxSpareIds = 16 * 1024;

        long[] RentIds(int n)
        {
            var s = SpareIds;
            if (s != null)
                for (var i = 0; i < s.Length; ++i)
                {
                    var a = s[i];
                    if (a == null || a.Length != n)
                        continue;
                    s[i] = null;
                    Array.Clear(a);
                    return a;
                }
            return new long[n];
        }

        void ReturnIds(long[] a)
        {
            if (a == null || a.Length > MaxSpareIds)
                return;
            var s = SpareIds ??= new long[SpareIdArrays][];
            var slot = 0;
            for (var i = 0; i < s.Length; ++i)
                if (s[i] == null)
                {
                    slot = i;
                    break;
                }
            s[slot] = a;
        }

        /// <summary>
        /// A value set for a chunk statement of n parameters: a kept one that holds n (the smallest such), else a new one sized for n
        /// </summary>
        /// <param name="n">Parameters</param>
        /// <param name="rows">Rows per array parameter (0 = no arrays): a set with arrays of exactly that length is taken first</param>
        internal DbParamValues RentChunkValues(int n, int rows = 0)
        {
            var a = SpareChunkValues;
            var best = -1;
            if (rows > 0)
            {
                for (var i = 0; i < SpareChunkValueCount && best < 0; ++i)
                    if (a[i].Capacity >= n && a[i].ArrayRows == rows)
                        best = i;
            }
            else
                for (var i = 0; i < SpareChunkValueCount; ++i)
                {
                    var c = a[i].Capacity;
                    if (c >= n && (best < 0 || c < a[best].Capacity))
                        best = i;
                }
            if (best < 0 && rows > 0 && SpareChunkArrayBytes >= MaxChunkArrayBytes / 2)
            {
                // arrays of other lengths hold the budget: the oldest makes room
                var old = a[0];
                SpareChunkValueSlots -= old.Capacity;
                SpareChunkArrayBytes -= old.ArrayBytesKept;
                a[0] = a[--SpareChunkValueCount];
                a[SpareChunkValueCount] = null;
                old.DropArrays();
                DbParamValues.Return(old);
            }
            DbParamValues v;
            if (best >= 0)
            {
                v = a[best];
                SpareChunkValueSlots -= v.Capacity;
                a[best] = a[--SpareChunkValueCount];
                a[SpareChunkValueCount] = null;
            }
            else
                v = DbParamValues.Rent();
            v.EnsureCapacity(n);
            v.KeepArrays();
            SpareChunkArrayBytes -= v.ArrayBytesKept;
            return v;
        }

        /// <summary>
        /// A chunk value set is done (its statement was sent or dropped): reset and kept for the next chunk, or back to the shared pool
        /// </summary>
        internal void ReturnChunkValues(DbParamValues v)
        {
            v.Reset();
            var c = v.Capacity;
            // a set with array parameters (a few slots) is kept for its arrays
            var arrays = v.ArrayBytesKept;
            if ((c >= 64 || arrays > 0) && SpareChunkValueCount < SpareValueSets && SpareChunkValueSlots + c <= PipelineParams && SpareChunkArrayBytes + arrays <= MaxChunkArrayBytes)
            {
                var a = SpareChunkValues ??= new DbParamValues[SpareValueSets];
                a[SpareChunkValueCount++] = v;
                SpareChunkValueSlots += c;
                SpareChunkArrayBytes += arrays;
                return;
            }
            v.DropArrays();
            DbParamValues.Return(v);
        }

        /// <summary>
        /// The statement list of a chunk pipeline / batch: the session's spare one (emptied) or a new one
        /// </summary>
        DbBatchList RentChunkList()
        {
            var l = SpareChunkList;
            if (l == null)
                return new DbBatchList();
            SpareChunkList = null;
            return l;
        }

        /// <summary>
        /// Return a statement list (cleared: the owned values go back to their pool); kept while it holds at most PipelineStatements entries
        /// </summary>
        void ReturnChunkList(DbBatchList l)
        {
            l.Clear();
            if (l.Capacity <= PipelineStatements * 2)
                SpareChunkList = l;
        }

        long PipelineByteLimit()
        {
            var max = TheDb.Dialect.Caps.MaxStatementBytes;
            var n = PipelineBytes;
            if (max > 0)
                n = Math.Min(n, max / 2);
            return Math.Max(n, 64 * 1024);
        }

        /// <summary>
        /// Run the chunk statements of a bulk write (results in Affected / Ids / Ret). One statement without a commit runs on its own (the
        /// single statement path: prepare, BEGIN with the write); more statements go in one round trip where the dialect can pipeline them
        /// (BatchProbe, BatchAffected, the fake), else one by one. commit: the root transaction is committed with the batch.
        /// Returns true when the COMMIT was sent with the batch (the caller completes it with <see cref="CommittedInBatch"/>).
        /// </summary>
        internal async ValueTask<bool> ChunksAsync(DbBatchList l, bool commit, String file, int line, CancellationToken ct)
        {
            var n = l.Count;
            if (l.Affected.Length < n)
            {
                l.Affected = new long[n];
                l.Ids = new long[n];
            }
            if (n == 0)
                return false;
            var ret = l.Ret[0] != null;
            var d = TheDb.Dialect;
            if (n > 1 || commit)
            {
                if (Fake != null)
                    return await FakeChunksAsync(l, commit, file, line, ct);
                if (!ret && d.BatchProbe != null)
                    return await BatchAsync(l, commit, file, line, ct);
                // a server that continues after a failed command pipelines only in the batch's own transaction (BatchContinuesAfterError)
                // (a connector that prepares multi row statements executes them one by one: a batch command can't be prepared, it would send the
                // text and the declaration of every parameter again)
                if ((d.BatchAffected || ret && d.BatchProbe != null) && !Provider.PreparesMultiRow && (!d.BatchContinuesAfterError || commit && Tx != null && Tx == Tx.Root))
                    return await PipelineAsync(l, commit, d.BatchAffected, file, line, ct);
            }
            for (var i = 0; i < n; ++i)
            {
                if (l.Ret[i] != null)
                {
                    l.Affected[i] = await ReturningAsync(l.St[i], l.V[i], file, line, l.Ret[i], ct);
                    l.Ids[i] = 0;
                }
                else
                {
                    l.Affected[i] = await NonQueryAsync(l.St[i], l.V[i], null, file, line, ct);
                    l.Ids[i] = LastInsertId;
                }
            }
            return false;
        }

        /// <summary>
        /// The statements in one DbBatch without a probe: RETURNING results are read per command (ids in order, affected = rows returned),
        /// the affected rows of the other commands from DbBatchCommand.RecordsAffected (affectedPerCommand: Npgsql; RETURNING only otherwise).
        /// A pending BEGIN travels as the first command, the COMMIT of the root transaction as the last one.
        /// </summary>
        async ValueTask<bool> PipelineAsync(DbBatchList l, bool commit, bool affectedPerCommand, String file, int line, CancellationToken ct)
        {
            var n = l.Count;
            if (LockWaitSeconds != AppliedLockWait)
                await FlushAsync(file, line, ct);
            var tx = Tx;
            var root = tx?.Root;
            DbStatement begin = null;
            if (root != null && !root.BeginSent)
                begin = TheDb.BeginStatement(root.Mode);
            if (commit && (root == null || tx != root))
                commit = false;
            // a server whose batch commands can't begin / end a transaction (SQL Server): BEGIN goes first on its own, the COMMIT is left to the
            // caller (returns false); the callers pipeline several writes there only in the batch's own transaction (see BatchContinuesAfterError)
            if (TheDb.Dialect.BatchContinuesAfterError)
            {
                if (begin != null)
                {
                    await FlushAsync(file, line, ct);
                    begin = null;
                }
                commit = false;
            }
            var batch = RentChunkBatch();
            batch.Timeout = TimeoutSeconds;
            if (begin != null)
                AddChunkControl(batch, begin.Text, true);
            var off = batch.BatchCommands.Count;
            for (var i = 0; i < n; ++i)
                batch.BatchCommands.Add(ChunkCommand(batch, i, l.St[i], l.V[i]));
            if (commit)
                AddChunkControl(batch, TheDb.CommitStatement(root.Mode).Text, false);
            var start = Start(l.St[0], file, line);
            var done = 0;
            if (begin != null)
                root.BeginSent = true;      // from here on a failure must roll back on the server
            try
            {
                await using (var r = await batch.ExecuteReaderAsync(ct))
                {
                    // the reader is on the first result set: commands without one (BEGIN, writes without RETURNING) are skipped by the connector
                    var first = true;
                    for (; done < n; ++done)
                    {
                        var ids = l.Ret[done];
                        l.Ids[done] = 0;
                        if (ids == null)
                            continue;
                        if (!first && !await r.NextResultAsync(ct))
                            throw new InvalidOperationException("The batch returned fewer results than statements with RETURNING");
                        first = false;
                        var k = 0;
                        while (await r.ReadAsync(ct))
                        {
                            if (k < ids.Length && r.FieldCount > 0 && !r.IsDBNull(0))
                                ids[k] = DbPositional<long>.Scalar(r, 0);
                            ++k;
                        }
                        l.Affected[done] = k;
                        SortIdentities(l.St[done], ids, k);
                    }
                    while (await r.NextResultAsync(ct))
                    {
                    }
                }
                if (affectedPerCommand)
                    for (var i = 0; i < n; ++i)
                    {
                        var a = batch.BatchCommands[off + i].RecordsAffected;
                        if (a >= 0 || l.Ret[i] == null)
                            l.Affected[i] = Math.Max(a, 0);
                    }
                else
                    for (var i = 0; i < n; ++i)
                        if (l.Ret[i] == null)
                            l.Affected[i] = 0;
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                var idx = Math.Min(done, n - 1);
                if (ex is System.Data.Common.DbException de && de.BatchCommand != null)
                {
                    var k = batch.BatchCommands.IndexOf(de.BatchCommand) - off;
                    if (k >= 0 && k < n)
                        idx = k;
                }
                DropChunkBatch();
                var err = Failure(ex, l.St[idx], l.V[idx], file, line);
                CurrentStatement = null;
                if (begin != null)
                    TheDb.TheDiagnostics.Event(DbEventKind.Begin, this, begin, file, line, root.Mode);
                for (var i = 0; i < idx; ++i)
                    TheDb.TheDiagnostics.Statement(this, l.St[i], l.V[i], file, line, start, l.Affected[i], null);
                TheDb.TheDiagnostics.Statement(this, l.St[idx], l.V[idx], file, line, start, 0, err);
                throw err;
            }
            catch (Exception)
            {
                DropChunkBatch();
                CurrentStatement = null;
                throw;
            }
            CurrentStatement = null;
            if (begin != null)
                TheDb.TheDiagnostics.Event(DbEventKind.Begin, this, begin, file, line, root.Mode);
            for (var i = 0; i < n; ++i)
                TheDb.TheDiagnostics.Statement(this, l.St[i], l.V[i], file, line, start, l.Affected[i], null);
            LastInsertId = 0;
            return commit;
        }

        /// <summary>
        /// The fake's pipelined round trip: the statements are answered one by one by the script (a failure stops the batch like a server does),
        /// recorded as ONE <see cref="DbFakeBatch"/>; a pending BEGIN / the COMMIT are Begin / Commit events of the batch
        /// </summary>
        async ValueTask<bool> FakeChunksAsync(DbBatchList l, bool commit, String file, int line, CancellationToken ct)
        {
            var n = l.Count;
            if (LockWaitSeconds != AppliedLockWait)
                await FlushAsync(file, line, ct);
            var tx = Tx;
            var root = tx?.Root;
            if (commit && (root == null || tx != root))
                commit = false;
            var caller = DbCallers.Text(file, line);
            var begin = root != null && !root.BeginSent;
            if (begin)
            {
                var b = TheDb.BeginStatement(root.Mode);
                root.BeginSent = true;
                Fake.Event(DbEventKind.Begin, this, b, root.Mode, caller);
                TheDb.TheDiagnostics.Event(DbEventKind.Begin, this, b, file, line, root.Mode);
            }
            var done = 0;
            var failed = true;
            try
            {
                for (; done < n; ++done)
                {
                    var st = l.St[done];
                    var v = l.V[done];
                    var ids = l.Ret[done];
                    var start = Start(st, file, line);
                    long rows = 0;
                    DbStatementException err = null;
                    try
                    {
                        var a = await Fake.ExecuteAsync(this, Tagged(st), v, ids != null ? DbFakeExpect.Rows : DbFakeExpect.NonQuery, caller, ct);
                        l.Ids[done] = ids != null ? 0 : a.LastInsertId;
                        if (ids != null && a.Reader != null)
                        {
                            var r = a.Reader;
                            var k = 0;
                            while (await r.ReadAsync(ct))
                            {
                                if (k < ids.Length && r.FieldCount > 0 && !r.IsDBNull(0))
                                    ids[k] = DbPositional<long>.Scalar(r, 0);
                                ++k;
                            }
                            var affected = r.RecordsAffected;
                            rows = affected >= 0 ? affected : k;
                            await r.DisposeAsync();
                        }
                        else
                            rows = a.Affected;
                        l.Affected[done] = rows;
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
                failed = false;
            }
            finally
            {
                if (commit && !failed)
                    Fake.Event(DbEventKind.Commit, this, TheDb.CommitStatement(root.Mode), root.Mode, caller);
                Fake.Script.RecordBatch(new DbFakeBatch(Math.Min(done + 1, n), begin, commit && !failed, failed));
            }
            LastInsertId = l.Ids[n - 1];
            return commit;
        }

        /// <summary>
        /// One bulk write (or one stream) as pipelined chunk statements: chunks are added, sent when the window is full (one round trip each),
        /// the results written back (counts, identities, progress). Used while the session is entered (busy).
        /// </summary>
        sealed class ChunkPipe<T>
        {
            /// <param name="s">The session</param>
            /// <param name="table">The table</param>
            /// <param name="kind">Insert / InsertIgnore / Upsert</param>
            /// <param name="ub">The merge overrides of an upsert (or null)</param>
            /// <param name="o">The options</param>
            /// <param name="st1">The single row statement of the first rows (decides identities and the one statement per row mode)</param>
            /// <param name="whole">True: the whole write is one transaction outside a caller transaction (list / memory forms); false: each
            /// window is (stream forms)</param>
            /// <param name="file">Caller file</param>
            /// <param name="line">Caller line</param>
            public ChunkPipe(DbSession s, DbTable<T> table, DbWriteKind kind, DbUpsertBuilder<T> ub, DbWriteOptions o, DbStatement st1, bool whole, String file, int line)
            {
                S = s;
                Table = table;
                Kind = kind;
                Ub = ub;
                O = o;
                Whole = whole;
                File = file;
                Line = line;
                var plan1 = (DbRowPlan<T>)st1.Extra;
                Identity = plan1.Identity;
                var caps = s.TheDb.Dialect.Caps;
                ListParameters = caps.ListParameters;
                WantIds = Identity != null && o.ReturnIdentities;
                Returning = WantIds && s.ReturningIdentity;
                // ids not wanted: the chunk statements leave the RETURNING out (no ids sent back; MySqlConnector would also report -1 rows for
                // a non query with a result set)
                NoReturning = Identity != null && !WantIds && s.ReturningIdentity;
                // one statement per row, the id of each: MySql with innodb_autoinc_lock_mode 2 (ids of a multi row INSERT may interleave)
                PerRow = WantIds && !caps.ListParameters && !Returning && !caps.IdentityContiguous;
                Chunk = s.ChunkRows(plan1.PerRow, o);
                OneChunk = s.TheDb.Dialect.ChunkParameters > 0 && plan1.PerRow > 0 ? Math.Min(Chunk * 2, s.ChunkRows(plan1.PerRow, o, false)) : 0;
                MaxBytes = s.PipelineByteLimit();
                // the session's spare list and parts (their arrays grew to the window size: 4 x 32 KB per 1000 rows of one statement per row)
                L = s.RentChunkList();
                s.BeginChunkWrite();
                Parts = s.SpareChunkParts as List<ReadOnlyMemory<T>> ?? new();
                if (ReferenceEquals(s.SpareChunkParts, Parts))
                    s.SpareChunkParts = null;
            }

            readonly DbSession S;
            readonly DbTable<T> Table;
            readonly DbWriteKind Kind;
            readonly DbUpsertBuilder<T> Ub;
            readonly DbWriteOptions O;
            readonly bool Whole;
            readonly String File;
            readonly int Line;
            readonly DbMember Identity;
            readonly bool ListParameters;
            readonly bool WantIds;
            readonly bool Returning;
            readonly bool NoReturning;
            readonly bool PerRow;
            readonly int Chunk;
            /// <summary>
            /// Rows that still go in one statement (a dialect with a preferred chunk size, DbDialect.ChunkParameters), 0 = Chunk
            /// </summary>
            readonly int OneChunk;
            readonly long MaxBytes;
            readonly DbBatchList L;
            readonly List<ReadOnlyMemory<T>> Parts;
            bool Released;
            long Bytes;
            int Params;
            /// <summary>
            /// The bytes of the arrays in the window: a window that fits the session's budget reuses its arrays (PostgreSql, 4.6 MB for 100k rows otherwise)
            /// </summary>
            int Arrays;
            bool Explicit;
            DbTx Own;

            /// <summary>
            /// The rows written so far (Upsert: the rows sent, else the affected rows)
            /// </summary>
            public long Total;

            /// <summary>
            /// Rows with explicit identity values follow: the dialect's statement before them runs now (once), the one after them when the
            /// write completes (PostgreSql setval, in the transaction)
            /// </summary>
            public async ValueTask ExplicitAsync(CancellationToken ct)
            {
                if (Explicit)
                    return;
                Explicit = true;
                await S.ExplicitIdentityAsync(Table, true, File, Line, ct);
            }

            /// <summary>
            /// Add rows (validated already): bound into chunk statements (or one statement per row), a full window is sent
            /// </summary>
            /// <param name="rows">The rows, kept until their window is sent (identities are written back into them)</param>
            /// <param name="st1">The single row statement of these rows</param>
            /// <param name="ct">Cancellation</param>
            public async ValueTask AddAsync(ReadOnlyMemory<T> rows, DbStatement st1, CancellationToken ct)
            {
                if (PerRow)
                {
                    for (var i = 0; i < rows.Length; ++i)
                    {
                        if (!Fits(st1))
                            await FlushAsync(false, ct);
                        var r = rows.Span[i];
                        var v = DbParamValues.Rent();
                        L.Add(st1, v, true, null);
                        DbRowWrites.Bind(st1, ref r, v, 0);
                        Parts.Add(rows.Slice(i, 1));
                        Account(st1, v);
                    }
                    return;
                }
                // uniform chunks: k = ceil(rows / Chunk) chunks of q or q + 1 rows (1001 rows: 501 + 500, not 1000 + 1), so a write has at most two
                // adjacent shapes and an odd remainder doesn't add a tiny statement of its own (and its new command) to every write
                // (a write that is at most twice the preferred chunk is one statement: no transaction of its own)
                var chunk = rows.Length <= OneChunk ? Math.Max(Chunk, rows.Length) : Chunk;
                var k = (rows.Length + chunk - 1) / chunk;
                var q = k == 0 ? 0 : rows.Length / k;
                var big = k == 0 ? 0 : rows.Length - q * k;
                for (int c = 0, start = 0; c < k; ++c)
                {
                    var n = c < big ? q + 1 : q;
                    var part = rows.Slice(start, n);
                    start += n;
                    var head = part.Span[0];
                    var shapeRows = ListParameters ? 2 : n;
                    var st = shapeRows == 1 && !NoReturning ? st1 : DbRowWrites.Statement(Table, Kind, ref head, default, Ub, shapeRows, NoReturning);
                    var plan = (DbRowPlan<T>)st.Extra;
                    if (!Fits(st))
                        await FlushAsync(false, ct);
                    // the session's value sets for chunk statements (not owned by the list: Clear gives them back to the session)
                    var v = S.RentChunkValues(st.Params.Count, ListParameters && shapeRows > 1 ? n : 0);
                    L.Add(st, v, false, Returning ? S.RentIds(n) : null);
                    Parts.Add(part);
                    if (ListParameters && shapeRows > 1)
                    {
                        plan.BindArrays(part.Span, v);
                        Arrays += v.ArrayBytesKept;
                    }
                    else
                        for (var i = 0; i < n; ++i)
                        {
                            var r = part.Span[i];
                            DbRowWrites.Bind(st, ref r, v, i);
                        }
                    v.CheckComplete(st.Params.Count, st.Id);
                    Account(st, v);
                }
            }

            void Account(DbStatement st, DbParamValues v)
            {
                Bytes += st.Text.Length + v.EstimateBytes();
                Params += v.Count;
            }

            /// <summary>
            /// True when one more statement fits the window (an empty window takes any statement). One statement per row in one transaction
            /// (list / memory forms: the windows are not visible): at most RetainCommands per window, so every window reuses the cached write and
            /// probe commands (in larger windows the commands beyond RetainCommands would be new in every window). A stream
            /// commits per window: its windows keep their size (what a failure leaves unwritten).
            /// </summary>
            bool Fits(DbStatement st) => L.Count == 0 || L.Count < (PerRow && Whole ? RetainCommands : PipelineStatements) && Bytes < MaxBytes && Params + st.Params.Count <= PipelineParams && Arrays < MaxChunkArrayBytes;

            /// <summary>
            /// Send the window (last: the write ends with it)
            /// </summary>
            async ValueTask FlushAsync(bool last, CancellationToken ct)
            {
                var n = L.Count;
                if (n == 0)
                    return;
                var s = S;
                // more than one statement outside a transaction: an own one, so a failed chunk leaves nothing written
                if (s.Tx == null && (n > 1 || Whole && !last))
                {
                    Own = s.OwnTx();
                    s.Tx = Own;
                }
                var commit = Own != null && (last ? !Explicit : !Whole);
                bool committed;
                try
                {
                    committed = await s.ChunksAsync(L, commit, File, Line, ct);
                }
                catch
                {
                    Clear();
                    await FailAsync();
                    throw;
                }
                Results(n);
                Clear();
                if (commit)
                    await EndOwnAsync(committed, ct);
            }

            void Results(int n)
            {
                var l = L;
                for (var i = 0; i < n; ++i)
                {
                    var part = Parts[i];
                    Total += Kind == DbWriteKind.Upsert ? part.Length : l.Affected[i];
                    if (WantIds)
                    {
                        var ids = l.Ret[i];
                        if (ids != null)
                        {
                            for (var j = 0; j < part.Length; ++j)
                                if (ids[j] != 0)
                                {
                                    var r = part.Span[j];
                                    SetIdentity(ref r, Identity, ids[j]);
                                }
                        }
                        else
                        {
                            var id = l.Ids[i];
                            if (id != 0)
                                for (var j = 0; j < part.Length; ++j)
                                {
                                    var r = part.Span[j];
                                    SetIdentity(ref r, Identity, id + j);
                                }
                        }
                    }
                    if (!PerRow)
                        O.OnProgress?.Invoke(Total);
                }
                if (PerRow)
                    O.OnProgress?.Invoke(Total);
            }

            void Clear()
            {
                // chunk statements: the value sets are the session's (RentChunkValues), one statement per row: the list owns them (pooled)
                if (!PerRow)
                {
                    var v = L.V;
                    for (var i = 0; i < v.Count; ++i)
                        if (v[i] != null)
                            S.ReturnChunkValues(v[i]);
                    v.Clear();
                }
                var ret = L.Ret;
                for (var i = 0; i < ret.Count; ++i)
                    S.ReturnIds(ret[i]);
                L.Clear();
                Parts.Clear();
                Bytes = 0;
                Params = 0;
                Arrays = 0;
            }

            /// <summary>
            /// The list and the parts go back to the session (once, empty)
            /// </summary>
            void Release()
            {
                if (Released)
                    return;
                Released = true;
                Clear();
                S.ReturnChunkList(L);
                if (Parts.Capacity <= PipelineStatements * 2)
                    S.SpareChunkParts = Parts;
            }

            /// <summary>
            /// The write is complete: the last window, the statement after explicit identities, the COMMIT of the own transaction
            /// </summary>
            public async ValueTask CompleteAsync(CancellationToken ct)
            {
                await FlushAsync(true, ct);
                if (Explicit)
                    await S.ExplicitIdentityAsync(Table, false, File, Line, ct);
                if (Own != null)
                    await EndOwnAsync(false, ct);
                Release();
            }

            /// <summary>
            /// The write failed: drop the pending chunks, roll the own transaction back (nothing of the write stays)
            /// </summary>
            public async ValueTask FailAsync()
            {
                Clear();
                Release();
                var own = Own;
                if (own == null)
                    return;
                Own = null;
                var s = S;
                s.Exit();
                try
                {
                    await s.RollbackTxAsync(own, File, Line, CancellationToken.None);
                }
                finally
                {
                    s.ReturnOwnTx(own);
                    s.Enter(File, Line);
                }
            }

            async ValueTask EndOwnAsync(bool committedInBatch, CancellationToken ct)
            {
                var own = Own;
                if (own == null)
                    return;
                Own = null;
                var s = S;
                s.Exit();
                try
                {
                    if (committedInBatch)
                        await s.CommittedInBatch(own, File, Line);
                    else
                        await s.CommitTxAsync(own, File, Line, ct);
                }
                finally
                {
                    s.ReturnOwnTx(own);
                    s.Enter(File, Line);
                }
            }

#if DEBUG
            /// <summary>
            /// Debug only: the pending window and the progress
            /// </summary>
            public override String ToString() => String.Concat(Kind.ToString(), " into ", Table.Ref.Quoted, ": ", L.Count.ToString(), " pending statements (~", Bytes.ToString(), " bytes), ", Total.ToString(), " rows written", PerRow ? ", one statement per row" : "", Own != null ? ", own transaction" : "");
#endif//DEBUG
        }
    }
}
