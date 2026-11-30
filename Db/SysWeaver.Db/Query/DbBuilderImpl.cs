using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace SysWeaver.Db
{
    /// <summary>
    /// A recorded predicate of a builder: a typed lambda (AND / OR) or a raw SQL piece
    /// </summary>
    internal readonly struct DbWhereOp
    {
        public readonly LambdaExpression Lambda;
        public readonly int Raw;
        public readonly bool Or;

        public DbWhereOp(LambdaExpression lambda, int raw, bool or)
        {
            Lambda = lambda;
            Raw = raw;
            Or = or;
        }
    }

    /// <summary>
    /// The state every builder records (filter, table, partitions, timeout, hints, direct values, raw pieces). Pooled per use: Reset clears it.
    /// Only records: nothing is translated until the shape builder runs (DbShapeBuilder).
    /// </summary>
    internal abstract class DbBuilderBase<T>
    {
        public Database TheDb;
        public DbTable<T> Table;
        public readonly List<DbWhereOp> Wheres = new();
        public readonly List<DbRawSql> Raws = new();
        public String[] Partitions;
        public int? Timeout;
        public List<DbHint> Hints;
        public List<String> DroppedHints;
        /// <summary>
        /// Values passed directly (Limit, Skip, Set values): typed slots, no boxing
        /// </summary>
        public DbParamValues Direct;
        public int DirectCount;

        /// <summary>
        /// Compiled queries: the builder is built once per table binding and shared read only (DbCompiledCache), so its walked shape never
        /// changes: the shapes it resolved to are remembered here (copy on write, a few entries) and a call skips the walk and the cache lookup
        /// </summary>
        public bool Shared;
        public DbFastShape[] FastShapes;

        public void Init(Database db, DbTable<T> table)
        {
            TheDb = db;
            Table = table;
            Direct ??= DbParamValues.Rent();
        }

        public virtual void Reset()
        {
            Wheres.Clear();
            foreach (var r in Raws)
                DbParamValues.Return(r.Values);
            Raws.Clear();
            Partitions = null;
            Timeout = null;
            Hints = null;
            DroppedHints = null;
            if (Direct != null)
            {
                DbParamValues.Return(Direct);
                Direct = null;
            }
            DirectCount = 0;
        }

        /// <summary>
        /// A value of a member as a direct parameter, in its stored form when the member has a converter (or its column a stored form of the
        /// provider: [DbRoundtrip] ticks / char codes)
        /// </summary>
        public int AddStored<TV>(LambdaExpression member, TV value)
        {
            var map = DbTypeMap<T>.Instance;
            var def = Table?.Def;
            var stored = def != null && def.HasStored;
            if (!map.HasConverters && !stored)
                return AddDirect(value);
            var m = map.Resolve(member);
            var conv = (stored && m != null ? def.ByMember[m.Index]?.Converter : null) ?? m?.Converter;
            if (conv == null || DbConvertSet<TV>.Cached(conv) is not { } set)
                return AddDirect(value);
            Direct ??= DbParamValues.Rent();
            var i = DirectCount++;
            set.Set(Direct, i, value);
            return i;
        }

        public int AddDirect<TV>(TV value)
        {
            Direct ??= DbParamValues.Rent();
            var i = DirectCount++;
            Direct.Set(i, value);
            return i;
        }

        public void SetFrom(String table)
        {
            ArgumentException.ThrowIfNullOrEmpty(table);
            Table = TheDb.Table<T>(table);
        }

        public void SetFrom(DbTable<T> table)
        {
            ArgumentNullException.ThrowIfNull(table);
            Table = table;
        }

        public void AddWhere(LambdaExpression predicate, bool or)
        {
            ArgumentNullException.ThrowIfNull(predicate);
            Wheres.Add(new DbWhereOp(predicate, -1, or));
        }

        public void AddRaw(DbRawSql raw)
        {
            if (raw == null)
                return;
            Raws.Add(raw);
            Wheres.Add(new DbWhereOp(null, Raws.Count - 1, false));
        }

        public void AddPartitions(String[] partitions)
        {
            ArgumentNullException.ThrowIfNull(partitions);
            Partitions = partitions.Length == 0 ? null : partitions;
        }

        public void AddTimeout(int seconds)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(seconds);
            Timeout = seconds;
        }

        public void AddHint(String provider, String hint, DbHintPlacement placement)
        {
            ArgumentException.ThrowIfNullOrEmpty(provider);
            ArgumentException.ThrowIfNullOrEmpty(hint);
            if (TheDb.Provider.Matches(provider) > 0)
                (Hints ??= new()).Add(new DbHint(provider, hint, placement));
            else
                (DroppedHints ??= new()).Add(String.Concat(provider, ": ", hint));
        }
    }

    /// <summary>
    /// What a select returns (the session method decides it; ToSelectSql renders Rows)
    /// </summary>
    internal enum DbSelectMode : byte
    {
        Rows,
        First,
        Count,
        Exists,
        Scalar,
        Project,
    }

    /// <summary>
    /// The select builder (IDbSelect): records the calls
    /// </summary>
    internal class DbSelectBuilder<T> : DbBuilderBase<T>, IDbSelect<T>
    {
        public readonly List<(LambdaExpression Key, String Name, bool Desc)> Orders = new();
        public int LimitSlot = -1;
        public int SkipSlot = -1;
        /// <summary>
        /// Compiled queries: Limit / Skip read from the arguments (a parameterless lambda over the argument slot, a value hole), null = none
        /// </summary>
        public LambdaExpression LimitArg;
        public LambdaExpression SkipArg;
        public bool IsDistinct;
        public LambdaExpression ColumnsSel;
        public readonly List<LambdaExpression> Groups = new();
        public readonly List<LambdaExpression> Havings = new();
        public bool IsMerged;
        public LambdaExpression MergedConstant;
        public DbLockMode LockMode;

        public override void Reset()
        {
            base.Reset();
            Orders.Clear();
            LimitSlot = -1;
            SkipSlot = -1;
            LimitArg = null;
            SkipArg = null;
            IsDistinct = false;
            ColumnsSel = null;
            Groups.Clear();
            Havings.Clear();
            IsMerged = false;
            MergedConstant = null;
            LockMode = DbLockMode.None;
        }

        public Database Db => TheDb;
        public DbDialect Dialect => TheDb.Dialect;

        public IDbSelect<T> From(String table)
        {
            SetFrom(table);
            return this;
        }

        public IDbSelect<T> From(DbTable<T> table)
        {
            SetFrom(table);
            return this;
        }

        public IDbSelect<T> Where(Expression<Func<T, bool>> predicate)
        {
            AddWhere(predicate, false);
            return this;
        }

        public IDbSelect<T> Or(Expression<Func<T, bool>> predicate)
        {
            AddWhere(predicate, true);
            return this;
        }

        public IDbSelect<T> Where([InterpolatedStringHandlerArgument("")] DbSqlHandler sql)
        {
            AddRaw(sql.ToRaw());
            return this;
        }

        public IDbSelect<T> Where(Action<DbProviderSql> variants)
        {
            AddRaw(DbProviderSql.Resolve(this, variants));
            return this;
        }

        public IDbSelect<T> Partition(params String[] partitions)
        {
            AddPartitions(partitions);
            return this;
        }

        public IDbSelect<T> TimeoutSeconds(int seconds)
        {
            AddTimeout(seconds);
            return this;
        }

        public IDbSelect<T> Hint(String provider, String hint, DbHintPlacement placement = DbHintPlacement.Query)
        {
            AddHint(provider, hint, placement);
            return this;
        }

        public IDbSelect<T> OrderBy<TKey>(Expression<Func<T, TKey>> key)
        {
            ArgumentNullException.ThrowIfNull(key);
            Orders.Add((key, null, false));
            return this;
        }

        public IDbSelect<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> key)
        {
            ArgumentNullException.ThrowIfNull(key);
            Orders.Add((key, null, true));
            return this;
        }

        public IDbSelect<T> ThenBy<TKey>(Expression<Func<T, TKey>> key) => OrderBy(key);

        public IDbSelect<T> ThenByDesc<TKey>(Expression<Func<T, TKey>> key) => OrderByDesc(key);

        public IDbSelect<T> OrderBy(String memberName)
        {
            ArgumentException.ThrowIfNullOrEmpty(memberName);
            var desc = memberName[0] == '-';
            Orders.Add((null, desc ? memberName.Substring(1) : memberName, desc));
            return this;
        }

        public IDbSelect<T> Limit(int rows)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(rows);
            if (LimitSlot >= 0)
                Direct.Set(LimitSlot, rows);
            else
                LimitSlot = AddDirect(rows);
            return this;
        }

        public IDbSelect<T> Skip(long rows)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(rows);
            if (SkipSlot >= 0)
                Direct.Set(SkipSlot, rows);
            else
                SkipSlot = AddDirect(rows);
            return this;
        }

        public IDbSelect<T> Page(int pageIndex, int pageSize)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
            Limit(pageSize);
            return Skip((long)pageIndex * pageSize);
        }

        public IDbSelect<T> Distinct()
        {
            IsDistinct = true;
            return this;
        }

        public IDbSelect<T> Columns<TCols>(Expression<Func<T, TCols>> columns)
        {
            ArgumentNullException.ThrowIfNull(columns);
            ColumnsSel = columns;
            return this;
        }

        public IDbSelect<T> GroupBy<TKey>(Expression<Func<T, TKey>> key)
        {
            ArgumentNullException.ThrowIfNull(key);
            Groups.Add(key);
            return this;
        }

        public IDbSelect<T> Having(Expression<Func<T, bool>> predicate)
        {
            ArgumentNullException.ThrowIfNull(predicate);
            Havings.Add(predicate);
            return this;
        }

        public IDbSelect<T> Merged(Expression<Func<T, Object>> constant = null)
        {
            IsMerged = true;
            MergedConstant = constant;
            return this;
        }

        public IDbSelect<T> Lock(DbLockMode mode = DbLockMode.ForUpdate)
        {
            LockMode = mode;
            return this;
        }

#if DEBUG
        /// <summary>
        /// Debug only: what was recorded
        /// </summary>
        public override String ToString() => String.Concat("Select ", Table?.Ref?.Quoted, ": ", Wheres.Count.ToString(), " where, ", Orders.Count.ToString(), " order", LimitSlot >= 0 ? ", limit" : "", SkipSlot >= 0 ? ", skip" : "", LockMode != DbLockMode.None ? ", " + LockMode.ToString() : "");
#endif//DEBUG
    }

    /// <summary>
    /// The set based update builder (IDbUpdate): records the calls
    /// </summary>
    internal class DbUpdateBuilder<T> : DbBuilderBase<T>, IDbUpdate<T>
    {
        /// <summary>
        /// One assignment: member, kind (0 value, 1 expression, 2 add), the direct slot of a value / delta or the value expression
        /// </summary>
        public readonly List<(LambdaExpression Member, int Kind, int Slot, LambdaExpression Value)> Sets = new();
        public bool All;
        public int LimitSlot = -1;

        public override void Reset()
        {
            base.Reset();
            Sets.Clear();
            All = false;
            LimitSlot = -1;
        }

        public Database Db => TheDb;
        public DbDialect Dialect => TheDb.Dialect;

        public IDbUpdate<T> From(String table)
        {
            SetFrom(table);
            return this;
        }

        public IDbUpdate<T> From(DbTable<T> table)
        {
            SetFrom(table);
            return this;
        }

        public IDbUpdate<T> Where(Expression<Func<T, bool>> predicate)
        {
            AddWhere(predicate, false);
            return this;
        }

        public IDbUpdate<T> Or(Expression<Func<T, bool>> predicate)
        {
            AddWhere(predicate, true);
            return this;
        }

        public IDbUpdate<T> Where([InterpolatedStringHandlerArgument("")] DbSqlHandler sql)
        {
            AddRaw(sql.ToRaw());
            return this;
        }

        public IDbUpdate<T> Where(Action<DbProviderSql> variants)
        {
            AddRaw(DbProviderSql.Resolve(this, variants));
            return this;
        }

        public IDbUpdate<T> Partition(params String[] partitions)
        {
            AddPartitions(partitions);
            return this;
        }

        public IDbUpdate<T> TimeoutSeconds(int seconds)
        {
            AddTimeout(seconds);
            return this;
        }

        public IDbUpdate<T> Hint(String provider, String hint, DbHintPlacement placement = DbHintPlacement.Query)
        {
            AddHint(provider, hint, placement);
            return this;
        }

        public IDbUpdate<T> Set<TValue>(Expression<Func<T, TValue>> member, TValue value)
        {
            ArgumentNullException.ThrowIfNull(member);
            // a path inside a JSON document: the value in the document's representation (kind 3, _docs/09_Json.md)
            if (DbJsonPaths.IsPath(member))
            {
                Sets.Add((member, 3, DbJsonPaths.AddValue(this, value), null));
                return this;
            }
            Sets.Add((member, 0, AddStored(member, value), null));
            return this;
        }

        public IDbUpdate<T> Add<TValue>(Expression<Func<T, TValue>> member, TValue delta)
        {
            ArgumentNullException.ThrowIfNull(member);
            Sets.Add((member, 2, AddDirect(delta), null));
            return this;
        }

        public IDbUpdate<T> Set<TValue>(Expression<Func<T, TValue>> member, Expression<Func<T, TValue>> value)
        {
            ArgumentNullException.ThrowIfNull(member);
            ArgumentNullException.ThrowIfNull(value);
            Sets.Add((member, 1, -1, value));
            return this;
        }

        public IDbUpdate<T> Unset<TValue>(Expression<Func<T, TValue>> member)
        {
            ArgumentNullException.ThrowIfNull(member);
            if (!DbJsonPaths.IsPath(member))
                throw new DbUsageException(String.Concat("Unset(", member.ToString(), "): only a path inside a [DbJson] member can be removed (set a column to null with Set)"), DbUsageRule.UnknownColumn);
            Sets.Add((member, 4, -1, null));
            return this;
        }

        public IDbUpdate<T> AllRows()
        {
            All = true;
            return this;
        }

        public IDbUpdate<T> Limit(int rows)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(rows);
            if (LimitSlot >= 0)
                Direct.Set(LimitSlot, rows);
            else
                LimitSlot = AddDirect(rows);
            return this;
        }

#if DEBUG
        /// <summary>
        /// Debug only: what was recorded
        /// </summary>
        public override String ToString() => String.Concat("Update ", Table?.Ref?.Quoted, ": ", Sets.Count.ToString(), " set, ", Wheres.Count.ToString(), " where", All ? ", all rows" : "", LimitSlot >= 0 ? ", limit" : "");
#endif//DEBUG
    }

    /// <summary>
    /// The delete builder (IDbDelete): records the calls
    /// </summary>
    internal class DbDeleteBuilder<T> : DbBuilderBase<T>, IDbDelete<T>
    {
        public bool All;
        public readonly List<(LambdaExpression Key, bool Desc)> Orders = new();
        public int LimitSlot = -1;
        public int ChunkRows;
        public int KeepN = -1;
        public LambdaExpression KeepOrder;
        public LambdaExpression KeepGroup;
        public bool KeepDesc;

        public override void Reset()
        {
            base.Reset();
            All = false;
            Orders.Clear();
            LimitSlot = -1;
            ChunkRows = 0;
            KeepN = -1;
            KeepOrder = null;
            KeepGroup = null;
            KeepDesc = false;
        }

        public Database Db => TheDb;
        public DbDialect Dialect => TheDb.Dialect;

        public IDbDelete<T> From(String table)
        {
            SetFrom(table);
            return this;
        }

        public IDbDelete<T> From(DbTable<T> table)
        {
            SetFrom(table);
            return this;
        }

        public IDbDelete<T> Where(Expression<Func<T, bool>> predicate)
        {
            AddWhere(predicate, false);
            return this;
        }

        public IDbDelete<T> Or(Expression<Func<T, bool>> predicate)
        {
            AddWhere(predicate, true);
            return this;
        }

        public IDbDelete<T> Where([InterpolatedStringHandlerArgument("")] DbSqlHandler sql)
        {
            AddRaw(sql.ToRaw());
            return this;
        }

        public IDbDelete<T> Where(Action<DbProviderSql> variants)
        {
            AddRaw(DbProviderSql.Resolve(this, variants));
            return this;
        }

        public IDbDelete<T> Partition(params String[] partitions)
        {
            AddPartitions(partitions);
            return this;
        }

        public IDbDelete<T> TimeoutSeconds(int seconds)
        {
            AddTimeout(seconds);
            return this;
        }

        public IDbDelete<T> Hint(String provider, String hint, DbHintPlacement placement = DbHintPlacement.Query)
        {
            AddHint(provider, hint, placement);
            return this;
        }

        public IDbDelete<T> AllRows()
        {
            All = true;
            return this;
        }

        public IDbDelete<T> OrderBy<TKey>(Expression<Func<T, TKey>> key)
        {
            ArgumentNullException.ThrowIfNull(key);
            Orders.Add((key, false));
            return this;
        }

        public IDbDelete<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> key)
        {
            ArgumentNullException.ThrowIfNull(key);
            Orders.Add((key, true));
            return this;
        }

        public IDbDelete<T> Limit(int rows)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(rows);
            if (LimitSlot >= 0)
                Direct.Set(LimitSlot, rows);
            else
                LimitSlot = AddDirect(rows);
            return this;
        }

        public IDbDelete<T> Chunked(int rowsPerChunk = 10000)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowsPerChunk);
            ChunkRows = rowsPerChunk;
            return Limit(rowsPerChunk);
        }

        public IDbDelete<T> KeepFirst<TOrder>(int n, Expression<Func<T, TOrder>> orderBy, bool descending)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(n);
            ArgumentNullException.ThrowIfNull(orderBy);
            KeepN = n;
            KeepOrder = orderBy;
            KeepGroup = null;
            KeepDesc = descending;
            return this;
        }

        public IDbDelete<T> KeepFirst<TOrder, TGroup>(int n, Expression<Func<T, TOrder>> orderBy, Expression<Func<T, TGroup>> perGroup, bool descending)
        {
            KeepFirst(n, orderBy, descending);
            ArgumentNullException.ThrowIfNull(perGroup);
            KeepGroup = perGroup;
            return this;
        }

#if DEBUG
        /// <summary>
        /// Debug only: what was recorded
        /// </summary>
        public override String ToString() => String.Concat("Delete ", Table?.Ref?.Quoted, ": ", Wheres.Count.ToString(), " where", All ? ", all rows" : "", LimitSlot >= 0 ? ", limit" : "", KeepN >= 0 ? ", keep first " + KeepN.ToString() : "");
#endif//DEBUG
    }

    /// <summary>
    /// The upsert overrides builder (IDbUpsert): records the calls
    /// </summary>
    internal sealed class DbUpsertBuilder<T> : IDbUpsert<T>
    {
        public readonly List<(LambdaExpression Member, DbMergeOp Op, LambdaExpression Compare)> Merges = new();
        public LambdaExpression OnlySel;
        public LambdaExpression ConflictSel;

        public void Reset()
        {
            Merges.Clear();
            OnlySel = null;
            ConflictSel = null;
        }

        public IDbUpsert<T> Merge<TValue>(Expression<Func<T, TValue>> member, DbMergeOp op, Expression<Func<T, Object>> compare = null)
        {
            ArgumentNullException.ThrowIfNull(member);
            Merges.Add((member, op, compare));
            return this;
        }

        public IDbUpsert<T> Only<TCols>(Expression<Func<T, TCols>> columns)
        {
            ArgumentNullException.ThrowIfNull(columns);
            OnlySel = columns;
            return this;
        }

        public IDbUpsert<T> OnConflict<TCols>(Expression<Func<T, TCols>> uniqueColumns)
        {
            ArgumentNullException.ThrowIfNull(uniqueColumns);
            ConflictSel = uniqueColumns;
            return this;
        }
    }
}
