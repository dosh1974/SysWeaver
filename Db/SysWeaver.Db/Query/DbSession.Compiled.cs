using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    // Execution of compiled queries (DbQuery): the recorded builder of the table binding is resolved with the call's arguments in the
    // argument slot (DbArgSlot), then executed like the builder forms. Nothing is translated per call (the statement is cached by shape).
    public sealed partial class DbSession
    {
        /// <summary>
        /// The statement of a compiled select for these arguments (values bound into a rented DbParamValues)
        /// </summary>
        static DbStatement CompiledSelect<T, TArgs>(DbSelectBuilder<T> b, in TArgs args, DbSelectMode mode, LambdaExpression projection, DbTxMode txMode, DbParamValues v)
        {
            DbArgSlot<TArgs>.Value = args;
            try
            {
                return DbShapeBuilder.Select(b, mode, projection, txMode, v);
            }
            finally
            {
                DbArgSlot<TArgs>.Value = default;
            }
        }

        async ValueTask<DbBuilt> CompiledStatementAsync<T, TArgs>(DbSelectBuilder<T> b, TArgs args, DbSelectMode mode, LambdaExpression projection, CancellationToken ct)
        {
            await ReadyAsync(b.Table, ct);
            var v = DbParamValues.Rent();
            try
            {
                var st = CompiledSelect(b, args, mode, projection, RenderMode, v);
                return new DbBuilt { St = st, V = v, Timeout = b.Timeout, Table = b.Table, Columns = b.ColumnsSel != null };
            }
            catch
            {
                DbParamValues.Return(v);
                throw;
            }
        }

        internal ValueTask<List<T>> CompiledRowsAsync<T, TArgs>(DbSelectBuilder<T> b, TArgs args, DbSelectMode mode, int max, CancellationToken ct)
            => SingleAsync<List<T>, CompiledBuild<T, TArgs>, ListRead<T>>(new CompiledBuild<T, TArgs> { B = b, Args = args, Mode = mode }, new ListRead<T>(null, max), null, 0, ct);

        // the single row and list forms run in one async frame (SingleAsync, DbSession.Single.cs)

        internal ValueTask<bool> CompiledIntoAsync<T, TArgs>(DbSelectBuilder<T> b, TArgs args, T into, CancellationToken ct)
            => SingleAsync<bool, CompiledBuild<T, TArgs>, IntoRead<T>>(new CompiledBuild<T, TArgs> { B = b, Args = args, Mode = DbSelectMode.First }, new IntoRead<T>(into, true), null, 0, ct);

        internal ValueTask<T> CompiledFirstAsync<T, TArgs>(DbSelectBuilder<T> b, TArgs args, CancellationToken ct)
            => SingleAsync<T, CompiledBuild<T, TArgs>, OneRead<T>>(new CompiledBuild<T, TArgs> { B = b, Args = args, Mode = DbSelectMode.First }, default, null, 0, ct);

        /// <summary>
        /// Count / Exists (strict = false: no row / NULL gives default) or ScalarAsync (strict: the NullScalar rule)
        /// </summary>
        internal ValueTask<TV> CompiledScalarAsync<T, TArgs, TV>(DbSelectBuilder<T> b, TArgs args, DbSelectMode mode, LambdaExpression projection, bool strict, CancellationToken ct)
            => SingleAsync<TV, CompiledBuild<T, TArgs>, ScalarRead<TV>>(new CompiledBuild<T, TArgs> { B = b, Args = args, Mode = mode, Projection = projection }, new ScalarRead<TV>(strict), null, 0, ct);

        internal ValueTask<List<TResult>> CompiledProjectAsync<T, TArgs, TResult>(DbSelectBuilder<T> b, TArgs args, LambdaExpression projection, int max, CancellationToken ct)
            => SingleAsync<List<TResult>, CompiledBuild<T, TArgs>, ProjectRead<TResult>>(new CompiledBuild<T, TArgs> { B = b, Args = args, Mode = DbSelectMode.Project, Projection = projection }, new ProjectRead<TResult>(projection, max), null, 0, ct);

        internal async ValueTask<long> CompiledBufferAsync<T, TArgs>(DbSelectBuilder<T> b, TArgs args, DbRowBuffer<T> buffer, CancellationToken ct)
        {
            if (!typeof(T).IsValueType && DbTypeMap<T>.Instance.Create == null)
                throw new DbUsageException(String.Concat(typeof(T).Name, " is immutable: a DbRowBuffer reuses instances, read with SelectAsync instead"), DbUsageRule.ImmutableRow);
            Enter(null, 0);
            try
            {
                var q = await CompiledStatementAsync(b, args, DbSelectMode.Rows, null, ct);
                try
                {
                    if (q.Columns && !typeof(T).IsValueType)
                        throw new DbUsageException("Columns(...) can't be used when reading into reused instances (DbRowBuffer): read a smaller type with table.As<T>()", DbUsageRule.ColumnsOnReusedInstance);
                    var res = await ReaderAsync(q.St, q.V, q.Timeout, null, 0, Testing.DbFakeExpect.Rows, ct);
                    buffer.Begin();
                    try
                    {
                        var r = res.Reader;
                        var mat = DbMaterializer<T>.Of(q.St, r, q.Table.Bindings, TheDb.Params.Converters);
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
                    DbParamValues.Return(q.V);
                }
            }
            finally
            {
                Exit();
            }
        }

        internal async ValueTask<DbCursor<T>> CompiledCursorAsync<T, TArgs>(DbSelectBuilder<T> b, TArgs args, T into, CancellationToken ct)
        {
            if (into != null && !typeof(T).IsValueType)
                CheckReusable(into);
            Enter(null, 0);
            DbBuilt q = default;
            DbResult res = null;
            try
            {
                q = await CompiledStatementAsync(b, args, DbSelectMode.Rows, null, ct);
                res = await ReaderAsync(q.St, q.V, q.Timeout, null, 0, Testing.DbFakeExpect.Rows, ct);
                var mat = DbMaterializer<T>.Of(q.St, res.Reader, q.Table.Bindings, TheDb.Params.Converters);
                return new DbCursor<T>(this, res, mat, into, q.V);
            }
            catch
            {
                if (res != null)
                    await res.CloseAsync();
                if (q.V != null)
                    DbParamValues.Return(q.V);
                Exit();
                throw;
            }
        }

        internal async ValueTask<long> CompiledUpdateAsync<T, TArgs>(DbUpdateBuilder<T> b, TArgs args, CancellationToken ct)
        {
            Enter(null, 0);
            try
            {
                await ReadyAsync(b.Table, ct);
                var v = DbParamValues.Rent();
                try
                {
                    DbStatement st;
                    DbArgSlot<TArgs>.Value = args;
                    try
                    {
                        st = DbShapeBuilder.Update(b, v);
                    }
                    finally
                    {
                        DbArgSlot<TArgs>.Value = default;
                    }
                    var cmd = StartNonQuery(st, v, b.Timeout, null, 0, ct, out var prepare, out var start);
                    if (cmd == null)
                        return await NonQueryAsync(st, v, b.Timeout, null, 0, ct);
                    int n;
                    try
                    {
                        await prepare;
                        n = await cmd.ExecuteNonQueryAsync(ct);
                    }
                    catch (Exception ex)
                    {
                        var w = NonQueryFailed(st, v, null, 0, start, ex);
                        if (w != null)
                            throw w;
                        throw;
                    }
                    return NonQueryDone(st, v, null, 0, start, cmd, n);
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

        internal async ValueTask<long> CompiledDeleteAsync<T, TArgs>(DbDeleteBuilder<T> b, TArgs args, CancellationToken ct)
        {
            Enter(null, 0);
            try
            {
                await ReadyAsync(b.Table, ct);
                var v = DbParamValues.Rent();
                try
                {
                    DbStatement st;
                    DbArgSlot<TArgs>.Value = args;
                    try
                    {
                        st = DbShapeBuilder.Delete(b, v);
                    }
                    finally
                    {
                        DbArgSlot<TArgs>.Value = default;
                    }
                    var chunk = b.ChunkRows;
                    if (chunk <= 0)
                    {
                        var cmd = StartNonQuery(st, v, b.Timeout, null, 0, ct, out var prepare, out var start);
                        if (cmd == null)
                            return await NonQueryAsync(st, v, b.Timeout, null, 0, ct);
                        int rows;
                        try
                        {
                            await prepare;
                            rows = await cmd.ExecuteNonQueryAsync(ct);
                        }
                        catch (Exception ex)
                        {
                            var w = NonQueryFailed(st, v, null, 0, start, ex);
                            if (w != null)
                                throw w;
                            throw;
                        }
                        return NonQueryDone(st, v, null, 0, start, cmd, rows);
                    }
                    long total = 0;
                    for (; ; )
                    {
                        var n = await NonQueryAsync(st, v, b.Timeout, null, 0, ct);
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

        #region SQL without executing

        internal static DbSql CompiledSelectSql<T, TArgs>(DbSelectBuilder<T> b, TArgs args, DbSelectMode mode, LambdaExpression projection)
        {
            var v = DbParamValues.Rent();
            try
            {
                var st = CompiledSelect(b, args, mode, projection, DbTxMode.Default, v);
                return new DbSql(st, v) { TimeoutSeconds = b.Timeout, Declared = st.Version < 0, LogValues = b.Table.Db.LogValues };
            }
            catch
            {
                DbParamValues.Return(v);
                throw;
            }
        }

        internal static DbSql CompiledUpdateSql<T, TArgs>(DbUpdateBuilder<T> b, TArgs args)
        {
            var v = DbParamValues.Rent();
            try
            {
                DbStatement st;
                DbArgSlot<TArgs>.Value = args;
                try
                {
                    st = DbShapeBuilder.Update(b, v);
                }
                finally
                {
                    DbArgSlot<TArgs>.Value = default;
                }
                return new DbSql(st, v) { TimeoutSeconds = b.Timeout, Declared = st.Version < 0, LogValues = b.Table.Db.LogValues };
            }
            catch
            {
                DbParamValues.Return(v);
                throw;
            }
        }

        internal static DbSql CompiledDeleteSql<T, TArgs>(DbDeleteBuilder<T> b, TArgs args)
        {
            var v = DbParamValues.Rent();
            try
            {
                DbStatement st;
                DbArgSlot<TArgs>.Value = args;
                try
                {
                    st = DbShapeBuilder.Delete(b, v);
                }
                finally
                {
                    DbArgSlot<TArgs>.Value = default;
                }
                return new DbSql(st, v) { TimeoutSeconds = b.Timeout, Declared = st.Version < 0, LogValues = b.Table.Db.LogValues };
            }
            catch
            {
                DbParamValues.Return(v);
                throw;
            }
        }

        #endregion//SQL without executing
    }
}
