using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Db.Testing;

namespace SysWeaver.Db
{
    // Single row reads (GetAsync / TryGetAsync / FirstOrDefaultAsync / TryFirstAsync / ScalarAsync / CountAsync / ExistsAsync, builder and
    // compiled forms) in ONE async frame that waits for the server: SingleAsync enters the session, builds the statement (an async helper that
    // completes synchronously once the table is adopted), executes it with a direct await of the connector and reads the row through a finish
    // helper (completes synchronously when the row is buffered, the usual case). With runtime async every frame that suspends costs a
    // continuation: before, the public method's core awaited OneAsync / IntoAsync / ScalarCoreAsync (and CountAsync / ExistsAsync / compiled
    // FirstOrDefault one more wrapper), two to three frames per read. The build and read steps are struct strategies (no allocation, no
    // virtual call: the generic arguments are value types).
    public sealed partial class DbSession
    {
        /// <summary>
        /// How SingleAsync gets its statement
        /// </summary>
        interface IDbSingleBuild
        {
            /// <summary>
            /// Usage errors before the session is entered (they go into the returned task)
            /// </summary>
            void Validate();

            ValueTask<DbBuilt> BuildAsync(DbSession s, CancellationToken ct);
        }

        /// <summary>
        /// How SingleAsync reads its result
        /// </summary>
        interface IDbSingleRead<TR>
        {
            /// <summary>
            /// Usage errors before the session is entered
            /// </summary>
            void Validate();

            /// <summary>
            /// Usage errors of the built statement before it is executed
            /// </summary>
            void Check(in DbBuilt b, String file, int line);

            DbFakeExpect Expect { get; }

            /// <summary>
            /// Read the result (closes it)
            /// </summary>
            ValueTask<TR> ReadAsync(DbSession s, DbResult res, in DbBuilt b, CancellationToken ct);
        }

        /// <summary>
        /// A select builder: table, query, where, mode, projection
        /// </summary>
        struct QueryBuild<T> : IDbSingleBuild
        {
            public DbTable<T> Table;
            public Action<IDbSelect<T>> Query;
            public Expression<Func<T, bool>> Where;
            public DbSelectMode Mode;
            public LambdaExpression Projection;

            public readonly void Validate()
            {
            }

            public readonly ValueTask<DbBuilt> BuildAsync(DbSession s, CancellationToken ct) => s.SelectStatementAsync(Table, Query, Where, Mode, Projection, 0, 0, ct);
        }

        /// <summary>
        /// By primary key (the cached key predicate of the row and key type)
        /// </summary>
        struct KeyBuild<T, TKey> : IDbSingleBuild
        {
            public DbTable<T> Table;
            public TKey Key;
            DbQuery<T, TKey> K;

            public void Validate() => K = DbKeyLambda<T, TKey>.Get();

            public readonly ValueTask<DbBuilt> BuildAsync(DbSession s, CancellationToken ct) => s.CompiledStatementAsync(K.Builder(s.TableOf(Table)), Key, DbSelectMode.First, null, ct);
        }

        /// <summary>
        /// A compiled query with its arguments
        /// </summary>
        struct CompiledBuild<T, TArgs> : IDbSingleBuild
        {
            public DbSelectBuilder<T> B;
            public TArgs Args;
            public DbSelectMode Mode;
            public LambdaExpression Projection;

            public readonly void Validate()
            {
            }

            public readonly ValueTask<DbBuilt> BuildAsync(DbSession s, CancellationToken ct) => s.CompiledStatementAsync(B, Args, Mode, Projection, ct);
        }

        /// <summary>
        /// The first row as a new instance (default = no row); rows of a Columns(...) select are marked partial
        /// </summary>
        readonly struct OneRead<T> : IDbSingleRead<T>
        {
            public void Validate()
            {
            }

            public void Check(in DbBuilt b, String file, int line)
            {
            }

            public DbFakeExpect Expect => DbFakeExpect.Rows;

            public ValueTask<T> ReadAsync(DbSession s, DbResult res, in DbBuilt b, CancellationToken ct) => s.FinishOneAsync<T>(res, b.St, b.Table.Bindings, b.Columns, ct);
        }

        /// <summary>
        /// The first row into an existing instance (false = no row, the instance is unchanged)
        /// </summary>
        readonly struct IntoRead<T> : IDbSingleRead<bool>
        {
            public readonly T Into;
            readonly bool Reusable;

            /// <param name="into">The instance</param>
            /// <param name="checkReusable">Check that the instance can be filled (not checked by the caller already)</param>
            public IntoRead(T into, bool checkReusable)
            {
                Into = into;
                Reusable = checkReusable;
            }

            public void Validate()
            {
                if (Reusable)
                    CheckReusable(Into);
            }

            public void Check(in DbBuilt b, String file, int line)
            {
                if (b.Columns)
                    throw new DbUsageException("Columns(...) can't be used when reading into an existing instance (all mapped columns are read, so the instance never mixes two rows): read a smaller type with table.As<T>()", DbUsageRule.ColumnsOnReusedInstance, DbCallers.Text(file, line));
            }

            public DbFakeExpect Expect => DbFakeExpect.Rows;

            public ValueTask<bool> ReadAsync(DbSession s, DbResult res, in DbBuilt b, CancellationToken ct) => s.FinishIntoAsync(res, b.St, Into, b.Table.Bindings, ct);
        }

        /// <summary>
        /// The first column of the first row: Count / Exists give default for no row / NULL, Scalar applies the NullScalar rule (ScalarResult)
        /// </summary>
        readonly struct ScalarRead<TV> : IDbSingleRead<TV>
        {
            readonly bool Strict;
            readonly bool JsonText;
            readonly IDbValueConverter Conv;

            public ScalarRead(bool strict, bool jsonText = false, IDbValueConverter conv = null)
            {
                Strict = strict;
                JsonText = jsonText;
                Conv = conv;
            }

            public void Validate()
            {
            }

            public void Check(in DbBuilt b, String file, int line)
            {
            }

            public DbFakeExpect Expect => DbFakeExpect.Scalar;

            public ValueTask<TV> ReadAsync(DbSession s, DbResult res, in DbBuilt b, CancellationToken ct) => s.FinishScalarValueAsync<TV>(res, b.St, Strict, ct, JsonText, Conv);
        }

        /// <summary>
        /// All rows (at most Max) into a list (Target, null = a new one)
        /// </summary>
        readonly struct ListRead<T>(List<T> target, int max) : IDbSingleRead<List<T>>
        {
            readonly List<T> Target = target;
            readonly int Max = max;

            public void Validate()
            {
            }

            public void Check(in DbBuilt b, String file, int line)
            {
            }

            public DbFakeExpect Expect => DbFakeExpect.Rows;

            public ValueTask<List<T>> ReadAsync(DbSession s, DbResult res, in DbBuilt b, CancellationToken ct) => s.FinishRowsAsync(res, b.St, Target ?? new List<T>(), Max, b.Columns, b.Table.Bindings, ct);
        }

        /// <summary>
        /// The rows of a projection
        /// </summary>
        readonly struct ProjectRead<TR>(LambdaExpression projection, int max) : IDbSingleRead<List<TR>>
        {
            readonly LambdaExpression Projection = projection;
            readonly int Max = max;

            public void Validate()
            {
            }

            public void Check(in DbBuilt b, String file, int line)
            {
            }

            public DbFakeExpect Expect => DbFakeExpect.Rows;

            public ValueTask<List<TR>> ReadAsync(DbSession s, DbResult res, in DbBuilt b, CancellationToken ct) => s.FinishProjectionAsync<TR>(res, b.St, Projection, Max, ct);
        }

        /// <summary>
        /// A read (single row, list, projection) in one async frame (see the file header)
        /// </summary>
        async ValueTask<TR> SingleAsync<TR, TBuild, TRead>(TBuild build, TRead read, String file, int line, CancellationToken ct)
            where TBuild : struct, IDbSingleBuild
            where TRead : struct, IDbSingleRead<TR>
        {
            build.Validate();
            read.Validate();
            Enter(file, line);
            try
            {
                var b = await build.BuildAsync(this, ct);
                try
                {
                    read.Check(b, file, line);
                    var cmd = StartReader(b.St, b.V, b.Timeout, file, line, ct, out var res, out var prepare);
                    if (cmd == null)
                        res = await ReaderAsync(b.St, b.V, b.Timeout, file, line, read.Expect, ct);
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
                    return await read.ReadAsync(this, res, b, ct);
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
        /// Read the first row of an open result as a new instance and close the result
        /// </summary>
        async ValueTask<T> FinishOneAsync<T>(DbResult res, DbStatement st, IReadOnlyList<DbColumnBinding> bindings, bool partial, CancellationToken ct)
        {
            try
            {
                var r = res.Reader;
                var mat = DbMaterializer<T>.Of(st, r, bindings, TheDb.Params.Converters);
                if (!await r.ReadAsync(ct))
                    return default;
                T row = default;
                mat.Read(r, ref row);
                if (partial && !typeof(T).IsValueType)
                    PartialRows.AddOrUpdate(row, PartialMarker);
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
        /// Read the first row of an open result into an instance and close the result
        /// </summary>
        async ValueTask<bool> FinishIntoAsync<T>(DbResult res, DbStatement st, T into, IReadOnlyList<DbColumnBinding> bindings, CancellationToken ct)
        {
            try
            {
                var r = res.Reader;
                var mat = DbMaterializer<T>.Of(st, r, bindings, TheDb.Params.Converters);
                if (!await r.ReadAsync(ct))
                    return false;
                var row = into;
                mat.Read(r, ref row);
                ++res.Rows;
                return true;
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
        /// The first column of the first row of an open result (Found = false: no row or NULL), closes the result
        /// </summary>
        async ValueTask<(bool Found, TV Value)> FinishScalarAsync<TV>(DbResult res, CancellationToken ct, bool jsonText = false, IDbValueConverter conv = null)
        {
            try
            {
                var r = res.Reader;
                if (!await r.ReadAsync(ct))
                    return (false, default);
                ++res.Rows;
                if (r.FieldCount == 0 || r.IsDBNull(0))
                    return (false, default);
                // a JSON path read as the document's text (DateTime / Guid text, sub documents)
                return (true, jsonText ? DbJsonPaths.ReadTextValue<TV>(r.GetString(0)) : DbPositional<TV>.Scalar(r, 0, conv));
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
        /// FinishScalarAsync as a value: strict = the ScalarAsync rule (no row / NULL throws NullScalar for a non nullable TV), else default
        /// </summary>
        async ValueTask<TV> FinishScalarValueAsync<TV>(DbResult res, DbStatement st, bool strict, CancellationToken ct, bool jsonText = false, IDbValueConverter conv = null)
        {
            var r = await FinishScalarAsync<TV>(res, ct, jsonText, conv);
            return strict ? ScalarResult(r, st) : r.Value;
        }
    }
}
