using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;

namespace SysWeaver.Db
{
    /// <summary>
    /// Compiled member writes of the write paths (identity write back, version increment), cached per member: no boxing per row
    /// </summary>
    internal static class DbMemberOps<T>
    {
        public delegate void LongSetter(ref T row, long value);
        public delegate void Incrementer(ref T row);

        static readonly ConcurrentDictionary<DbMember, LongSetter> Setters = new();
        static readonly ConcurrentDictionary<DbMember, Incrementer> Incrementers = new();

        static Expression Access(ParameterExpression row, DbMember m) => m.Info is FieldInfo fi ? Expression.Field(row, fi) : Expression.Property(row, (PropertyInfo)m.Info);

        /// <summary>
        /// row.M = (TM)value (struct rows are written by ref; a row without a setter is left as it is)
        /// </summary>
        public static LongSetter SetLong(DbMember m) => Setters.GetOrAdd(m, static m =>
        {
            if (!m.IsSettable)
                return static (ref T row, long v) => { };
            var row = Expression.Parameter(typeof(T).MakeByRefType(), "row");
            var v = Expression.Parameter(typeof(long), "v");
            return Expression.Lambda<LongSetter>(Expression.Assign(Access(row, m), Expression.Convert(v, m.Type)), row, v).Compile();
        });

        public delegate long LongGetter(ref T row);

        static readonly ConcurrentDictionary<DbMember, LongGetter> Getters = new();

        /// <summary>
        /// (long)row.M (an explicitly written identity value, reported as the write's identity)
        /// </summary>
        public static LongGetter GetLong(DbMember m) => Getters.GetOrAdd(m, static m =>
        {
            var row = Expression.Parameter(typeof(T).MakeByRefType(), "row");
            Expression a = Access(row, m);
            if (m.UnderlyingType != m.Type)
                a = Expression.Coalesce(a, Expression.Default(m.UnderlyingType));
            return Expression.Lambda<LongGetter>(Expression.Convert(a, typeof(long)), row).Compile();
        });

        /// <summary>
        /// row.M = row.M + 1 (the [DbVersion] member after a successful checked update)
        /// </summary>
        public static Incrementer Increment(DbMember m) => Incrementers.GetOrAdd(m, static m =>
        {
            if (!m.IsSettable)
                return static (ref T row) => { };
            var row = Expression.Parameter(typeof(T).MakeByRefType(), "row");
            var a = Access(row, m);
            var u = m.UnderlyingType;
            Expression one = Expression.Constant(Convert.ChangeType(1, u), u);
            Expression cur = a;
            if (u != m.Type)
                cur = Expression.Coalesce(a, Expression.Default(u));
            Expression sum = u == typeof(byte) || u == typeof(short) || u == typeof(sbyte) || u == typeof(ushort)
                ? Expression.Convert(Expression.Add(Expression.Convert(cur, typeof(int)), Expression.Constant(1)), u)
                : Expression.Add(cur, one);
            if (u != m.Type)
                sum = Expression.Convert(sum, m.Type);
            return Expression.Lambda<Incrementer>(Expression.Assign(a, sum), row).Compile();
        });
    }

    /// <summary>
    /// Key order of rows (bulk writes are sorted in the SERVER's key order: DbDialect.KeyComparer per key column)
    /// </summary>
    internal static class DbRowKeys<T>
    {
        static readonly ConcurrentDictionary<(DbTableDef, int), IComparer<T>> Cache = new();

        abstract class Part
        {
            public abstract int Compare(T a, T b);
        }

        sealed class Part<TV> : Part
        {
            public DbMember<T, TV>.Getter Get;
            public IComparer<TV> Cmp;

            /// <summary>
            /// Cmp is the default comparer: called directly (devirtualized for value types: no interface call per compare)
            /// </summary>
            public bool Default;

            public override int Compare(T a, T b) => Default ? Comparer<TV>.Default.Compare(Get(ref a), Get(ref b)) : Cmp.Compare(Get(ref a), Get(ref b));
        }

        sealed class KeyComparer : IComparer<T>
        {
            public Part[] Parts;

            public int Compare(T a, T b)
            {
                var parts = Parts;
                if (parts.Length == 1)
                    return parts[0].Compare(a, b);
                foreach (var p in parts)
                {
                    var r = p.Compare(a, b);
                    if (r != 0)
                        return r;
                }
                return 0;
            }
        }

        static Part Make<TV>(DbMember m, DbDialect d, DbColumnType type)
        {
            var c = d.KeyComparer<TV>(type);
            return new Part<TV> { Get = ((DbMember<T, TV>)m).Get, Cmp = c ?? Comparer<TV>.Default, Default = c == null };
        }

        /// <summary>
        /// The comparer of the primary key (null = no primary key)
        /// </summary>
        public static IComparer<T> Comparer(DbTableDef def, DbDialect d) => Cache.GetOrAdd((def, d.Id), k =>
        {
            var keys = k.Item1.PrimaryKey;
            if (keys.Count == 0)
                return null;
            var parts = new Part[keys.Count];
            var make = typeof(DbRowKeys<T>).GetMethod(nameof(Make), BindingFlags.NonPublic | BindingFlags.Static);
            for (var i = 0; i < parts.Length; ++i)
                parts[i] = (Part)make.MakeGenericMethod(keys[i].Member.Type).Invoke(null, [keys[i].Member, d, keys[i].Type]);
            return new KeyComparer { Parts = parts };
        });
    }
}
