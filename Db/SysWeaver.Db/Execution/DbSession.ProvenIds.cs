using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    // Generated identities of multi row INSERTs on a server that doesn't promise consecutive ids (MySql with innodb_autoinc_lock_mode 2) and has
    // no RETURNING. A block is several multi row INSERTs followed by one INSERT of a single row, each reporting its FIRST id:
    //   F1 (n1 rows), F2 (n2 rows), ..., L (1 row)
    // The ids a session generates are strictly increasing, from row to row and from statement to statement. So the n1 ids of the first statement
    // are n1 different, increasing integers >= F1 and < F2: when F2 - F1 == n1 there is only one such set, F1 .. F2 - 1, and the same for every
    // following pair; the last statement is one row, its id is L. That is a proof for this block (whatever the lock mode, the increment settings or
    // what other sessions do), not an assumption about the server. When a difference isn't n (another session took ids in between,
    // auto_increment_increment > 1, a trigger) nothing is derived: the block is rolled back and its rows go the one statement per row way.
    public sealed partial class DbSession
    {
        /// <summary>
        /// Fewer rows than this are inserted one statement per row (the proof costs a COMMIT round trip of its own)
        /// </summary>
        const int ProvenIdRows = 8;

        /// <summary>
        /// The most multi row statements of one block (one round trip, and what a block that isn't proven does again)
        /// </summary>
        const int ProvenIdStatements = 8;

        /// <summary>
        /// The most writes that skip the proof after blocks that could not be proven (doubled per failed proof, see DbTable.ProofSkip)
        /// </summary>
        const int MaxProofSkip = 1024;

        bool CanProveIds<T>(DbTable<T> table, DbStatement st1, int rows, DbWriteKind kind, DbUpsertBuilder<T> ub, DbWriteOptions o, bool explicitId)
        {
            var d = TheDb.Dialect;
            if (kind != DbWriteKind.Insert || ub != null || explicitId || !o.ReturnIdentities || rows < ProvenIdRows || !d.ProvesIdentities || !CanBatch || d.BatchProbe == null)
                return false;
            var plan = (DbRowPlan<T>)st1.Extra;
            if (plan.Identity == null || ReturningIdentity || d.Caps.IdentityContiguous || d.Caps.ListParameters || ChunkRows(plan.PerRow, o) < 2)
                return false;
            // a table other sessions insert into all the time: don't try (and do again) every write
            if (Volatile.Read(ref table.ProofSkip) > 0)
            {
                Interlocked.Decrement(ref table.ProofSkip);
                return false;
            }
            return true;
        }

        /// <summary>
        /// Insert the rows as blocks with proven identities. Runs in the current transaction, outside one in an own transaction (box.Own: the
        /// caller commits or rolls it back). Returns the rows written (identities set): fewer than rows.Length when a block could not be proven
        /// (it was rolled back, the caller inserts the rest one statement per row).
        /// </summary>
        async ValueTask<int> ProvenInsertAsync<T>(DbTable<T> table, ReadOnlyMemory<T> rows, DbStatement st1, DbWriteOptions o, OwnTxBox box, String file, int line, CancellationToken ct)
        {
            var plan1 = (DbRowPlan<T>)st1.Extra;
            var identity = plan1.Identity;
            var chunk = ChunkRows(plan1.PerRow, o);
            var maxBytes = PipelineByteLimit();
            BeginChunkWrite();
            var l = RentChunkList();
            var starts = box.Starts;
            var pos = 0;
            try
            {
                while (pos < rows.Length)
                {
                    // the block: multi row statements, then one row
                    starts.Clear();
                    long bytes = 0;
                    var pars = 0;
                    var end = pos;
                    while (rows.Length - end > 1 && starts.Count < ProvenIdStatements && bytes < maxBytes)
                    {
                        var n = Math.Min(chunk, rows.Length - end - 1);
                        var part = rows.Slice(end, n);
                        var head = part.Span[0];
                        var st = n == 1 ? st1 : DbRowWrites.Statement(table, DbWriteKind.Insert, ref head, default, null, n);
                        if (starts.Count > 0 && pars + st.Params.Count + st1.Params.Count > PipelineParams)
                            break;
                        bytes += AddProven(l, st, part.Span);
                        pars += st.Params.Count;
                        starts.Add(end);
                        end += n;
                    }
                    AddProven(l, st1, rows.Span.Slice(end, 1));
                    starts.Add(end);
                    ++end;
                    // a block that isn't proven is undone alone: a savepoint, unless it is the first of the own transaction
                    DbTx save = null;
                    if (Tx == null)
                        Tx = box.Own = OwnTx();
                    else
                    {
                        Exit();
                        try
                        {
                            save = await BeginTxAsync(DbTxMode.Default, file, line, ct);
                        }
                        finally
                        {
                            Enter(file, line);
                        }
                    }
                    bool proven;
                    try
                    {
                        await BatchAsync(l, false, file, line, ct);
                        proven = Proven(l, starts, end);
                    }
                    catch when (save != null)
                    {
                        try
                        {
                            await EndProvenAsync(save, false, file, line, CancellationToken.None);
                        }
                        catch (Exception)
                        {
                            // a deadlock / a lost connection ended the whole transaction: the write's own error is thrown
                        }
                        throw;
                    }
                    if (!proven)
                    {
                        if (save == null)
                            box.Own = null;
                        await EndProvenAsync(save ?? Tx, false, file, line, CancellationToken.None);
                        table.ProofMissed(MaxProofSkip);
                        return pos;
                    }
                    if (save != null)
                        await EndProvenAsync(save, true, file, line, ct);
                    for (var i = 0; i < starts.Count; ++i)
                    {
                        var n = (i + 1 < starts.Count ? starts[i + 1] : end) - starts[i];
                        var id = l.Ids[i];
                        for (var j = 0; j < n; ++j)
                        {
                            var r = rows.Span[starts[i] + j];
                            SetIdentity(ref r, identity, id + j);
                        }
                        box.Total += l.Affected[i];
                    }
                    pos = end;
                    ClearProven(l);
                    o.OnProgress?.Invoke(box.Total);
                }
                table.ProofHeld();
                return pos;
            }
            finally
            {
                ClearProven(l);
                ReturnChunkList(l);
            }
        }

        /// <summary>
        /// The state of a proven insert its caller ends: the own transaction (null = the rows are part of the caller's, or nothing is open) and
        /// the affected rows
        /// </summary>
        sealed class OwnTxBox
        {
            public DbTx Own;
            public long Total;

            /// <summary>
            /// The first row of each statement of the current block
            /// </summary>
            public readonly List<int> Starts = new(ProvenIdStatements + 1);

#if DEBUG
            /// <summary>
            /// Debug only: the progress
            /// </summary>
            public override String ToString() => String.Concat(Total.ToString(), " rows written", Own != null ? ", own transaction" : "");
#endif//DEBUG
        }

        /// <summary>
        /// Bind rows into a statement of the block, returns its estimated bytes
        /// </summary>
        long AddProven<T>(DbBatchList l, DbStatement st, ReadOnlySpan<T> rows)
        {
            // the session's value sets for chunk statements (not owned by the list: ClearProven gives them back)
            var v = RentChunkValues(st.Params.Count);
            l.Add(st, v, false, null);
            for (var i = 0; i < rows.Length; ++i)
            {
                var r = rows[i];
                DbRowWrites.Bind(st, ref r, v, i);
            }
            v.CheckComplete(st.Params.Count, st.Id);
            return st.Text.Length + v.EstimateBytes();
        }

        /// <summary>
        /// Every statement reported a first id and wrote all its rows, and the first id of the next statement is exactly its rows later
        /// </summary>
        static bool Proven(DbBatchList l, List<int> starts, int end)
        {
            var n = starts.Count;
            for (var i = 0; i < n; ++i)
            {
                var rows = (i + 1 < n ? starts[i + 1] : end) - starts[i];
                if (l.Ids[i] <= 0 || l.Affected[i] != rows || i + 1 < n && l.Ids[i + 1] - l.Ids[i] != rows)
                    return false;
            }
            return true;
        }

        void ClearProven(DbBatchList l)
        {
            var v = l.V;
            for (var i = 0; i < v.Count; ++i)
                if (v[i] != null)
                    ReturnChunkValues(v[i]);
            v.Clear();
            l.Clear();
        }

        /// <summary>
        /// End the own transaction or a savepoint of a proven insert
        /// </summary>
        async ValueTask EndProvenAsync(DbTx tx, bool commit, String file, int line, CancellationToken ct)
        {
            Exit();
            try
            {
                if (commit)
                    await CommitTxAsync(tx, file, line, ct);
                else
                    await RollbackTxAsync(tx, file, line, ct);
            }
            finally
            {
                ReturnOwnTx(tx);
                Enter(file, line);
            }
        }
    }
}
