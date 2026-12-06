using System;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

// The explicit builder style (no LINQ):
//
//   await s.SelectAsync<DbChatMessage>(x =>
//   {
//       x.From(table);
//       x.Where(y => y.Id > minId);
//       x.OrderByDesc(y => y.Id);
//       x.Limit(50);
//   });
//
// How it executes (and why it's cheap):
// 1. The builder is a pooled object (one per session, reset per use), the Action is invoked synchronously.
//    Every call records an op (kind + expression) into a small array, nothing is translated yet.
// 2. The op list is hashed structurally: op kinds + expression node types + members + constant *positions*
//    (not values). Captured values (closure fields, locals, parameters) are "holes".
//    Collection holes (ids.Contains(y.Id)) are part of the shape by BUCKETED count: MySql IN lists are padded to 1, 2, 4, 8 ... values
//    (repeating the last value), so 1000 different list sizes give ~10 statements, PostgreSql uses one array parameter (= ANY($1)).
//    Method calls on captured values (DateTime.UtcNow.AddDays(-30), user.GetId()) are evaluated client side by the extractor, which is
//    compiled ONCE per shape (not per call).
//    The hash walk is allocation free (a struct visitor over the expression tree).
// 3. Hash + table + provider -> DbStatement cache lookup. On a hit the SQL text and a "value extractor plan" exist already:
//    the plan reads each hole directly from the closure object with a compiled, typed accessor (no Compile().DynamicInvoke() per value,
//    which would be the biggest per query cost).
// 4. On a miss: translate (DbExpressionTranslator), build SQL with DbSqlWriter, compile the extractor plan, cache.
//
// What remains per call: the expression tree the C# compiler builds at the call site (~0.3-2 KB depending on the lambda) and the
// closure. For hot paths that's avoided completely with compiled queries (DbQuery.Compile, see DbCompiledQuery.cs).
//
// Conditional building works naturally (different shapes => different cached statements):
//   x.Where(y => y.Type == type);
//   if (tag != null) x.Where(y => y.Token.StartsWith(tag));

namespace SysWeaver.Db
{
    /// <summary>
    /// The filter part, shared by select / update / delete builders.
    /// </summary>
    /// <remarks>
    /// The builders (<see cref="IDbSelect{T}"/>, <see cref="IDbUpdate{T}"/>, <see cref="IDbDelete{T}"/>) are the explicit builder style:
    /// a lambda <c>x => { x.Where(...); x.OrderBy(...); }</c> that the session invokes SYNCHRONOUSLY.
    /// Lifetime: the builder object is pooled per session and valid only inside that lambda: never store it, return it, await inside the lambda
    /// or use it from another thread. Every call only RECORDS an operation; nothing is translated or sent until the session method runs.
    /// Thread safety: none (one lambda, one thread). Calls may be conditional (<c>if (tag != null) x.Where(...)</c>): each distinct shape is its
    /// own cached statement. Every method returns the builder itself so calls can be chained, statements are the usual style.
    /// Relation: the session methods (<c>SelectAsync</c>, <c>UpdateWhereAsync</c>, <c>DeleteAsync</c>) create it, the compiled forms
    /// (<c>IDbSelect{T, TArgs}</c> in <c>DbQuery</c>) derive from it, and <see cref="IDbSqlContext"/> makes raw SQL holes available inside Where.
    /// </remarks>
    /// <typeparam name="T">The row type</typeparam>
    /// <typeparam name="TSelf">The concrete builder interface (so chained calls keep the builder type)</typeparam>
    public interface IDbWhere<T, TSelf> : IDbSqlContext where TSelf : IDbWhere<T, TSelf>
    {
        /// <summary>
        /// Set the table (name or bound table). If not called the table passed to the operation (or the default table of T) is used.
        /// A string is resolved through Database.Table&lt;T&gt;(name) (a dictionary lookup). Bindings made through From(string) live in a bounded LRU,
        /// so user named tables (chat rooms) can't grow it forever, prefer a DbTableSet for those.
        /// </summary>
        TSelf From(String table);
        /// <summary>
        /// Use this bound table (the typed, cached form: no name lookup). Same as passing the table to the session method.
        /// </summary>
        TSelf From(DbTable<T> table);

        /// <summary>
        /// Add a predicate, multiple calls are AND:ed (stacked Where is used a lot, often under if / switch).
        /// Supported in predicates:
        ///   == != &lt; &lt;= &gt; &gt;= on all mapped types (constant on either side), == null / != null -> IS [NOT] NULL
        ///   &amp;&amp; || ! , bare bool members (x => x.Enabled, x => !x.Deleted)
        ///   captured values: locals, parameters, fields, member chains (t.Ip), consts, a ?? b, method calls on captured values (evaluated client side ONCE per execution)
        ///   collection.Contains(x.Col) for any IReadOnlyCollection / array / span -> IN (...) or = ANY(@p) (empty collection -> FALSE, not "IN (NULL)")
        ///   x.Str.StartsWith(v) / EndsWith(v) / Contains(v) -> LIKE with escaping (no upper(), case sensitivity is the column collation)
        ///   arithmetic and bitwise operators (x.TimeSlice &amp; mask), string.IsNullOrEmpty(x.Str)
        ///   DateTime members (x.Time.Year, .Month, .Date ...) via dialect functions
        ///   Sql.* marker functions (Sql.In, Sql.Like, Sql.Between, Sql.Match (full text), Sql.Raw)
        ///   members of base classes / interfaces (through views)
        /// Anything else throws <see cref="DbTranslationException"/> with the expression text and the unsupported node.
        /// </summary>
        TSelf Where(Expression<Func<T, bool>> predicate);

        /// <summary>
        /// (everything so far) OR (predicate)
        /// </summary>
        TSelf Or(Expression<Func<T, bool>> predicate);

        /// <summary>
        /// Raw predicate with interpolation rules (values become parameters), AND:ed.
        /// x.Where($"MATCH({t.Col(y => y.Text)}) AGAINST ({q} IN BOOLEAN MODE)")
        /// </summary>
        TSelf Where([InterpolatedStringHandlerArgument("")] DbSqlHandler sql);

        /// <summary>
        /// Raw predicate with one variant per provider (see DbProviderSql)
        /// </summary>
        TSelf Where(Action<DbProviderSql> variants);

        /// <summary>
        /// Restrict to partitions (MySql PARTITION (...), PostgreSql child tables)
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no partitioning")]
        TSelf Partition(params String[] partitions);

        /// <summary>
        /// Command timeout for this statement (seconds). Server enforced where the server supports it (MySql: MAX_EXECUTION_TIME hint on SELECT,
        /// PostgreSql: SET LOCAL statement_timeout in a transaction), plus the client side command timeout.
        /// </summary>
        TSelf TimeoutSeconds(int seconds);

        /// <summary>
        /// A provider specific hint / option, rendered only for that provider and shown in ToSql, ex:
        /// x.Hint("MySql", "INDEX(ix_TimeSlice)") -> SELECT ... FROM t FORCE INDEX (ix_TimeSlice), x.Hint("PostgreSql", "SET LOCAL enable_seqscan = off")
        /// </summary>
        TSelf Hint(String provider, String hint, DbHintPlacement placement = DbHintPlacement.Query);
    }


    /// <summary>
    /// Select builder.
    /// </summary>
    /// <remarks>
    /// Used by <c>SelectAsync</c>, <c>FirstOrDefaultAsync</c>, <c>PageAsync</c>, <c>CursorAsync</c>, <c>StreamAsync</c>, <c>ForEachAsync</c>,
    /// <c>CountAsync</c>, <c>ExistsAsync</c> and <c>ProjectAsync</c> (the select list of a projection comes from the method, the builder adds the
    /// filter / order / paging). Lifetime and thread safety: see <see cref="IDbWhere{T, TSelf}"/>. Order and paging rules: <c>Skip</c> / <c>Page</c>
    /// need an <c>OrderBy</c> (except for Exists / Count where order can't matter); paging appends the primary key to the ORDER BY so pages are stable.
    /// </remarks>
    public interface IDbSelect<T> : IDbWhere<T, IDbSelect<T>>
    {
        /// <summary>
        /// Order ascending by a member or expression. The first ordering call; use <see cref="ThenBy{TKey}"/> for further keys.
        /// NULLs sort first ascending on MySql, MariaDB, SQL Server and SQLite, last on PostgreSql (07_Portability.md).
        /// </summary>
        IDbSelect<T> OrderBy<TKey>(Expression<Func<T, TKey>> key);
        /// <summary>
        /// Order descending by a member or expression (NULLs last).
        /// </summary>
        IDbSelect<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> key);
        /// <summary>
        /// A further ascending sort key after OrderBy / OrderByDesc.
        /// </summary>
        IDbSelect<T> ThenBy<TKey>(Expression<Func<T, TKey>> key);
        /// <summary>
        /// A further descending sort key after OrderBy / OrderByDesc.
        /// </summary>
        IDbSelect<T> ThenByDesc<TKey>(Expression<Func<T, TKey>> key);

        /// <summary>
        /// Order by a column name (from a UI request), "-Name" = descending. Only mapped members are accepted: an unknown name throws
        /// <see cref="DbTranslationException"/> (with Member set) when the statement is built, the same phase as an untranslatable expression.
        /// </summary>
        IDbSelect<T> OrderBy(String memberName);

        /// <summary>
        /// LIMIT rows. Always a parameter (both providers accept placeholders in LIMIT / OFFSET with prepared statements), so different
        /// limits share one statement. Paging: x.Page(pageIndex, pageSize) with an OrderBy on a unique column (or ending with the key) for a stable order.
        /// For deep paging on big tables prefer keyset paging: x.Where(y => y.Id > lastSeenId).OrderBy(y => y.Id).Limit(pageSize). Keyset paging
        /// on a nullable column is NULL aware: the layer renders "c > ? OR (c = ? AND pk > ?)" and, for a NULL cursor value, "c IS NOT NULL OR pk > ?"
        /// (NULLs sort first ascending), so no row is skipped or repeated.
        /// </summary>
        IDbSelect<T> Limit(int rows);
        /// <summary>
        /// Skip rows before the first returned one (OFFSET). Order matters for paging: x.OrderBy(...).Skip(40).Limit(20) = the third page of 20.
        /// </summary>
        IDbSelect<T> Skip(long rows);

        /// <summary>
        /// One page: pageIndex is 0 based (page 0 = the first page), the same as Skip((long)pageIndex * pageSize).Limit(pageSize).
        /// Needs an OrderBy (stable pages: unique column or ending with the key). For the page AND the total count in one round trip use
        /// DbSession.PageAsync.
        /// </summary>
        IDbSelect<T> Page(int pageIndex, int pageSize);

        /// <summary>
        /// SELECT DISTINCT
        /// </summary>
        IDbSelect<T> Distinct();

        /// <summary>
        /// Only read some columns, the rest of T keeps default values: x.Columns(y => new { y.Id, y.Name }) or x.Columns(y => y.Id)
        /// The rows are PARTIAL: saving one with UpdateAsync(row) (all columns) would overwrite the unread columns with defaults. In EVERY build
        /// partial instances are remembered (ConditionalWeakTable, only for Columns(...) reads, the first 1024 rows of each read) and UpdateAsync(row) throws
        /// <see cref="DbUsageException"/> (<see cref="DbUsageRule.PartialRowUpdate"/>) on them; partial updates of the read columns are fine.
        /// </summary>
        IDbSelect<T> Columns<TCols>(Expression<Func<T, TCols>> columns);

        /// <summary>
        /// Group by a member or an expression (y => y.Time.Date, y => y.TimeSlice &amp; mask). Expressions are rendered ONCE in the select list and
        /// grouped by ordinal (GROUP BY 1, 2) on every provider, so a captured value (mask) is one parameter, not two different placeholders that
        /// ONLY_FULL_GROUP_BY / PostgreSql would reject. Merged() with compare ops (SetIfNew*, AddSameReset*) picks per group the row with the
        /// max / min compare value (ties: the values are combined as in the upsert rule).
        /// </summary>
        IDbSelect<T> GroupBy<TKey>(Expression<Func<T, TKey>> key);
        /// <summary>
        /// Filter the groups after GROUP BY (a predicate over aggregates / grouped members), AND:ed when called more than once.
        /// </summary>
        IDbSelect<T> Having(Expression<Func<T, bool>> predicate);

        /// <summary>
        /// Aggregate the non grouped columns according to their [DbMerge] semantics (Add -> SUM, Min -> MIN, Max* -> MAX, Set -> ANY_VALUE ...).
        /// For analytics over pre-aggregated rows. Non grouped columns listed in "constant" are returned as their default value instead.
        /// Use with GroupBy, the result is still T.
        /// </summary>
        IDbSelect<T> Merged(Expression<Func<T, Object>> constant = null);

        /// <summary>
        /// FOR UPDATE / FOR SHARE / SKIP LOCKED (requires a transaction)
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "no row locks: needs a write transaction (the whole database is locked)")]
        IDbSelect<T> Lock(DbLockMode mode = DbLockMode.ForUpdate);
    }


    /// <summary>
    /// Set based update builder:
    /// <code>
    /// await s.UpdateWhereAsync(questions, x =>
    /// {
    ///     x.Add(y => y.UseCount, 1);                             // atomic increment: UseCount = UseCount + 1
    ///     x.Set(y => y.LastUsed, now);
    ///     x.Where(y => y.Id == id);
    /// });
    /// </code>
    /// An update without Where throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.UpdateWithoutWhere"/>) unless AllRows() is called
    /// (safety net, before anything is sent).
    /// </summary>
    /// <remarks>
    /// The result of <c>UpdateWhereAsync</c> is the number of MATCHED rows (on every provider), so a conditional update ("only if stock > 0")
    /// answers "did the condition hold" with 0 or 1: the atomic replacement for read, decide, write. Lifetime and thread safety: see
    /// <see cref="IDbWhere{T, TSelf}"/>. Every Set / Add reads the OLD row, so <c>Set(a, y => y.B); Set(b, y => y.A)</c> swaps two columns.
    /// </remarks>
    public interface IDbUpdate<T> : IDbWhere<T, IDbUpdate<T>>
    {
        /// <summary>
        /// Set a column to a value (a parameter)
        /// </summary>
        IDbUpdate<T> Set<TValue>(Expression<Func<T, TValue>> member, TValue value);

        /// <summary>
        /// Atomic increment / decrement: x.Add(y => y.Points, 10) = "Points = Points + 10" (a negative delta subtracts). Reads the OLD value like
        /// every Set. A nullable column renders COALESCE(Points, 0) + 10: a NULL counter counts from 0 (never silently stays NULL); a non
        /// nullable column renders the plain Points + 10.
        /// </summary>
        IDbUpdate<T> Add<TValue>(Expression<Func<T, TValue>> member, TValue delta);

        /// <summary>
        /// Every Set reads the OLD row on every provider (x.Set(a, y => y.B); x.Set(b, y => y.A) swaps them). MySql evaluates single table
        /// UPDATE assignments left to right with already updated values: the generator orders the assignments so no expression reads a column
        /// assigned before it, and uses a derived self join when that's impossible (a swap).
        /// </summary>
        IDbUpdate<T> Set<TValue>(Expression<Func<T, TValue>> member, Expression<Func<T, TValue>> value);

        /// <summary>
        /// Remove the member / element at a path inside a [DbJson] document: <c>x.Unset(y =&gt; y.Profile.Address)</c> (a missing path leaves the
        /// document unchanged). Set on a path writes INTO the document: <c>x.Set(y =&gt; y.Profile.Address.City, "Lund")</c> creates missing parent
        /// objects, Set(path, null) writes JSON null, a NULL document stays NULL (_docs/09_Json.md).
        /// </summary>
        IDbUpdate<T> Unset<TValue>(Expression<Func<T, TValue>> member);

        /// <summary>
        /// "Yes, really update every row" (an update without Where throws DbUsageException(UpdateWithoutWhere) otherwise)
        /// </summary>
        IDbUpdate<T> AllRows();
        /// <summary>
        /// MySql UPDATE ... ORDER BY ... LIMIT n (emulated with a key sub select on PostgreSql)
        /// </summary>
        IDbUpdate<T> Limit(int rows);
    }

    /// <summary>
    /// Delete builder, a delete without Where throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.DeleteWithoutWhere"/>) unless
    /// AllRows() is called.
    /// </summary>
    /// <remarks>
    /// Used by <c>DeleteAsync</c>; the result is the number of MATCHED rows. Retention deletes on big tables should use <c>Chunked</c> (short
    /// transactions) or <c>KeepFirst</c>; deleting a whole partition range is a partition operation (_docs/04_Partitioning.md). Lifetime and thread safety:
    /// see <see cref="IDbWhere{T, TSelf}"/>.
    /// </remarks>
    public interface IDbDelete<T> : IDbWhere<T, IDbDelete<T>>
    {
        /// <summary>
        /// "Yes, really delete every row" (a delete without Where throws DbUsageException(DeleteWithoutWhere) otherwise).
        /// </summary>
        IDbDelete<T> AllRows();
        /// <summary>
        /// Delete in this order (only meaningful together with <see cref="Limit"/> / <see cref="Chunked"/>: the oldest rows first).
        /// </summary>
        IDbDelete<T> OrderBy<TKey>(Expression<Func<T, TKey>> key);
        /// <summary>
        /// Delete in descending order of the key (only meaningful together with Limit / Chunked).
        /// </summary>
        IDbDelete<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> key);
        /// <summary>
        /// Delete in chunks (MySql DELETE ... LIMIT, PostgreSql key sub select), DeleteAsync loops until done when Chunked() is used.
        /// Good for retention deletes that shouldn't lock a big table for minutes.
        /// </summary>
        IDbDelete<T> Limit(int rows);
        /// <summary>
        /// Run the delete as a loop of statements of at most <paramref name="rowsPerChunk"/> rows (a short statement each, so a big table is never
        /// locked for minutes). <c>DeleteAsync</c> returns the total deleted. Inside a transaction the chunks are part of it.
        /// </summary>
        IDbDelete<T> Chunked(int rowsPerChunk = 10000);

        /// <summary>
        /// Delete everything matching the Where EXCEPT the first n rows by an order, optionally per group ("keep the newest 1000 bets of each member").
        /// MySql: DELETE b FROM t b JOIN (SELECT pk, ROW_NUMBER() OVER ([PARTITION BY g] ORDER BY o) AS rn FROM t WHERE ...) r ON b.pk = r.pk WHERE r.rn > n
        /// PostgreSql: DELETE FROM t WHERE (pk) IN (SELECT pk FROM (SELECT pk, ROW_NUMBER() OVER (...) AS rn FROM t WHERE ...) r WHERE r.rn > n)
        /// The join is on the primary key (composite keys included), so ties in the order never delete a wrong row.
        /// descending has no default on purpose: "keep the first 1000 by Id" means the OLDEST with false and the NEWEST with true, the call states which.
        /// </summary>
        IDbDelete<T> KeepFirst<TOrder>(int n, Expression<Func<T, TOrder>> orderBy, bool descending);

        /// <summary>
        /// KeepFirst per group: keep the first n rows of EACH group (perGroup = PARTITION BY), delete the rest of the matching rows.
        /// </summary>
        IDbDelete<T> KeepFirst<TOrder, TGroup>(int n, Expression<Func<T, TOrder>> orderBy, Expression<Func<T, TGroup>> perGroup, bool descending);
    }

    /// <summary>
    /// Per call upsert merge overrides (default comes from [DbMerge] on the members).
    /// </summary>
    /// <remarks>
    /// Passed as the optional <c>merge</c> lambda of <c>UpsertAsync</c> / <c>UpsertManyAsync</c> / <c>DbWriteBatch.Upsert</c>. Without it the rules
    /// come from the [DbMerge] attributes (a member without one is overwritten on conflict). Lifetime and thread safety: as the other builders
    /// (<see cref="IDbWhere{T, TSelf}"/>): valid inside the lambda only. It is not a <see cref="IDbSqlContext"/>: no raw SQL here.
    /// </remarks>
    public interface IDbUpsert<T>
    {
        /// <summary>
        /// Override the merge rule of one member for this call (the attribute's rule is the default). <paramref name="compare"/> is the member the
        /// compare ops (SetIfNew*, AddSameReset*) look at.
        /// </summary>
        IDbUpsert<T> Merge<TValue>(Expression<Func<T, TValue>> member, DbMergeOp op, Expression<Func<T, Object>> compare = null);
        /// <summary>
        /// Only update these columns on conflict (others are only written on insert)
        /// </summary>
        IDbUpsert<T> Only<TCols>(Expression<Func<T, TCols>> columns);
        /// <summary>
        /// THE UPSERT CONFLICT RULE (stated here once, DbSession / DbWriteBatch refer to it):
        /// - The conflict target is the primary key by default, or the unique key named here; the same on every provider.
        /// - An upsert into a table with MORE than one unique key (PK + unique indices) is rejected at bind on every provider
        ///   (<see cref="DbUsageException"/>, <see cref="DbUsageRule.UpsertAmbiguousKeys"/>), because MySql's
        ///   ON DUPLICATE KEY matches ANY of them while PostgreSql / SQL Server match only the named one (the same code would update a different
        ///   row). Upsert a table with one unique key, or name the key here and add [DbUpsertTarget] on the type to state that the other unique
        ///   keys can't collide.
        /// - The key is compared with the column's collation: a case insensitive Email column matches "A@x.com" and "a@x.com".
        /// - The declared unique key must exist on the table: ensure reports a missing one as an Error (DbSchemaException with ThrowOnError: the
        ///   upsert would insert duplicates).
        /// </summary>
        IDbUpsert<T> OnConflict<TCols>(Expression<Func<T, TCols>> uniqueColumns);
    }
}
