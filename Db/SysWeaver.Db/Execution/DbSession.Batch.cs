using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// The statements of one round trip (DbSession.BatchAsync): statement + bound values, results per statement after the run
    /// </summary>
    internal sealed class DbBatchList
    {
        public readonly List<DbStatement> St = new();
        public readonly List<DbParamValues> V = new();
        readonly List<bool> Owned = new();
        public long[] Affected = Array.Empty<long>();
        public long[] Ids = Array.Empty<long>();

        /// <summary>
        /// Per statement: the array its RETURNING ids are read into (in order), null = a statement without RETURNING (bulk chunks only)
        /// </summary>
        public readonly List<long[]> Ret = new();

        public int Count => St.Count;

        /// <summary>
        /// The capacity of the lists (a list kept for reuse is bounded by it)
        /// </summary>
        public int Capacity => St.Capacity;

        /// <summary>
        /// Add a statement (owned: the values are returned to the pool by Clear)
        /// </summary>
        public void Add(DbStatement st, DbParamValues v, bool owned) => Add(st, v, owned, null);

        /// <summary>
        /// Add a statement with the array its RETURNING ids are read into (null = no RETURNING)
        /// </summary>
        public void Add(DbStatement st, DbParamValues v, bool owned, long[] returning)
        {
            St.Add(st);
            V.Add(v);
            Owned.Add(owned);
            Ret.Add(returning);
        }

        public void Clear()
        {
            for (var i = 0; i < V.Count; ++i)
                if (Owned[i] && V[i] != null)
                    DbParamValues.Return(V[i]);
            St.Clear();
            V.Clear();
            Owned.Clear();
            Ret.Clear();
        }

#if DEBUG
        /// <summary>
        /// Debug only: the number of statements
        /// </summary>
        public override String ToString() => String.Concat("Batch of ", Count.ToString(), " statements");
#endif//DEBUG
    }

    // One round trip for several statements (MySqlBatch): every write is followed by the dialect's batch probe (affected rows + generated id,
    // which the connector doesn't report per batch command), a pending BEGIN travels as the first command, an optional COMMIT as the last one.
    // Dialects without a probe and the fake run the statements one by one (same results, same events).
    public sealed partial class DbSession
    {
        /// <summary>
        /// True when several statements can go in one round trip: a dialect with a batch probe (MySql) or one whose connector reports the
        /// affected rows per batch command (PostgreSql, <see cref="DbDialect.BatchAffected"/>)
        /// </summary>
        internal bool CanBatch => Fake == null && (TheDb.Dialect.BatchProbe != null || TheDb.Dialect.BatchAffected);

        /// <summary>
        /// Run the statements of the list (in order, results in Affected / Ids). commit: the root transaction (begun lazily, nothing sent for it
        /// yet or already begun) is committed in the same round trip; the caller completes it with <see cref="CommittedInBatch"/>.
        /// Returns true when the COMMIT was sent with the batch.
        /// The batch and its commands come from the session's chunk batch cache (DbSession.Chunks.cs).
        /// </summary>
        internal async ValueTask<bool> BatchAsync(DbBatchList l, bool commit, String file, int line, CancellationToken ct)
        {
            var n = l.Count;
            if (l.Affected.Length < n)
            {
                l.Affected = new long[n];
                l.Ids = new long[n];
            }
            if (n == 0)
                return false;
            // one by one: no batching, a single statement without anything to send with it, or several writes on a server that continues after
            // a failed command outside the batch's own transaction (BatchContinuesAfterError)
            if (!CanBatch || n == 1 && !commit && (Tx == null || Tx.Root.BeginSent)
                || n > 1 && TheDb.Dialect.BatchContinuesAfterError && !(commit && Tx != null && Tx == Tx.Root))
            {
                for (var i = 0; i < n; ++i)
                {
                    var ret = l.Ret[i];
                    if (ret != null)
                    {
                        // RETURNING (PostgreSql): the generated ids in order
                        l.Affected[i] = await ReturningAsync(l.St[i], l.V[i], file, line, ret, ct);
                        l.Ids[i] = ret.Length > 0 ? ret[0] : 0;
                        continue;
                    }
                    l.Affected[i] = await NonQueryAsync(l.St[i], l.V[i], null, file, line, ct);
                    l.Ids[i] = LastInsertId;
                }
                return false;
            }
            var probe = TheDb.Dialect.BatchProbe;
            if (probe == null)
            {
                // no probe (PostgreSql): one DbBatch, affected rows per command, RETURNING ids read per command (the first id of each is
                // the statement's id, as the one by one path reports it)
                var committed = await PipelineAsync(l, commit, true, file, line, ct);
                for (var i = 0; i < n; ++i)
                {
                    var ret = l.Ret[i];
                    l.Ids[i] = ret != null && ret.Length > 0 && l.Affected[i] > 0 ? ret[0] : 0;
                }
                LastInsertId = l.Ids[n - 1];
                return committed;
            }
            // a changed lock wait timeout is its own round trip (rare); a pending BEGIN travels with the batch
            if (LockWaitSeconds != AppliedLockWait)
                await FlushAsync(file, line, ct);
            var tx = Tx;
            var root = tx?.Root;
            DbStatement begin = null;
            if (root != null && !root.BeginSent)
                begin = TheDb.BeginStatement(root.Mode);
            if (commit && (root == null || tx != root))
                commit = false;
            // the session's chunk batch and its cached commands (writes by position and statement, probes, BEGIN / COMMIT): a repeated batch of
            // the same statements (WriteBatchAsync, RunAsync, identities per row) creates no batch, command or parameter objects
            var batch = RentChunkBatch();
            batch.Timeout = TimeoutSeconds;
            if (begin != null)
                AddChunkControl(batch, begin.Text, true);
            // a statement with RETURNING (MariaDB) is its own result (the generated ids, affected = rows returned): no probe after it
            var anyRet = false;
            for (var i = 0; i < n && !anyRet; ++i)
                anyRet = l.Ret[i] != null;
            // many writes: their results are collected in the session and read once per BatchCollectWrites (DbBatchCollect)
            var collect = n >= BatchCollectMin && !anyRet ? TheDb.Dialect.BatchCollect : null;
            var mark = collect == null ? 0 : Interlocked.Add(ref BatchMark, n) - n + 1;
            for (var i = 0; i < n; ++i)
            {
                batch.BatchCommands.Add(ChunkCommand(batch, i, l.St[i], l.V[i]));
                if (collect != null)
                    AddChunkCollect(batch, collect, i, n, mark);
                else if (!anyRet || l.Ret[i] == null)
                    AddChunkProbe(batch, i, probe);
            }
            if (commit)
                AddChunkControl(batch, TheDb.CommitStatement(root.Mode).Text, false);
            var start = Start(l.St[0], file, line);
            var done = 0;
            if (begin != null)
                root.BeginSent = true;      // from here on a failure must roll back on the server
            try
            {
                await using var r = await batch.ExecuteReaderAsync(ct);
                for (; done < n; ++done)
                {
                    if (done > 0 && !await r.NextResultAsync(ct))
                        throw new InvalidOperationException("The batch returned fewer results than statements");
                    var ids = anyRet ? l.Ret[done] : null;
                    if (ids != null)
                    {
                        var k = 0;
                        while (await r.ReadAsync(ct))
                        {
                            if (k < ids.Length && r.FieldCount > 0 && !r.IsDBNull(0))
                                ids[k] = DbPositional<long>.Scalar(r, 0);
                            ++k;
                        }
                        l.Affected[done] = k;
                        SortIdentities(l.St[done], ids, k);
                        l.Ids[done] = k > 0 && ids.Length > 0 ? ids[0] : 0;
                        continue;
                    }
                    if (!await r.ReadAsync(ct))
                        throw new InvalidOperationException("The batch probe returned no row");
                    if (collect != null)
                    {
                        var expect = Math.Min(BatchCollectWrites, n - done);
                        if (Collected(l, done, r.GetString(0), mark + done) != expect)
                            throw new InvalidOperationException("The batch probe returned fewer results than statements");
                        done += expect - 1;
                        continue;
                    }
                    l.Affected[done] = r.IsDBNull(0) ? 0 : DbPositional<long>.Scalar(r, 0);
                    l.Ids[done] = l.Affected[done] <= 0 || r.IsDBNull(1) ? 0 : DbPositional<long>.Scalar(r, 1);      // LAST_INSERT_ID() is sticky: only a write that wrote rows reports one
                }
                while (await r.NextResultAsync(ct))
                {
                }
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                DropChunkBatch();
                if (collect != null && done < n)
                    done += await CollectedBeforeAsync(l, done, collect, mark);
                var idx = Math.Min(done, n - 1);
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
            LastInsertId = l.Ids[n - 1];
            return commit;
        }

        /// <summary>
        /// The writes whose results are collected before they are read (one result set): bounds the text the session variable holds
        /// </summary>
        const int BatchCollectWrites = 64;

        /// <summary>
        /// A single write is probed (one SELECT either way). From 2 writes on the results are collected: a result set per write costs the
        /// connector ~0.6 KB, measured on MariaDB 13.1 (2026-11-27) 5 / 20 writes allocate 14 / 19 % less with the same or less CPU; a SET
        /// costs the server a little more than the probe's SELECT (wall time +2 to +6 % up to 20 writes on MySql), allocations come first.
        /// </summary>
        const int BatchCollectMin = 2;

        /// <summary>
        /// Numbers the writes of the batches of the process: the first value a group collects is the number of its first write, so results
        /// another group left in the session variable are recognized after a failure
        /// </summary>
        static long BatchMark;

        /// <summary>
        /// Take the collected results ("mark,affected,id,affected,id,...") of the writes from pos on, returns their number (0 = not of this batch)
        /// </summary>
        static int Collected(DbBatchList l, int pos, String text, long mark)
        {
            var t = text.AsSpan();
            if (Next(ref t) != mark)
                return 0;
            var k = 0;
            while (t.Length > 0 && pos + k < l.Count)
            {
                var affected = Next(ref t);
                var id = Next(ref t);
                l.Affected[pos + k] = Math.Max(affected, 0);
                l.Ids[pos + k] = affected <= 0 ? 0 : id;      // LAST_INSERT_ID() is sticky: only a write that wrote rows reports one
                ++k;
            }
            return k;
        }

        static long Next(ref ReadOnlySpan<char> t)
        {
            var i = t.IndexOf(',');
            var s = i < 0 ? t : t.Slice(0, i);
            t = i < 0 ? default : t.Slice(i + 1);
            return long.Parse(s, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// After a failure: how many writes of the unread group ran (their results are still in the session variable), so the error names the
        /// statement that failed. 0 when it can't be read (the connection is gone).
        /// </summary>
        async ValueTask<int> CollectedBeforeAsync(DbBatchList l, int pos, DbBatchCollect collect, long mark)
        {
            try
            {
                if (Con == null || Con.State != System.Data.ConnectionState.Open)
                    return 0;
                await using var c = Con.CreateCommand();
                c.CommandText = collect.Read;
                c.CommandTimeout = 5;
                var text = await c.ExecuteScalarAsync(CancellationToken.None) as String;
                // (the group read before has another mark: 0, the first write of this group failed)
                var k = text == null ? 0 : Collected(l, pos, text, mark + pos);
                return Math.Min(k, l.Count - 1 - pos);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>
        /// PageAsync in one round trip: the page select and its COUNT(*) as two commands of one batch, read from one reader (a pending BEGIN /
        /// setting is flushed first). Returns the total.
        /// </summary>
        internal async ValueTask<long> PageBatchAsync<T>(DbStatement rowsSt, DbParamValues rowsV, DbStatement countSt, DbParamValues countV, int? timeout, List<T> rows, bool partial,
            IReadOnlyList<DbColumnBinding> bindings, String file, int line, CancellationToken ct)
        {
            await FlushAsync(file, line, ct);
            // the session's batch with its cached commands (a page of the same query creates no command objects)
            BeginChunkWrite();
            var batch = RentChunkBatch();
            batch.Timeout = timeout ?? TimeoutSeconds;
            batch.BatchCommands.Add(ChunkCommand(batch, 0, rowsSt, rowsV));
            batch.BatchCommands.Add(ChunkCommand(batch, 1, countSt, countV));
            var start = Start(rowsSt, file, line);
            long total = 0;
            var countDone = false;
            DbStatementException err = null;
            try
            {
                await using var r = await batch.ExecuteReaderAsync(ct);
                var mat = DbMaterializer<T>.Of(rowsSt, r, bindings, TheDb.Params.Converters);
                var markPartial = partial && !typeof(T).IsValueType;
                var marks = 0;
                while (await r.ReadAsync(ct))
                {
                    T row = default;
                    mat.Read(r, ref row);
                    if (markPartial && ++marks <= MaxPartialMarks)
                        PartialRows.AddOrUpdate(row, PartialMarker);
                    rows.Add(row);
                }
                CurrentStatement = countSt;
                if (!await r.NextResultAsync(ct))
                    throw new InvalidOperationException("The page batch returned no count");
                if (await r.ReadAsync(ct) && !r.IsDBNull(0))
                    total = DbPositional<long>.Scalar(r, 0);
                countDone = true;
                while (await r.NextResultAsync(ct))
                {
                }
                return total;
            }
            catch (Exception ex) when (Wrappable(ex))
            {
                err = Failure(ex, CurrentStatement ?? rowsSt, CurrentStatement == countSt ? countV : rowsV, file, line);
                DropChunkBatch();
                throw err;
            }
            catch (Exception)
            {
                DropChunkBatch();
                throw;
            }
            finally
            {
                var failedCount = CurrentStatement == countSt && !countDone;
                CurrentStatement = null;
                TheDb.TheDiagnostics.Statement(this, rowsSt, rowsV, file, line, start, rows.Count, failedCount ? null : err);
                if (countDone || failedCount)
                    TheDb.TheDiagnostics.Statement(this, countSt, countV, file, line, start, 1, failedCount ? err : null);
            }
        }

        static void AddText(System.Data.Common.DbBatch batch, String text)
        {
            var c = batch.CreateBatchCommand();
            c.CommandText = text;
            batch.BatchCommands.Add(c);
        }

        /// <summary>
        /// The root transaction was committed by the last command of a batch: end it like CommitTxAsync (event, OnCommitted actions)
        /// </summary>
        internal async ValueTask CommittedInBatch(DbTx tx, String file, int line)
        {
            TheDb.TheDiagnostics.Event(DbEventKind.Commit, this, TheDb.CommitStatement(tx.Mode), file, line, tx.Mode);
            tx.State = 1;
            Tx = null;
            var run = tx.Committed;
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
    }
}
