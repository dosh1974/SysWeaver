using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace SysWeaver.Db
{
    /// <summary>
    /// In memory pre-aggregation by primary key with the table's [DbMerge] semantics, flushed with one bulk upsert.
    ///
    /// For analytics: millions of events are aggregated into far fewer rows (per agent per hour ...) before they reach the db.
    /// The accumulator merges in memory with EXACTLY the same rules the upsert applies on the server, so code and SQL can't disagree.
    /// <code>
    /// var acc = DbAccumulator&lt;(long AgentId, long TimeSlice), DbAgentBase&gt;.Create(hourTable);
    /// foreach (var e in events)
    /// {
    ///     ref var r = ref acc.GetOrAdd((e.AgentId, e.Hour), out var added);   // by ref: no copy, no allocation for struct rows
    ///     r.Bets += 1;
    ///     r.Amount += e.Amount;
    /// }
    /// // or with whole rows: acc.Add(row)  -> merged per [DbMerge] (Add sums, Max keeps the max ...)
    /// await s.UpsertManyAsync(acc);                                               // sorted by key, one bulk upsert
    /// </code>
    /// Storage: a hash of keys to indices into PAGES of T (T[4096] pages that never move), so a ref from GetOrAdd stays valid until Clear,
    /// whatever else is added meanwhile. Struct rows are stored inline; class rows get a new instance per new key (with the key set).
    /// The rows hold the INCOMING values merged (a Sub column holds the sum of what was added): the upsert applies them to the stored rows.
    /// Not thread safe: use one per worker and <see cref="MergeFrom"/> them, or partition by key.
    ///
    /// Never cleared implicitly: flushing (UpsertAsync) doesn't clear it, so a failed / retried transaction can't lose rows.
    /// Call Clear() after the transaction committed: await db.RunAsync(DbTxMode.Default, async s => { await s.UpsertManyAsync(acc); }); acc.Clear();
    /// </summary>
    /// <remarks>
    /// Lifetime: created per aggregation window (per batch of events, per worker), flushed with <c>DbSession.UpsertManyAsync(acc)</c> and cleared
    /// after the commit; it holds no connection and no session, so it can outlive any number of sessions.
    /// Thread safety: none. One accumulator belongs to one thread / loop at a time.
    /// Relation: bound to one <see cref="DbTable{T}"/> (its key members and [DbMerge] rules); <see cref="DbMerger{T}"/> is the same merge on two rows;
    /// the server side counterpart is the upsert (<see cref="IDbUpsert{T}"/>) and <c>IDbSelect.Merged()</c>.
    /// </remarks>
    public sealed class DbAccumulator<TKey, T> where TKey : IEquatable<TKey>
    {
        const int PageBits = 12;
        const int PageSize = 1 << PageBits;

        readonly DbTable<T> TheTable;
        readonly DbKeyOf<T, TKey> Keys;
        readonly DbMergePlan<T> Plan;
        readonly Dictionary<TKey, int> Index;
        readonly List<T[]> Pages = new();
        int Used;

        DbAccumulator(DbTable<T> table, int capacity)
        {
            TheTable = table;
            Keys = DbKeyOf<T, TKey>.Of(table.Def);
            Plan = DbMergePlan<T>.Of(table.Def);
            Index = new Dictionary<TKey, int>(Math.Max(0, capacity));
        }

        /// <summary>
        /// Create for a table. TKey must match the table's primary key members in order (a single value or a value tuple), checked here
        /// (a mismatch throws <see cref="DbUsageException"/>, <see cref="DbUsageRule.KeyTypeMismatch"/>).
        /// </summary>
        public static DbAccumulator<TKey, T> Create(DbTable<T> table, int capacity = 1024)
        {
            ArgumentNullException.ThrowIfNull(table);
            return new DbAccumulator<TKey, T>(table, capacity);
        }

        /// <summary>
        /// The table the rows are merged for (and written to by <c>DbSession.UpsertManyAsync(acc)</c>).
        /// </summary>
        public DbTable<T> Table => TheTable;

        /// <summary>
        /// Number of distinct keys (= rows) currently held.
        /// </summary>
        public long Count => Used;

        /// <summary>
        /// Approximate memory held (for "flush when above N MB" decisions)
        /// </summary>
        public long Bytes => (long)Pages.Count * PageSize * (typeof(T).IsValueType ? Unsafe.SizeOf<T>() : IntPtr.Size) + (typeof(T).IsValueType ? 0 : (long)Used * 48) + (long)Index.Count * (Unsafe.SizeOf<TKey>() + 16);

        ref T Slot(int i) => ref Pages[i >> PageBits][i & (PageSize - 1)];

        int Append()
        {
            var i = Used++;
            if ((i >> PageBits) >= Pages.Count)
                Pages.Add(new T[PageSize]);
            return i;
        }

        /// <summary>
        /// Get the row for a key by ref, adding a default row (with the key members set) if missing.
        /// </summary>
        public ref T GetOrAdd(TKey key, out bool added)
        {
            if (Index.TryGetValue(key, out var i))
            {
                added = false;
                return ref Slot(i);
            }
            i = Append();
            ref var r = ref Slot(i);
            r = DbRowOps<T>.New();
            Keys.Set(ref r, key);
            Index.Add(key, i);
            added = true;
            return ref r;
        }

        /// <summary>
        /// Merge a whole row into the entry of its key with the [DbMerge] rules per member (the key is read from the row): a new key stores a
        /// copy of the row (as an insert would), an existing key merges it (Add sums, Max keeps the larger, Keep keeps the first value, Set
        /// overwrites ...), exactly like <see cref="DbMerger{T}.Merge"/>. The common case without any ref handling; the row instance is not
        /// kept (class rows are copied into the accumulator's own instance), so it can be reused by the caller.
        /// </summary>
        public void Add(T row)
        {
            var key = Keys.Get(ref row);
            if (Index.TryGetValue(key, out var i))
            {
                Plan.Combine(ref Slot(i), in row);
                return;
            }
            i = Append();
            Slot(i) = DbRowOps<T>.Clone(row);
            Index.Add(key, i);
        }

        /// <summary>
        /// Merge many whole rows, the same as calling <see cref="Add"/> for each.
        /// </summary>
        public void AddRange(ReadOnlySpan<T> rows)
        {
            foreach (var r in rows)
                Add(r);
        }

        /// <summary>
        /// Merge another accumulator into this one (parallel aggregation: one per worker, merged at the end)
        /// </summary>
        public void MergeFrom(DbAccumulator<TKey, T> other)
        {
            ArgumentNullException.ThrowIfNull(other);
            for (var i = 0; i < other.Used; ++i)
                Add(other.Slot(i));
        }

        /// <summary>
        /// The rows, sorted by key (the order the upsert writes them: deadlock avoidance).
        /// </summary>
        public ReadOnlyMemory<T> GetSorted()
        {
            var keys = new TKey[Used];
            var rows = new T[Used];
            var n = 0;
            foreach (var kv in Index)
            {
                keys[n] = kv.Key;
                rows[n] = Slot(kv.Value);
                ++n;
            }
            Array.Sort(keys, rows, Comparer<TKey>.Default);
            return rows;
        }

        /// <summary>
        /// Forget all rows. Invalidates every ref returned by <see cref="GetOrAdd"/>. Call it AFTER the transaction that flushed the rows committed
        /// (never before: a retried transaction needs the rows again).
        /// </summary>
        public void Clear()
        {
            Index.Clear();
            foreach (var p in Pages)
                Array.Clear(p);
            Used = 0;
        }

#if DEBUG
        /// <summary>
        /// Debug only: table, rows and memory
        /// </summary>
        public override String ToString() => String.Concat("Accumulator of ", TheTable.Ref.Quoted, ": ", Used.ToString(), " rows, ~", (Bytes / 1024).ToString(), " KB");
#endif//DEBUG
    }


    /// <summary>
    /// The compiled [DbMerge] rules of a row type, usable on its own (client side merge in caches, tests).
    /// Generated per type: target.A += source.A; target.B = Math.Max(target.B, source.B); ... (no reflection, no boxing).
    /// </summary>
    /// <remarks>
    /// Static and thread safe (the generated merge delegate is immutable). It applies the same rules as the upsert SQL
    /// (<see cref="DbMergeOp"/>, including the NULL and IgnoreDefault rules), so a client side merge and a server side merge give the same row.
    /// </remarks>
    public static class DbMerger<T>
    {
        /// <summary>
        /// Merge <paramref name="source"/> into <paramref name="target"/> member by member according to [DbMerge] (members without it: overwritten).
        /// The target is the STORED row (a Sub column holds minus the sum of what was written: the incoming value is subtracted), the source the
        /// incoming row. Key members are left as they are. The compare based ops compare against the OLD compare value of the target.
        /// </summary>
        public static void Merge(ref T target, in T source) => DbMergePlan<T>.FromAttributes.Merge(ref target, in source);
    }

    /// <summary>
    /// A compiled merge of one row type: the ops per member (from [DbMerge], or a table definition plus per call overrides)
    /// </summary>
    internal sealed class DbMergePlan<T>
    {
        abstract class Step
        {
            public DbMergeOp Op;
            public bool IgnoreDefault;
            public int Compare = -1;
            /// <summary>
            /// sign(source.cmp - target.cmp), or null when the source compare value is not set
            /// </summary>
            public abstract int? CompareValues(ref T target, in T source);
            public abstract void Apply(ref T target, in T source, int? cmp, bool stored);
        }

        sealed class Step<TV> : Step
        {
            public DbMember<T, TV>.Getter Get;
            public DbMember<T, TV>.Setter Set;
            public Func<TV, TV, TV> AddOp;
            public Func<TV, TV, TV> SubOp;
            static readonly bool CanBeNull = default(TV) == null;
            static readonly Type Under = Nullable.GetUnderlyingType(typeof(TV)) ?? typeof(TV);
            static readonly Object DefaultUnder = Under.IsValueType ? Activator.CreateInstance(Under) : null;

            bool NotSet(TV v)
            {
                if (v == null)
                    return true;
                if (!IgnoreDefault)
                    return false;
                if (!CanBeNull)
                    return EqualityComparer<TV>.Default.Equals(v, default);
                return DefaultUnder != null && DefaultUnder.Equals(v);
            }

            public override int? CompareValues(ref T target, in T source)
            {
                var s = source;
                var sv = Get(ref s);
                if (NotSet(sv))
                    return null;
                var tv = Get(ref target);
                if (tv == null)
                    return 1;
                return Math.Sign(Comparer<TV>.Default.Compare(sv, tv));
            }

            public override void Apply(ref T target, in T source, int? cmp, bool stored)
            {
                var s = source;
                var sv = Get(ref s);
                switch (Op)
                {
                    case DbMergeOp.Keep:
                        return;
                    case DbMergeOp.Set:
                        Set(ref target, sv);
                        return;
                    case DbMergeOp.Add:
                        Set(ref target, AddOp(Get(ref target), sv));
                        return;
                    case DbMergeOp.Sub:
                        Set(ref target, stored ? SubOp(Get(ref target), sv) : AddOp(Get(ref target), sv));
                        return;
                    case DbMergeOp.Min:
                    case DbMergeOp.Max:
                        {
                            if (NotSet(sv))
                                return;
                            var tv = Get(ref target);
                            if (tv == null || (Op == DbMergeOp.Min ? Comparer<TV>.Default.Compare(sv, tv) < 0 : Comparer<TV>.Default.Compare(sv, tv) > 0))
                                Set(ref target, sv);
                            return;
                        }
                }
                if (cmp == null)
                    return;
                var c = cmp.Value;
                switch (Op)
                {
                    case DbMergeOp.SetIfNewMax:
                        if (c > 0)
                            Set(ref target, sv);
                        return;
                    case DbMergeOp.SetIfNewMin:
                        if (c < 0)
                            Set(ref target, sv);
                        return;
                    case DbMergeOp.SetIfNewOrEqualMax:
                        if (c >= 0)
                            Set(ref target, sv);
                        return;
                    case DbMergeOp.SetIfNewOrEqualMin:
                        if (c <= 0)
                            Set(ref target, sv);
                        return;
                    case DbMergeOp.AddSameResetMax:
                        if (c > 0)
                            Set(ref target, sv);
                        else if (c == 0)
                            Set(ref target, AddOp(Get(ref target), sv));
                        return;
                    case DbMergeOp.AddSameResetMin:
                        if (c < 0)
                            Set(ref target, sv);
                        else if (c == 0)
                            Set(ref target, AddOp(Get(ref target), sv));
                        return;
                }
            }
        }

        readonly Step[] Steps;
        readonly Step[] CompareSteps;

        DbMergePlan(List<(DbMember Member, DbMergeOp Op, DbMember Compare, bool IgnoreDefault)> ops)
        {
            var steps = new List<Step>();
            var cmps = new List<Step>();
            var cmpIndex = new Dictionary<DbMember, int>();
            foreach (var (m, op, cmp, ig) in ops)
            {
                var s = Create(m, op, ig);
                if (cmp != null && op >= DbMergeOp.AddSameResetMax)
                {
                    if (!cmpIndex.TryGetValue(cmp, out var ci))
                    {
                        ci = cmps.Count;
                        cmpIndex.Add(cmp, ci);
                        cmps.Add(Create(cmp, DbMergeOp.Keep, ig));
                    }
                    s.Compare = ci;
                }
                steps.Add(s);
            }
            Steps = steps.ToArray();
            CompareSteps = cmps.ToArray();
        }

        /// <summary>
        /// The typed step factory per member type (a plan with per call overrides is built per bulk upsert: no reflection invoke per member)
        /// </summary>
        static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Func<DbMember, Step>> Creators = new();

        static Step Create(DbMember m, DbMergeOp op, bool ignoreDefault)
        {
            var create = Creators.GetOrAdd(m.Type, static t => typeof(DbMergePlan<T>).GetMethod(nameof(CreateTyped), BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(t).CreateDelegate<Func<DbMember, Step>>());
            var s = create(m);
            s.Op = op;
            s.IgnoreDefault = ignoreDefault;
            return s;
        }

        /// <summary>
        /// The compiled Add / Sub of a member type, once per type (they don't depend on the member)
        /// </summary>
        static class Arith<TV>
        {
            public static readonly Func<TV, TV, TV> Add, Sub;

            static Arith()
            {
                var u = Nullable.GetUnderlyingType(typeof(TV));
                var under = u ?? typeof(TV);
                // bool / char / IntPtr are primitive without an Add (a bool column would fail in the plan's type initializer)
                if ((under.IsPrimitive && under != typeof(bool) && under != typeof(char) && under != typeof(IntPtr) && under != typeof(UIntPtr)) || under == typeof(decimal))
                {
                    var a = Expression.Parameter(typeof(TV));
                    var b = Expression.Parameter(typeof(TV));
                    Expression x = a, y = b;
                    if (u != null)
                    {
                        x = Expression.Coalesce(a, Expression.Default(u));
                        y = Expression.Coalesce(b, Expression.Default(u));
                    }
                    Expression Wrap(Expression e) => under == typeof(byte) || under == typeof(sbyte) || under == typeof(short) || under == typeof(ushort)
                        ? Expression.Convert(e, typeof(TV)) : u != null ? Expression.Convert(e, typeof(TV)) : e;
                    Expression Widen(Expression e) => under == typeof(byte) || under == typeof(sbyte) || under == typeof(short) || under == typeof(ushort) ? Expression.Convert(e, typeof(int)) : e;
                    Expression Narrow(Expression e) => under == typeof(byte) || under == typeof(sbyte) || under == typeof(short) || under == typeof(ushort) ? Expression.Convert(e, under) : e;
                    Add = Expression.Lambda<Func<TV, TV, TV>>(Wrap(Narrow(Expression.Add(Widen(x), Widen(y)))), a, b).Compile();
                    Sub = Expression.Lambda<Func<TV, TV, TV>>(Wrap(Narrow(Expression.Subtract(Widen(x), Widen(y)))), a, b).Compile();
                }
                else
                {
                    Add = static (x, y) => y;
                    Sub = static (x, y) => y;
                }
            }
        }

        static Step CreateTyped<TV>(DbMember m)
        {
            var tm = (DbMember<T, TV>)m;
            if (tm.Set == null)
                throw new DbUsageException(String.Concat(typeof(T).Name, ".", m.Name, " can't be merged: it is read only"), DbUsageRule.ImmutableRow);
            return new Step<TV> { Get = tm.Get, Set = tm.Set, AddOp = Arith<TV>.Add, SubOp = Arith<TV>.Sub };
        }

        /// <summary>
        /// Merge an incoming row into a stored row (Sub subtracts)
        /// </summary>
        public void Merge(ref T target, in T source) => Run(ref target, in source, true);

        /// <summary>
        /// Combine two incoming rows into one incoming row (accumulator, de-duplication of a bulk upsert: Sub values add up)
        /// </summary>
        public void Combine(ref T target, in T source) => Run(ref target, in source, false);

        void Run(ref T target, in T source, bool stored)
        {
            var cs = CompareSteps;
            Span<int> cmp = cs.Length <= 16 ? stackalloc int[cs.Length] : new int[cs.Length];
            for (var i = 0; i < cs.Length; ++i)
                cmp[i] = cs[i].CompareValues(ref target, in source) ?? int.MinValue;
            foreach (var s in Steps)
            {
                int? c = null;
                if (s.Compare >= 0 && cmp[s.Compare] != int.MinValue)
                    c = cmp[s.Compare];
                s.Apply(ref target, in source, c, stored);
            }
        }

        /// <summary>
        /// The plan of the [DbMerge] attributes of T (no table)
        /// </summary>
        public static readonly DbMergePlan<T> FromAttributes = BuildFromAttributes();

        static DbMergePlan<T> BuildFromAttributes()
        {
            var map = DbTypeMap<T>.Instance;
            map.ThrowIfInvalid();
            var ops = new List<(DbMember, DbMergeOp, DbMember, bool)>();
            foreach (var m in map.Members)
            {
                if (m.IsKey || m.IsAutoIncrement || m.IsComputed)
                    continue;
                var a = (DbMergeAttribute)Attribute.GetCustomAttribute(m.Info, typeof(DbMergeAttribute), true);
                var op = a?.Op ?? DbMergeOp.Set;
                if (op == DbMergeOp.Keep)
                    continue;
                ops.Add((m, op, a?.CompareMember == null ? null : map.Find(a.CompareMember), a?.IgnoreDefault ?? true));
            }
            return new DbMergePlan<T>(ops);
        }

        static readonly System.Collections.Concurrent.ConcurrentDictionary<DbTableDef, DbMergePlan<T>> ByDef = new();

        /// <summary>
        /// The plan of a table definition (its merge ops, IgnoreDefault and compare columns)
        /// </summary>
        public static DbMergePlan<T> Of(DbTableDef def) => ByDef.GetOrAdd(def, static d => Build(d, null));

        /// <summary>
        /// The plan of a table definition with per call overrides (upsert merge lambda)
        /// </summary>
        public static DbMergePlan<T> Build(DbTableDef def, DbUpsertBuilder<T> ub)
        {
            var map = def.Map;
            var only = ub?.OnlySel != null ? map.ResolveSet(ub.OnlySel) : map.AllColumns;
            var ops = new List<(DbMember, DbMergeOp, DbMember, bool)>();
            foreach (var c in def.Columns)
            {
                var m = c.Member;
                if (m.IsKey || c.Identity || c.Computed != null)
                    continue;
                var op = only.Contains(m.Index) ? c.Merge : DbMergeOp.Keep;
                var cmp = c.MergeCompareColumn?.Member;
                if (ub != null)
                    foreach (var (member, mop, compare) in ub.Merges)
                        if (map.Resolve(member).Index == m.Index)
                        {
                            op = mop;
                            if (compare != null)
                                cmp = map.Resolve(compare);
                        }
                if (op == DbMergeOp.Keep)
                    continue;
                ops.Add((m, op, cmp, c.MergeIgnoreDefault));
            }
            return new DbMergePlan<T>(ops);
        }
    }

    /// <summary>
    /// The key of a row type as TKey (a single key member or a value tuple of the key members in order), compiled
    /// </summary>
    internal sealed class DbKeyOf<T, TKey>
    {
        public delegate TKey Getter(ref T row);
        public delegate void Setter(ref T row, TKey key);

        public Getter Get;
        public Setter Set;

        static readonly System.Collections.Concurrent.ConcurrentDictionary<DbTableDef, DbKeyOf<T, TKey>> Cache = new();

        public static DbKeyOf<T, TKey> Of(DbTableDef def) => Cache.GetOrAdd(def, static d => Build(d));

        static DbKeyOf<T, TKey> Build(DbTableDef def)
        {
            var keys = def.PrimaryKey;
            var types = DbPositional<TKey>.TupleTypes;
            var expected = String.Join(", ", Names(keys));
            if (keys.Count == 0)
                throw new DbUsageException(String.Concat(def.Ref.Quoted, " has no primary key"), DbUsageRule.KeyTypeMismatch);
            if ((types == null && keys.Count != 1) || (types != null && types.Length != keys.Count))
                throw new DbUsageException(String.Concat(typeof(TKey).Name, " doesn't match the key of ", def.Ref.Quoted, " (", expected, ")"), DbUsageRule.KeyTypeMismatch);
            var row = Expression.Parameter(typeof(T).MakeByRefType(), "row");
            var key = Expression.Parameter(typeof(TKey), "key");
            var parts = new Expression[keys.Count];
            var sets = new List<Expression>();
            for (var i = 0; i < keys.Count; ++i)
            {
                var m = keys[i].Member;
                var kt = types == null ? typeof(TKey) : types[i];
                if (kt != m.Type)
                    throw new DbUsageException(String.Concat(typeof(TKey).Name, " doesn't match the key of ", def.Ref.Quoted, " (", expected, "): element ", (i + 1).ToString(), " is ", kt.Name), DbUsageRule.KeyTypeMismatch);
                Expression access = m.Info is FieldInfo fi ? Expression.Field(row, fi) : Expression.Property(row, (PropertyInfo)m.Info);
                parts[i] = access;
                Expression kv = types == null ? key : Expression.Field(key, "Item" + (i + 1).ToString());
                if (m.IsSettable)
                    sets.Add(Expression.Assign(access, kv));
            }
            var get = types == null ? parts[0] : Expression.New(typeof(TKey).GetConstructor(types), parts);
            sets.Add(Expression.Empty());
            return new DbKeyOf<T, TKey>
            {
                Get = Expression.Lambda<Getter>(get, row).Compile(),
                Set = Expression.Lambda<Setter>(Expression.Block(sets), row, key).Compile(),
            };
        }

        static IEnumerable<String> Names(IReadOnlyList<DbColumnDef> keys)
        {
            foreach (var k in keys)
                yield return String.Concat(k.Member.Type.Name, " ", k.Member.Name);
        }
    }

    /// <summary>
    /// Row instance helpers: new rows and copies (class rows: MemberwiseClone, struct rows: the value)
    /// </summary>
    internal static class DbRowOps<T>
    {
        static readonly Func<Object, Object> CloneObject = (Func<Object, Object>)typeof(Object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance).CreateDelegate(typeof(Func<Object, Object>));

        public static T Clone(T row)
        {
            if (typeof(T).IsValueType || row == null)
                return row;
            return (T)CloneObject(row);
        }

        public static T New()
        {
            if (typeof(T).IsValueType)
                return default;
            var c = DbTypeMap<T>.Instance.Create;
            if (c == null)
                throw new DbUsageException(String.Concat(typeof(T).Name, " is immutable (no parameterless constructor): use whole rows (Add) instead of GetOrAdd"), DbUsageRule.ImmutableRow);
            return c();
        }
    }
}
