using System;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace SysWeaver.Db
{
    /// <summary>
    /// Several writes sent in ONE round trip (MySqlBatch / NpgsqlBatch / SqlBatch), inside the current transaction (or one opened for the batch:
    /// BEGIN and COMMIT travel in the same round trip). For writes that don't depend on each other's results.
    /// <code>
    /// var result = await s.WriteBatchAsync(b =>
    /// {
    ///     b.Insert(orders, order);
    ///     b.UpdateWhere(stock, x => { x.Set(y => y.Count, y => y.Count - 1); x.Where(y => y.Id == itemId); });
    ///     b.Upsert(stats, stat);
    /// });
    /// log.Info($"stock rows updated: {result[1]}");   // affected rows per write, in order (already committed: report it, don't decide on it)
    /// </code>
    /// A failing write rolls back the whole batch (it's one transaction) and throws <see cref="DbStatementException"/> naming which write failed
    /// (the layer's own checks of each write, values and call rules, throw before anything is sent).
    /// Identities of inserted rows are written back (RETURNING / OUTPUT / last id per statement).
    /// For UNCONDITIONAL writes only: affected rows are known after the round trip, when the batch is already committed, so "only if the stock
    /// update hit a row" logic belongs in db.RunAsync (statements one by one), not in a batch.
    /// </summary>
    /// <remarks>
    /// Lifetime: an object that exists only inside the <c>WriteBatchAsync</c> callback (it is invoked synchronously, nothing awaits in it);
    /// never keep a reference to it. Nothing is sent while the callback runs: the writes are recorded, rendered and validated after it returned
    /// (all of them before anything is sent) and executed together. Thread safety: none. Relation: the batch methods mirror the session writes
    /// (<c>InsertAsync</c> ...) without the Async, and use the same builders (<see cref="IDbUpdate{T}"/>, <see cref="IDbUpsert{T}"/>).
    /// </remarks>
    public sealed class DbWriteBatch : IDbSqlContext
    {
        internal DbWriteBatch(DbSession s) => S = s;

        readonly DbSession S;

        /// <summary>
        /// The recorded writes, in order
        /// </summary>
        internal readonly List<DbBatchItem> Items = new();

        /// <inheritdoc/>
        public Database Db => S.TheDb;
        /// <inheritdoc/>
        public DbDialect Dialect => S.TheDb.Dialect;

        DbWriteBatch Add(DbBatchItem item)
        {
            Items.Add(item);
            return this;
        }

        /// <summary>
        /// Insert one row (an identity is written back to the row after the batch ran).
        /// </summary>
        public DbWriteBatch Insert<T>(DbTable<T> table, T row)
        {
            ArgumentNullException.ThrowIfNull(table);
            return Add(new DbRowItem<T>(table, row, DbWriteKind.Insert, default, null));
        }

        /// <summary>
        /// Insert many rows (one multi row statement / list parameters, identities written back like InsertManyAsync)
        /// </summary>
        /// <param name="table">The table</param>
        /// <param name="rows">The rows (all in ONE statement: keep rows * columns below the provider's parameter limit)</param>
        /// <param name="returnIdentities">True (the default) to write the generated identities back to the rows (the same as
        /// DbWriteOptions.ReturnIdentities). Without RETURNING and without contiguous ids (MySql innodb_autoinc_lock_mode 2) that needs one
        /// INSERT per row; false always renders ONE multi row INSERT and leaves the identity members of the rows as they are.</param>
        public DbWriteBatch InsertMany<T>(DbTable<T> table, IReadOnlyList<T> rows, bool returnIdentities = true)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(rows);
            if (rows.Count == 0)
                return this;
            var a = new T[rows.Count];
            for (var i = 0; i < a.Length; ++i)
                a[i] = rows[i];
            return Add(new DbManyItem<T>(table, a, returnIdentities));
        }

        /// <summary>
        /// Upsert one row (the conflict rule: IDbUpsert.OnConflict)
        /// </summary>
        public DbWriteBatch Upsert<T>(DbTable<T> table, T row, Action<IDbUpsert<T>> merge = null)
        {
            ArgumentNullException.ThrowIfNull(table);
            DbUpsertBuilder<T> ub = null;
            if (merge != null)
            {
                ub = new DbUpsertBuilder<T>();
                merge(ub);
            }
            return Add(new DbRowItem<T>(table, row, DbWriteKind.Upsert, default, ub));
        }

        /// <summary>
        /// Update one row by its primary key (all columns; a [DbVersion] member makes it a checked update that fails the batch on a conflict).
        /// </summary>
        public DbWriteBatch Update<T>(DbTable<T> table, T row)
        {
            ArgumentNullException.ThrowIfNull(table);
            return Add(new DbRowItem<T>(table, row, DbWriteKind.Update, default, null));
        }

        /// <summary>
        /// Update only the given columns of one row by its primary key.
        /// </summary>
        public DbWriteBatch Update<T, TCols>(DbTable<T> table, T row, Expression<Func<T, TCols>> columns)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(columns);
            return Add(new DbRowItem<T>(table, row, DbWriteKind.Update, table.Map.ResolveSet(columns), null));
        }

        /// <summary>
        /// A set based update (<see cref="IDbUpdate{T}"/>): atomic <c>Add</c>, <c>Set</c> with a Where. Affected rows = <see cref="DbBatchResult"/>.
        /// </summary>
        public DbWriteBatch UpdateWhere<T>(DbTable<T> table, Action<IDbUpdate<T>> update)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(update);
            return Add(new DbUpdateItem<T>(table, update));
        }

        /// <summary>
        /// Delete one row by its primary key.
        /// </summary>
        public DbWriteBatch Delete<T>(DbTable<T> table, T row)
        {
            ArgumentNullException.ThrowIfNull(table);
            return Add(new DbRowItem<T>(table, row, DbWriteKind.Delete, default, null));
        }

        /// <summary>
        /// Delete the rows matching a predicate.
        /// </summary>
        public DbWriteBatch Delete<T>(DbTable<T> table, Expression<Func<T, bool>> where)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(where);
            return Add(new DbDeleteItem<T>(table, where));
        }

        /// <summary>
        /// A raw SQL write (interpolation rules of <see cref="DbSqlHandler"/>: values are parameters, tables and columns are quoted).
        /// </summary>
        public DbWriteBatch Execute([System.Runtime.CompilerServices.InterpolatedStringHandlerArgument("")] DbSqlHandler sql)
        {
            var s = sql.ToStatement(DbStatementKind.Raw);
            if (S.TheDb.Params.ReadOnly)
            {
                s.Dispose();
                throw new DbStatementException("The Database is read only: raw SQL writes are rejected before anything is sent", null, DbErrorKind.ReadOnly, s.Statement.Id, null, s.Statement.Table, null);
            }
            return Add(new DbRawItem(s));
        }

        /// <summary>
        /// Release what the writes hold (pooled values of raw writes that were not executed)
        /// </summary>
        internal void Release() => Items.Clear();

#if DEBUG
        /// <summary>
        /// Debug only: the recorded writes
        /// </summary>
        public override String ToString() => String.Concat("Write batch: ", Items.Count.ToString(), " writes");
#endif//DEBUG
    }

    /// <summary>
    /// One recorded write of a batch: rendered, validated and bound when the batch runs (after its tables were adopted)
    /// </summary>
    internal abstract class DbBatchItem
    {
        /// <summary>
        /// The table to adopt before building (null = none)
        /// </summary>
        public DbTable Table;

        /// <summary>
        /// Values bound when recorded (raw writes), null = bind in Build
        /// </summary>
        public DbParamValues Values;

        public abstract DbStatement Build(DbParamValues v);

        public virtual void Done(long affected, long lastInsertId)
        {
        }

        /// <summary>
        /// True when Done checks the result (a [DbVersion] update): the batch is then committed only after the check
        /// </summary>
        public virtual bool Checks => false;

        /// <summary>
        /// Add the built statement to the round trip (one statement by default; a write may need several, ex: identity inserts without
        /// contiguous ids)
        /// </summary>
        public virtual void AddTo(DbBatchList l, DbStatement st, DbParamValues v) => l.Add(st, v, false);

        /// <summary>
        /// Take the results of this write's statements (from pos, advanced past them), returns the affected rows of the write
        /// </summary>
        public virtual long Complete(DbBatchList l, ref int pos)
        {
            var n = l.Affected[pos];
            Done(n, l.Ids[pos]);
            ++pos;
            return n;
        }
    }

    internal sealed class DbRowItem<T> : DbBatchItem
    {
        T Row;
        readonly DbWriteKind Kind;
        readonly DbColumnSet Columns;
        readonly DbUpsertBuilder<T> Ub;
        DbRowPlan<T> Plan;

        public DbRowItem(DbTable<T> table, T row, DbWriteKind kind, DbColumnSet columns, DbUpsertBuilder<T> ub)
        {
            Table = table;
            Row = row;
            Kind = kind;
            Columns = columns;
            Ub = ub;
        }

        public override DbStatement Build(DbParamValues v)
        {
            var t = (DbTable<T>)Table;
            var st = DbRowWrites.Statement(t, Kind, ref Row, Columns, Ub, 1);
            Plan = (DbRowPlan<T>)st.Extra;
            Plan.Validate(ref Row, t.Db.LogValues);
            DbRowWrites.Bind(st, ref Row, v, 0);
            return st;
        }

        public override bool Checks => Plan?.Version != null;

        /// <summary>
        /// A statement that RETURNS the generated identity (PostgreSql) reads it into a one element array
        /// </summary>
        public override void AddTo(DbBatchList l, DbStatement st, DbParamValues v)
            => l.Add(st, v, false, Plan?.Identity != null && Kind != DbWriteKind.Update && Kind != DbWriteKind.Delete && ((DbTable<T>)Table).Db.Dialect.IdentityStrategy == DbIdentityStrategy.Returning ? new long[1] : null);

        public override void Done(long affected, long lastInsertId)
        {
            if (Plan?.Identity != null && lastInsertId != 0 && Kind != DbWriteKind.Update && Kind != DbWriteKind.Delete)
                DbMemberOps<T>.SetLong(Plan.Identity)(ref Row, lastInsertId);
            if (Plan?.Version != null)
            {
                if (affected == 0)
                    throw new DbConcurrencyException(String.Concat("The row of ", Table.Ref.Quoted, " was changed or deleted by someone else since it was read (", Plan.Version.Name, " check failed)"));
                DbMemberOps<T>.Increment(Plan.Version)(ref Row);
            }
        }
    }

    internal sealed class DbManyItem<T> : DbBatchItem
    {
        readonly T[] Rows;
        /// <summary>
        /// Write the generated identities back to the rows
        /// </summary>
        readonly bool ReturnIds;
        DbRowPlan<T> Plan;
        bool PerRow;

        public DbManyItem(DbTable<T> table, T[] rows, bool returnIds = true)
        {
            Table = table;
            Rows = rows;
            ReturnIds = returnIds;
        }

        public override DbStatement Build(DbParamValues v)
        {
            var t = (DbTable<T>)Table;
            var caps = t.Db.Dialect.Caps;
            var st1 = DbRowWrites.Statement(t, DbWriteKind.Insert, ref Rows[0], default, null, 1);
            var p1 = (DbRowPlan<T>)st1.Extra;
            for (var i = 0; i < Rows.Length; ++i)
                p1.Validate(ref Rows[i], t.Db.LogValues);
            var n = Rows.Length;
            // identities without RETURNING / contiguous ids (MySql lock mode 2): one single row INSERT per row, the id of each (ExecuteAsync)
            PerRow = ReturnIds && n > 1 && p1.Identity != null && !caps.ListParameters && !caps.IdentityContiguous && t.Db.Dialect.IdentityStrategy == DbIdentityStrategy.LastInsertId;
            if (PerRow)
            {
                Plan = p1;
                DbRowWrites.Bind(st1, ref Rows[0], v, 0);
                return st1;
            }
            var st = n == 1 ? st1 : DbRowWrites.Statement(t, DbWriteKind.Insert, ref Rows[0], default, null, caps.ListParameters ? 2 : n);
            Plan = (DbRowPlan<T>)st.Extra;
            if (caps.ListParameters && n > 1)
                Plan.BindArrays(Rows, v);
            else
                for (var i = 0; i < n; ++i)
                    DbRowWrites.Bind(st, ref Rows[i], v, i);
            v.CheckComplete(st.Params.Count, st.Id);
            return st;
        }

        public override void AddTo(DbBatchList l, DbStatement st, DbParamValues v)
        {
            // RETURNING (PostgreSql): the ids of all rows in order
            l.Add(st, v, false, ReturnIds && !PerRow && Plan?.Identity != null && ((DbTable<T>)Table).Db.Dialect.IdentityStrategy == DbIdentityStrategy.Returning ? new long[Rows.Length] : null);
            if (!PerRow)
                return;
            for (var i = 1; i < Rows.Length; ++i)
            {
                var vi = DbParamValues.Rent();
                l.Add(st, vi, true);
                DbRowWrites.Bind(st, ref Rows[i], vi, 0);
            }
        }

        public override long Complete(DbBatchList l, ref int pos)
        {
            var ret = l.Ret[pos];
            if (ret != null)
            {
                var n = l.Affected[pos];
                var setId = DbMemberOps<T>.SetLong(Plan.Identity);
                for (var i = 0; i < Rows.Length && i < ret.Length; ++i)
                    if (ret[i] != 0)
                        setId(ref Rows[i], ret[i]);
                ++pos;
                return n;
            }
            if (!PerRow)
                return base.Complete(l, ref pos);
            var set = DbMemberOps<T>.SetLong(Plan.Identity);
            long total = 0;
            for (var i = 0; i < Rows.Length; ++i, ++pos)
            {
                total += l.Affected[pos];
                if (l.Ids[pos] != 0)
                    set(ref Rows[i], l.Ids[pos]);
            }
            return total;
        }

        public override void Done(long affected, long lastInsertId)
        {
            if (!ReturnIds || Plan?.Identity == null || lastInsertId == 0 || Rows.Length > 1 && !((DbTable<T>)Table).Db.Dialect.Caps.IdentityContiguous)
                return;
            var set = DbMemberOps<T>.SetLong(Plan.Identity);
            for (var i = 0; i < Rows.Length; ++i)
                set(ref Rows[i], lastInsertId + i);
        }
    }

    internal sealed class DbUpdateItem<T> : DbBatchItem
    {
        readonly Action<IDbUpdate<T>> Update;

        public DbUpdateItem(DbTable<T> table, Action<IDbUpdate<T>> update)
        {
            Table = table;
            Update = update;
        }

        public override DbStatement Build(DbParamValues v)
        {
            var b = DbBuilderPool<DbUpdateBuilder<T>>.Rent();
            try
            {
                b.Init(Table.Db, (DbTable<T>)Table);
                Update(b);
                return DbShapeBuilder.Update(b, v);
            }
            finally
            {
                b.Reset();
                DbBuilderPool<DbUpdateBuilder<T>>.Return(b);
            }
        }
    }

    internal sealed class DbDeleteItem<T> : DbBatchItem
    {
        readonly Expression<Func<T, bool>> Where;

        public DbDeleteItem(DbTable<T> table, Expression<Func<T, bool>> where)
        {
            Table = table;
            Where = where;
        }

        public override DbStatement Build(DbParamValues v)
        {
            var b = DbBuilderPool<DbDeleteBuilder<T>>.Rent();
            try
            {
                b.Init(Table.Db, (DbTable<T>)Table);
                b.Where(Where);
                return DbShapeBuilder.Delete(b, v);
            }
            finally
            {
                b.Reset();
                DbBuilderPool<DbDeleteBuilder<T>>.Return(b);
            }
        }
    }

    internal sealed class DbRawItem : DbBatchItem
    {
        readonly DbStatement St;

        public DbRawItem(DbSql sql)
        {
            St = sql.Statement;
            Values = sql.Values ?? DbParamValues.Rent();
        }

        public override DbStatement Build(DbParamValues v) => St;
    }

    /// <summary>
    /// Affected rows per write of a batch, in order
    /// </summary>
    public readonly struct DbBatchResult
    {
        readonly long[] Rows;

        internal DbBatchResult(long[] rows) => Rows = rows;

        /// <summary>
        /// Affected rows of the write at <paramref name="index"/> (the order the writes were added). UPDATE / DELETE count MATCHED rows on every provider.
        /// </summary>
        public long this[int index] => (Rows ?? Array.Empty<long>())[index];
        /// <summary>
        /// Number of writes in the batch.
        /// </summary>
        public int Count => Rows?.Length ?? 0;
        /// <summary>
        /// The sum of the affected rows of all writes.
        /// </summary>
        public long Total
        {
            get
            {
                long t = 0;
                if (Rows != null)
                    foreach (var r in Rows)
                        t += r;
                return t;
            }
        }

#if DEBUG
        /// <summary>
        /// Debug only: affected rows per write
        /// </summary>
        public override String ToString() => String.Concat(Count.ToString(), " writes: ", String.Join(", ", Rows ?? Array.Empty<long>()), " (total ", Total.ToString(), ")");
#endif//DEBUG
    }
}
