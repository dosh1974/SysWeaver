using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// Compiled queries: the expression is analyzed ONCE (static field), each execution only binds typed arguments.
    /// Per execution cost = a pooled command + typed parameters + the read, no expression trees, no hashing, no closures.
    ///
    /// Meant for hot reads: typed, with the speed of hand written SQL.
    ///
    /// Arguments are a value tuple (or any struct / class), referenced through the second lambda parameter.
    /// <code>
    /// static readonly DbQuery&lt;DbMemberBet, (long MemberId, long PoolId)&gt; BetsOfMember = DbQuery.Select&lt;DbMemberBet, (long MemberId, long PoolId)&gt;(x =>
    /// {
    ///     x.Where((y, a) => y.MemberId == a.MemberId &amp;&amp; y.PoolId == a.PoolId);
    ///     x.OrderByDesc(y => y.Id);
    ///     x.Limit(100);
    /// });
    ///
    /// var bets = await BetsOfMember.SelectAsync(s, Bets, (memberId, poolId));
    /// </code>
    /// The builder runs once, on first use per (Database, table) pair: thread safe, concurrent first callers wait on the same build.
    /// The built statement remembers the adoption version of the table's DbTableRef (DbTable.Version) it was built for and is rebuilt (replaced atomically) when adoption changes it.
    /// One static compiled query can serve many tables and several Database instances (MySql and PostgreSql at the same time).
    /// Conditional logic inside the builder is frozen at compile time (by design: compiled queries have a fixed shape).
    /// </summary>
    public static class DbQuery
    {
        /// <summary>
        /// Compile a select: the builder runs once per (Database, table), executions only bind the arguments
        /// </summary>
        public static DbQuery<T, TArgs> Select<T, TArgs>(Action<IDbSelect<T, TArgs>> query) => new DbQuery<T, TArgs>(query ?? throw new ArgumentNullException(nameof(query)));

        /// <summary>
        /// Compile a projecting select (only the columns the projection reads)
        /// </summary>
        public static DbQuery<T, TArgs, TResult> Project<T, TArgs, TResult>(Expression<Func<T, TResult>> select, Action<IDbSelect<T, TArgs>> query)
            => new DbQuery<T, TArgs, TResult>(select ?? throw new ArgumentNullException(nameof(select)), query);

        /// <summary>
        /// Compile a set based update
        /// </summary>
        public static DbUpdateQuery<T, TArgs> Update<T, TArgs>(Action<IDbUpdate<T, TArgs>> update) => new DbUpdateQuery<T, TArgs>(update ?? throw new ArgumentNullException(nameof(update)));

        /// <summary>
        /// Compile a delete
        /// </summary>
        public static DbDeleteQuery<T, TArgs> Delete<T, TArgs>(Action<IDbDelete<T, TArgs>> delete) => new DbDeleteQuery<T, TArgs>(delete ?? throw new ArgumentNullException(nameof(delete)));
    }

    /// <summary>
    /// Select builder for compiled queries: predicates get the argument as a second parameter.
    /// The non argument overloads of IDbSelect are inherited for constant parts.
    /// </summary>
    public interface IDbSelect<T, TArgs> : IDbSelect<T>
    {
        /// <summary>
        /// A predicate reading the arguments (AND:ed like every Where), argument reads become parameters
        /// </summary>
        IDbSelect<T, TArgs> Where(Expression<Func<T, TArgs, bool>> predicate);
        /// <summary>
        /// A row limit taken from the arguments (a parameter)
        /// </summary>
        IDbSelect<T, TArgs> Limit(Expression<Func<TArgs, int>> rows);
        /// <summary>
        /// An offset taken from the arguments (a parameter)
        /// </summary>
        IDbSelect<T, TArgs> Skip(Expression<Func<TArgs, long>> rows);
        /// <summary>
        /// Order ascending by an expression reading the arguments (ex: a [DbFunction] rank of a search text: its values are computed per
        /// execution, the statement is reused)
        /// </summary>
        IDbSelect<T, TArgs> OrderBy<TKey>(Expression<Func<T, TArgs, TKey>> key);
        /// <summary>
        /// Order descending by an expression reading the arguments
        /// </summary>
        IDbSelect<T, TArgs> OrderByDesc<TKey>(Expression<Func<T, TArgs, TKey>> key);
        /// <summary>
        /// A further ascending sort key reading the arguments
        /// </summary>
        IDbSelect<T, TArgs> ThenBy<TKey>(Expression<Func<T, TArgs, TKey>> key);
        /// <summary>
        /// A further descending sort key reading the arguments
        /// </summary>
        IDbSelect<T, TArgs> ThenByDesc<TKey>(Expression<Func<T, TArgs, TKey>> key);
    }

    /// <summary>
    /// Update builder for compiled queries: predicates and values get the argument as a second parameter
    /// </summary>
    public interface IDbUpdate<T, TArgs> : IDbUpdate<T>
    {
        /// <summary>
        /// A predicate reading the arguments (AND:ed)
        /// </summary>
        IDbUpdate<T, TArgs> Where(Expression<Func<T, TArgs, bool>> predicate);
        /// <summary>
        /// Set a column to a value computed from the old row and the arguments
        /// </summary>
        IDbUpdate<T, TArgs> Set<TValue>(Expression<Func<T, TValue>> member, Expression<Func<T, TArgs, TValue>> value);
    }

    /// <summary>
    /// Delete builder for compiled queries: predicates get the argument as a second parameter
    /// </summary>
    public interface IDbDelete<T, TArgs> : IDbDelete<T>
    {
        /// <summary>
        /// A predicate reading the arguments (AND:ed)
        /// </summary>
        IDbDelete<T, TArgs> Where(Expression<Func<T, TArgs, bool>> predicate);
    }

    #region Implementation

    /// <summary>
    /// The argument of a compiled query execution: reads of the argument parameter are rewritten to this thread static field, so they are
    /// ordinary row free values for the translator (holes compiled once per shape). The value is set right before the statement is resolved
    /// and cleared after it (synchronously, on the executing thread), so concurrent executions never see each other's arguments.
    /// </summary>
    internal static class DbArgSlot<TArgs>
    {
        [ThreadStatic]
        public static TArgs Value;

        static readonly Expression Read = Expression.Field(null, typeof(DbArgSlot<TArgs>).GetField(nameof(Value)));

        sealed class Replacer : ExpressionVisitor
        {
            public ParameterExpression P;

            protected override Expression VisitParameter(ParameterExpression node) => node == P ? Read : node;
        }

        /// <summary>
        /// The lambda without its LAST parameter (the arguments), reads of it replaced by the slot
        /// </summary>
        public static Expression<TDelegate> Bind<TDelegate>(LambdaExpression l)
        {
            ArgumentNullException.ThrowIfNull(l);
            var ps = l.Parameters;
            var a = ps[ps.Count - 1];
            var body = new Replacer { P = a }.Visit(l.Body);
            var keep = new ParameterExpression[ps.Count - 1];
            for (var i = 0; i < keep.Length; ++i)
                keep[i] = ps[i];
            return Expression.Lambda<TDelegate>(body, keep);
        }
    }

    /// <summary>
    /// The recorded builder of a compiled select (one per table binding, never reset: read concurrently by executions)
    /// </summary>
    internal sealed class DbCompiledSelect<T, TArgs> : DbSelectBuilder<T>, IDbSelect<T, TArgs>
    {
        public IDbSelect<T, TArgs> Where(Expression<Func<T, TArgs, bool>> predicate)
        {
            AddWhere(DbArgSlot<TArgs>.Bind<Func<T, bool>>(predicate), false);
            return this;
        }

        public IDbSelect<T, TArgs> Limit(Expression<Func<TArgs, int>> rows)
        {
            LimitSlot = -1;
            LimitArg = DbArgSlot<TArgs>.Bind<Func<int>>(rows);
            return this;
        }

        public IDbSelect<T, TArgs> Skip(Expression<Func<TArgs, long>> rows)
        {
            SkipSlot = -1;
            SkipArg = DbArgSlot<TArgs>.Bind<Func<long>>(rows);
            return this;
        }

        public IDbSelect<T, TArgs> OrderBy<TKey>(Expression<Func<T, TArgs, TKey>> key)
        {
            OrderBy(DbArgSlot<TArgs>.Bind<Func<T, TKey>>(key));
            return this;
        }

        public IDbSelect<T, TArgs> OrderByDesc<TKey>(Expression<Func<T, TArgs, TKey>> key)
        {
            OrderByDesc(DbArgSlot<TArgs>.Bind<Func<T, TKey>>(key));
            return this;
        }

        public IDbSelect<T, TArgs> ThenBy<TKey>(Expression<Func<T, TArgs, TKey>> key) => OrderBy(key);

        public IDbSelect<T, TArgs> ThenByDesc<TKey>(Expression<Func<T, TArgs, TKey>> key) => OrderByDesc(key);
    }

    /// <summary>
    /// The recorded builder of a compiled update
    /// </summary>
    internal sealed class DbCompiledUpdate<T, TArgs> : DbUpdateBuilder<T>, IDbUpdate<T, TArgs>
    {
        public IDbUpdate<T, TArgs> Where(Expression<Func<T, TArgs, bool>> predicate)
        {
            AddWhere(DbArgSlot<TArgs>.Bind<Func<T, bool>>(predicate), false);
            return this;
        }

        public IDbUpdate<T, TArgs> Set<TValue>(Expression<Func<T, TValue>> member, Expression<Func<T, TArgs, TValue>> value)
        {
            ArgumentNullException.ThrowIfNull(member);
            Sets.Add((member, 1, -1, DbArgSlot<TArgs>.Bind<Func<T, TValue>>(value)));
            return this;
        }
    }

    /// <summary>
    /// The recorded builder of a compiled delete
    /// </summary>
    internal sealed class DbCompiledDelete<T, TArgs> : DbDeleteBuilder<T>, IDbDelete<T, TArgs>
    {
        public IDbDelete<T, TArgs> Where(Expression<Func<T, TArgs, bool>> predicate)
        {
            AddWhere(DbArgSlot<TArgs>.Bind<Func<T, bool>>(predicate), false);
            return this;
        }
    }

    /// <summary>
    /// The builders of a compiled query per table binding: built once (under a lock), the last one used is found with one reference compare
    /// </summary>
    internal abstract class DbCompiledCache<T, TB> where TB : DbBuilderBase<T>
    {
        sealed class Entry
        {
            public DbTable<T> Table;
            public TB Builder;
        }

        Entry Last;
        readonly ConditionalWeakTable<DbTable<T>, Entry> All = new();
        readonly Object Lock = new();

        /// <summary>
        /// A new builder, initialized for the table, with the recorded calls applied
        /// </summary>
        protected abstract TB Build(DbTable<T> table);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TB Get(DbTable<T> table)
        {
            ArgumentNullException.ThrowIfNull(table);
            var l = Last;
            if (l != null && ReferenceEquals(l.Table, table))
                return l.Builder;
            return GetSlow(table);
        }

        TB GetSlow(DbTable<T> table)
        {
            // a table seen before: no lock, no allocation (the entry is kept: reads that alternate between tables, ex: the read by key of a
            // DbTableSet's tables)
            if (All.TryGetValue(table, out var e))
            {
                Last = e;
                return e.Builder;
            }
            lock (Lock)
            {
                if (!All.TryGetValue(table, out e))
                {
                    var b = Build(table);
                    b.Shared = true;
                    e = new Entry { Table = table, Builder = b };
                    All.AddOrUpdate(table, e);
                }
                Last = e;
                return e.Builder;
            }
        }
    }

    #endregion//Implementation

    /// <summary>
    /// A compiled select returning rows of T (create with DbQuery.Select, keep in a static readonly field)
    /// </summary>
    public sealed class DbQuery<T, TArgs>
    {
        internal DbQuery(Action<IDbSelect<T, TArgs>> query)
        {
            Builders = new Cache { Query = query };
        }

        sealed class Cache : DbCompiledCache<T, DbCompiledSelect<T, TArgs>>
        {
            public Action<IDbSelect<T, TArgs>> Query;

            protected override DbCompiledSelect<T, TArgs> Build(DbTable<T> table)
            {
                var b = new DbCompiledSelect<T, TArgs>();
                b.Init(table.Db, table);
                Query(b);
                return b;
            }
        }

        readonly Cache Builders;

        internal DbSelectBuilder<T> Builder(DbTable<T> table) => Builders.Get(table);

        /// <summary>
        /// Run the query, all matching rows
        /// </summary>
        public ValueTask<List<T>> SelectAsync(DbSession s, DbTable<T> table, TArgs args, CancellationToken ct = default)
            => (s ?? throw new ArgumentNullException(nameof(s))).CompiledRowsAsync(Builder(table), args, DbSelectMode.Rows, int.MaxValue, ct);
        /// <summary>
        /// The first matching row, or null
        /// </summary>
        public ValueTask<T> FirstOrDefaultAsync(DbSession s, DbTable<T> table, TArgs args, CancellationToken ct = default)
            => (s ?? throw new ArgumentNullException(nameof(s))).CompiledFirstAsync(Builder(table), args, ct);
        /// <summary>
        /// Stream the matching rows (nothing buffered, the session is busy until the stream ends)
        /// </summary>
        public IAsyncEnumerable<T> StreamAsync(DbSession s, DbTable<T> table, TArgs args, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(s);
            return StreamCore(s, Builder(table), args, ct);
        }

        static async IAsyncEnumerable<T> StreamCore(DbSession s, DbSelectBuilder<T> b, TArgs args, [EnumeratorCancellation] CancellationToken ct)
        {
            await using var c = await s.CompiledCursorAsync(b, args, default, ct);
            while (await c.ReadAsync(ct))
            {
                var row = c.Row;
                c.ResetRow();
                yield return row;
            }
        }

        /// <summary>
        /// Count the matching rows
        /// </summary>
        public ValueTask<long> CountAsync(DbSession s, DbTable<T> table, TArgs args, CancellationToken ct = default)
            => (s ?? throw new ArgumentNullException(nameof(s))).CompiledScalarAsync<T, TArgs, long>(Builder(table), args, DbSelectMode.Count, null, false, ct);
        /// <summary>
        /// True if any row matches
        /// </summary>
        public ValueTask<bool> ExistsAsync(DbSession s, DbTable<T> table, TArgs args, CancellationToken ct = default)
            => (s ?? throw new ArgumentNullException(nameof(s))).CompiledScalarAsync<T, TArgs, bool>(Builder(table), args, DbSelectMode.Exists, null, false, ct);
        /// <summary>
        /// One value of the first matching row (same NULL rule as DbSession.ScalarAsync)
        /// </summary>
        public ValueTask<TValue> ScalarAsync<TValue>(DbSession s, DbTable<T> table, System.Linq.Expressions.Expression<Func<T, TValue>> select, TArgs args, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(select);
            return s.CompiledScalarAsync<T, TArgs, TValue>(Builder(table), args, DbSelectMode.Scalar, select, true, ct);
        }

        // The zero allocation forms: with a struct TArgs nothing is allocated per call (no closure, no expression tree, no hashing).
        /// <summary>
        /// Read the matching rows into a reused buffer, returns the rows read
        /// </summary>
        public ValueTask<long> SelectIntoAsync(DbSession s, DbTable<T> table, DbRowBuffer<T> buffer, TArgs args, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(buffer);
            return s.CompiledBufferAsync(Builder(table), args, buffer, ct);
        }
        /// <summary>
        /// Read the first matching row into an existing instance, false if none
        /// </summary>
        public ValueTask<bool> TryFirstAsync(DbSession s, DbTable<T> table, T into, TArgs args, CancellationToken ct = default)
            => (s ?? throw new ArgumentNullException(nameof(s))).CompiledIntoAsync(Builder(table), args, into, ct);
        /// <summary>
        /// A forward only cursor over the matching rows (optionally reading into one reused instance)
        /// </summary>
        public ValueTask<DbCursor<T>> CursorAsync(DbSession s, DbTable<T> table, TArgs args, T into = default, CancellationToken ct = default)
            => (s ?? throw new ArgumentNullException(nameof(s))).CompiledCursorAsync(Builder(table), args, into, ct);

        /// <summary>
        /// The SQL for a table and arguments without executing (debugging / tests). Returns a DbSql like every ToSelectSql (dispose it, see
        /// DbTable.ToSelectSql): Text, ToDebugString() (values per DbParams.LogValues), Values.
        /// </summary>
        public DbSql ToSelectSql(DbTable<T> table, TArgs args) => DbSession.CompiledSelectSql(Builder(table), args, DbSelectMode.Rows, null);

#if DEBUG
        /// <summary>
        /// Debug only: the compiled query's row and argument types
        /// </summary>
        public override String ToString() => String.Concat("Compiled select of ", typeof(T).Name, " (", typeof(TArgs).Name, ")");
#endif//DEBUG
    }

    /// <summary>
    /// A compiled projecting select returning TResult (create with DbQuery.Project)
    /// </summary>
    public sealed class DbQuery<T, TArgs, TResult>
    {
        internal DbQuery(Expression<Func<T, TResult>> select, Action<IDbSelect<T, TArgs>> query)
        {
            Select = select;
            Builders = new Cache { Query = query };
        }

        readonly Expression<Func<T, TResult>> Select;

        sealed class Cache : DbCompiledCache<T, DbCompiledSelect<T, TArgs>>
        {
            public Action<IDbSelect<T, TArgs>> Query;

            protected override DbCompiledSelect<T, TArgs> Build(DbTable<T> table)
            {
                var b = new DbCompiledSelect<T, TArgs>();
                b.Init(table.Db, table);
                Query?.Invoke(b);
                return b;
            }
        }

        readonly Cache Builders;

        /// <summary>
        /// Run the query, all projected results
        /// </summary>
        public ValueTask<List<TResult>> SelectAsync(DbSession s, DbTable<T> table, TArgs args, CancellationToken ct = default)
            => (s ?? throw new ArgumentNullException(nameof(s))).CompiledProjectAsync<T, TArgs, TResult>(Builders.Get(table), args, Select, int.MaxValue, ct);
        /// <summary>
        /// The first projected result, or default
        /// </summary>
        public async ValueTask<TResult> FirstOrDefaultAsync(DbSession s, DbTable<T> table, TArgs args, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(s);
            var l = await s.CompiledProjectAsync<T, TArgs, TResult>(Builders.Get(table), args, Select, 1, ct);
            return l.Count == 0 ? default : l[0];
        }

        /// <summary>
        /// The SQL for a table and arguments without executing (debugging / tests), a DbSql like every ToSelectSql
        /// </summary>
        public DbSql ToSelectSql(DbTable<T> table, TArgs args) => DbSession.CompiledSelectSql(Builders.Get(table), args, DbSelectMode.Project, Select);

#if DEBUG
        /// <summary>
        /// Debug only: the compiled query's row, argument and result types
        /// </summary>
        public override String ToString() => String.Concat("Compiled projection of ", typeof(T).Name, " (", typeof(TArgs).Name, ") to ", typeof(TResult).Name);
#endif//DEBUG
    }

    /// <summary>
    /// A compiled set based update (create with DbQuery.Update)
    /// </summary>
    public sealed class DbUpdateQuery<T, TArgs>
    {
        internal DbUpdateQuery(Action<IDbUpdate<T, TArgs>> update)
        {
            Builders = new Cache { Query = update };
        }

        sealed class Cache : DbCompiledCache<T, DbCompiledUpdate<T, TArgs>>
        {
            public Action<IDbUpdate<T, TArgs>> Query;

            protected override DbCompiledUpdate<T, TArgs> Build(DbTable<T> table)
            {
                var b = new DbCompiledUpdate<T, TArgs>();
                b.Init(table.Db, table);
                Query(b);
                return b;
            }
        }

        readonly Cache Builders;

        /// <summary>
        /// Run the update, returns the rows matched
        /// </summary>
        public ValueTask<long> ExecuteAsync(DbSession s, DbTable<T> table, TArgs args, CancellationToken ct = default)
            => (s ?? throw new ArgumentNullException(nameof(s))).CompiledUpdateAsync(Builders.Get(table), args, ct);

        /// <summary>
        /// The SQL for a table and arguments without executing (debugging / tests), see DbTable.ToSelectSql for the DbSql rules
        /// </summary>
        public DbSql ToUpdateSql(DbTable<T> table, TArgs args) => DbSession.CompiledUpdateSql(Builders.Get(table), args);

#if DEBUG
        /// <summary>
        /// Debug only: the compiled update's row and argument types
        /// </summary>
        public override String ToString() => String.Concat("Compiled update of ", typeof(T).Name, " (", typeof(TArgs).Name, ")");
#endif//DEBUG
    }

    /// <summary>
    /// A compiled delete (create with DbQuery.Delete)
    /// </summary>
    public sealed class DbDeleteQuery<T, TArgs>
    {
        internal DbDeleteQuery(Action<IDbDelete<T, TArgs>> delete)
        {
            Builders = new Cache { Query = delete };
        }

        sealed class Cache : DbCompiledCache<T, DbCompiledDelete<T, TArgs>>
        {
            public Action<IDbDelete<T, TArgs>> Query;

            protected override DbCompiledDelete<T, TArgs> Build(DbTable<T> table)
            {
                var b = new DbCompiledDelete<T, TArgs>();
                b.Init(table.Db, table);
                Query(b);
                return b;
            }
        }

        readonly Cache Builders;

        /// <summary>
        /// Run the delete, returns the rows deleted
        /// </summary>
        public ValueTask<long> ExecuteAsync(DbSession s, DbTable<T> table, TArgs args, CancellationToken ct = default)
            => (s ?? throw new ArgumentNullException(nameof(s))).CompiledDeleteAsync(Builders.Get(table), args, ct);

        /// <summary>
        /// The SQL for a table and arguments without executing (debugging / tests), see DbTable.ToSelectSql for the DbSql rules
        /// </summary>
        public DbSql ToDeleteSql(DbTable<T> table, TArgs args) => DbSession.CompiledDeleteSql(Builders.Get(table), args);

#if DEBUG
        /// <summary>
        /// Debug only: the compiled delete's row and argument types
        /// </summary>
        public override String ToString() => String.Concat("Compiled delete of ", typeof(T).Name, " (", typeof(TArgs).Name, ")");
#endif//DEBUG
    }
}
