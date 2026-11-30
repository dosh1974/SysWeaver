using System;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// A bulk loader that can load rows into a temporary table of the session (staged writes)
    /// </summary>
    internal interface IDbStagedLoader
    {
        /// <summary>
        /// Load the insert columns of the rows, and their position (DbDialect.StageRow), into the stage table
        /// </summary>
        ValueTask StageAsync<T>(DbSession session, DbTable<T> table, ReadOnlyMemory<T> rows, String stage, CancellationToken ct);
    }

    // Staged writes: a multi row INSERT that returns identities, an insert ignore or an upsert of many rows, on a server where every parameter of a
    // statement is expensive (SQL Server: about 1.5 us of client CPU per parameter, statements of at most 2100): the rows go into a temporary
    // table with the native bulk loader, then ONE set based statement (the same text as the statement form, with the temporary table as its source)
    // writes a part of at most StagedPart rows. Measured: 10,000 rows of 6 columns with identities 142 -> 62 ms (client CPU -41 %), upsert of 10,000 rows 210 -> 65 ms (CPU -35 %).
    public sealed partial class DbSession
    {
        /// <summary>
        /// Rows per set based statement (SQL Server escalates to a table lock at 5000 locks per statement and index)
        /// </summary>
        const int StagedPart = 4000;

        bool CanStage<T>(DbTable<T> table, DbStatement st1, int rows, DbWriteKind kind, DbUpsertBuilder<T> ub, DbWriteOptions o, bool explicitId, out IDbStagedLoader loader)
        {
            loader = null;
            var min = TheDb.Dialect.StagedWriteRows;
            if (min <= 0 || rows < min || Fake != null || explicitId || o.Strategy != DbBulkStrategy.Auto || o.MaxBatchRows < min || table.PartitionSelectionId != 0)
                return false;
            // DDL on the temporary table isn't allowed under snapshot isolation
            if (TxModeOrNull == DbTxMode.Snapshot)
                return false;
            var plan = (DbRowPlan<T>)st1.Extra;
            switch (kind)
            {
                case DbWriteKind.Insert:
                    // (without identities the native loader writes the table itself)
                    if (plan.Identity == null || !o.ReturnIdentities)
                        return false;
                    break;
                case DbWriteKind.InsertIgnore:
                    if (plan.Identity != null)
                        return false;
                    break;
                case DbWriteKind.Upsert:
                    // the ids of an upsert belong to rows in no order; a Sub merge writes the negated value
                    if (plan.Identity != null || plan.Negates)
                        return false;
                    break;
                default:
                    return false;
            }
            var l = TheDb.Provider.GetBulkLoader();
            if (l == null || !l.CanLoad(table))
                return false;
            loader = l as IDbStagedLoader;
            return loader != null;
        }

        /// <summary>
        /// Write the rows through the stage table. Runs in the current transaction; outside one, several parts are ONE own transaction (box.Own: the
        /// caller commits or rolls it back). box.Total = the rows written.
        /// </summary>
        async ValueTask StagedWriteAsync<T>(IDbStagedLoader loader, DbTable<T> table, ReadOnlyMemory<T> rows, DbWriteKind kind, DbUpsertBuilder<T> ub, DbWriteOptions o, OwnTxBox box, String file, int line, CancellationToken ct)
        {
            var d = TheDb.Dialect;
            var head = rows.Span[0];
            var st = DbRowWrites.Statement(table, kind, ref head, default, ub, DbRowWrites.StagedRows);
            var plan = (DbRowPlan<T>)st.Extra;
            var part = Math.Min(StagedPart, o.MaxBatchRows);
            if (Tx == null && rows.Length > part)
                Tx = box.Own = OwnTx();
            await FlushAsync(file, line, ct);
            await StageTextAsync(table, d.StageCreate(table.Def, plan.StageColumns), file, line, ct);
            var ids = plan.Identity != null ? System.Buffers.ArrayPool<long>.Shared.Rent(Math.Min(part, rows.Length)) : null;
            var ok = false;
            var written = 0;
            try
            {
                for (var pos = 0; pos < rows.Length;)
                {
                    var n = Math.Min(part, rows.Length - pos);
                    var slice = rows.Slice(pos, n);
                    if (pos > 0)
                        await StageTextAsync(table, d.StageClear, file, line, ct);
                    try
                    {
                        await loader.StageAsync(this, table, slice, d.StageName, ct);
                    }
                    catch (Exception ex) when (Wrappable(ex))
                    {
                        throw LoadFailure(table, ex, file, line);
                    }
                    if (ids != null)
                    {
                        var res = await ReaderAsync(st, NoValues, null, file, line, Testing.DbFakeExpect.Rows, ct);
                        var got = (await FinishReturningAsync(res, ids, ct)).Affected;
                        if (got != n)
                            throw new InvalidOperationException(String.Concat("The staged insert into ", table.Ref.Quoted, " returned ", got.ToString(), " ids for ", n.ToString(), " rows"));
                        SetStagedIdentities(slice.Span, plan.Identity, ids);
                        written = pos + n;
                        box.Total += n;
                    }
                    else
                    {
                        var affected = await NonQueryAsync(st, NoValues, null, file, line, ct);
                        box.Total += kind == DbWriteKind.Upsert ? n : affected;
                    }
                    pos += n;
                    o.OnProgress?.Invoke(box.Total);
                }
                ok = true;
            }
            finally
            {
                if (ids != null)
                    System.Buffers.ArrayPool<long>.Shared.Return(ids);
                // nothing of a failed write stays: its rows have no ids (they would be explicit identities of the next attempt)
                if (!ok)
                    for (var i = 0; i < written; ++i)
                    {
                        var r = rows.Span[i];
                        SetIdentity(ref r, plan.Identity, 0);
                    }
                try
                {
                    await StageTextAsync(table, d.StageDrop, file, line, CancellationToken.None);
                }
                catch (Exception) when (!ok)
                {
                    // the write's own error is thrown; the next staged write drops the table first
                }
            }
        }

        /// <summary>
        /// The rows were inserted in input order (ORDER BY the position): the ids ascending are the ids of the rows
        /// </summary>
        static void SetStagedIdentities<T>(ReadOnlySpan<T> rows, DbMember identity, long[] ids)
        {
            Array.Sort(ids, 0, rows.Length);
            for (var i = 0; i < rows.Length; ++i)
            {
                var r = rows[i];
                SetIdentity(ref r, identity, ids[i]);
            }
        }

        async ValueTask StageTextAsync(DbTable table, String text, String file, int line, CancellationToken ct)
            => await NonQueryAsync(new DbStatement(text, DbStatementKind.Raw, Array.Empty<DbParamInfo>(), table.Ref, "Stage:" + table.Ref.Quoted, 0, null) { Dialect = TheDb.Dialect }, NoValues, null, file, line, ct);
    }
}
