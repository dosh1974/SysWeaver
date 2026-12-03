using System;
using System.Reflection;

namespace SysWeaver.Db
{
    /// <summary>
    /// A mapped member (field or property) of a row type.
    /// Fields and properties are treated the same, an instance member is mapped if it is SETTABLE (a field that isn't readonly, a property with
    /// a setter or init) OR MATCHED by a parameter of the construction constructor (readonly fields and get-only properties of records, primary
    /// constructors, immutable classes and structs). A public member dropped by these rules (ex: a readonly field without a matching parameter)
    /// logs a warning naming it when the type is first mapped ([DbIgnore] states it on purpose; computed get-only properties without a backing
    /// field don't warn). const / static members are never columns.
    /// Public and non public members? Only public by default, [DbColumn] opts a non public member in.
    /// </summary>
    /// <remarks>
    /// Lifetime: created with the <see cref="DbTypeMap"/> of the row type and shared for the life of the process; immutable and thread safe.
    /// The non generic base is what schema code, diagnostics and the DDL generator see; hot paths use <see cref="DbMember{TRow, TValue}"/>.
    /// </remarks>
    public abstract class DbMember
    {
        /// <summary>
        /// The reflected member (FieldInfo or PropertyInfo)
        /// </summary>
        public readonly MemberInfo Info;

        /// <summary>
        /// The C# type of the member
        /// </summary>
        public readonly Type Type;

        /// <summary>
        /// Member name as declared in code (used by nameof() based attributes and in error messages)
        /// </summary>
        public readonly String Name;

        /// <summary>
        /// Column name (after [DbColumn] and the naming convention)
        /// </summary>
        public readonly String Column;

        /// <summary>
        /// Zero based index in <see cref="DbTypeMap{T}.Members"/>, also used as the bit index in <see cref="DbColumnSet"/>
        /// </summary>
        public readonly int Index;

        /// <summary>
        /// The column type wanted by code (attributes + default mapping), the provider may refine it.
        /// </summary>
        public readonly DbColumnType DbType;

        /// <summary>
        /// The column accepts NULL (a nullable value type, or a reference type without [DbNotNull]).
        /// </summary>
        public readonly bool IsNullable;
        /// <summary>
        /// Part of the primary key ([DbKey] or the default key rules).
        /// </summary>
        public readonly bool IsKey;
        /// <summary>
        /// A generated identity column (never written on insert, written back after it).
        /// </summary>
        public readonly bool IsAutoIncrement;
        /// <summary>
        /// A computed column (read only: never written).
        /// </summary>
        public readonly bool IsComputed;
        /// <summary>
        /// The optimistic concurrency member ([DbVersion]): UpdateAsync(row) is checked against it.
        /// </summary>
        public readonly bool IsVersion;

        /// <summary>
        /// The converter between the member type and the provider value type (null if the provider can read / write the member type directly)
        /// </summary>
        public readonly IDbValueConverter Converter;

        /// <summary>
        /// The stored bytes only mean something to the client (compressed / serialized / encrypted with a random nonce: [DbBinary] with a
        /// compressor, [DbBlob], [DbProtect]): the server can't compare, order, index, filter or search them (IS NULL works).
        /// </summary>
        public bool IsOpaque => Converter is IDbCodec { Opaque: true };

        /// <summary>
        /// Equal values are equal stored bytes but their order means nothing (an uncompressed String with [DbBinary], [DbProtect(Find = true)]):
        /// only == / != / Contains (IN) against a value work on the server.
        /// </summary>
        public bool IsEqualityOnly => Converter is IDbCodec { EqualityOnly: true };

        /// <summary>
        /// [DbProtect]: the stored value is encrypted
        /// </summary>
        public bool IsProtected => Converter is IDbProtectable { Protected: true };

        /// <summary>
        /// The stored bytes start with the one byte header of <see cref="DbBinaryHeader"/> (empty / uncompressed / the compressor)
        /// </summary>
        public bool HasBinaryHeader => Converter is IDbCodec { Headered: true };

        /// <summary>
        /// For <see cref="DbMember{TRow, TValue}"/> only.
        /// </summary>
        protected DbMember(MemberInfo info, Type type, String column, int index, in DbColumnType dbType)
        {
            Info = info;
            Type = type;
            Name = info.Name;
            Column = column;
            Index = index;
            DbType = dbType;
        }

        internal DbMember(MemberInfo info, Type type, String column, int index, in DbColumnType dbType, DbMemberFlags flags, IDbValueConverter converter)
            : this(info, type, column, index, dbType)
        {
            Flags = flags;
            IsNullable = (flags & DbMemberFlags.Nullable) != 0;
            IsKey = (flags & DbMemberFlags.Key) != 0;
            IsAutoIncrement = (flags & DbMemberFlags.AutoIncrement) != 0;
            IsComputed = (flags & DbMemberFlags.Computed) != 0;
            IsVersion = (flags & DbMemberFlags.Version) != 0;
            Converter = converter;
        }

        /// <summary>
        /// All flags of the member
        /// </summary>
        internal readonly DbMemberFlags Flags;

        /// <summary>
        /// The member can be assigned after construction (a writable field, a setter or init)
        /// </summary>
        internal bool IsSettable => (Flags & DbMemberFlags.Settable) != 0;

        /// <summary>
        /// The member type without Nullable&lt;T&gt;
        /// </summary>
        internal Type UnderlyingType => Nullable.GetUnderlyingType(Type) ?? Type;

        /// <summary>
        /// The CLR default of the member type is a "not set" value (value types only)
        /// </summary>
        internal abstract bool IsDefault(Object row);

#if DEBUG
        /// <summary>
        /// Debug only: index, member, column, type and flags
        /// </summary>
        public override String ToString() => String.Concat("#", Index.ToString(), " ", Name, Column == Name ? "" : String.Concat(" (", Column, ")"), " : ", Type.Name, " ", DbType.ToText(), " ", Flags.ToString());
#endif//DEBUG

        /// <summary>
        /// Boxing getter, ONLY for slow paths (debug output, schema tools, DataTable export). Hot paths use the typed <see cref="DbMember{TRow, TValue}"/> accessors or generated code.
        /// </summary>
        public abstract Object GetBoxed(Object row);

        /// <summary>
        /// Boxing setter, ONLY for slow paths.
        /// </summary>
        public abstract void SetBoxed(Object row, Object value);
    }

    /// <summary>
    /// A typed member accessor, getters / setters are compiled once per member (DynamicMethod / Expression.Compile, field access is emitted directly so no property needs to exist).
    /// Rows are passed by ref so struct rows are supported without copies.
    /// </summary>
    /// <typeparam name="TRow">The row type</typeparam>
    /// <typeparam name="TValue">The member type</typeparam>
    public sealed class DbMember<TRow, TValue> : DbMember
    {
        /// <summary>
        /// Read the member of a row (by ref: no struct copy).
        /// </summary>
        public delegate TValue Getter(ref TRow row);
        /// <summary>
        /// Write the member of a row (by ref: works on struct rows).
        /// </summary>
        public delegate void Setter(ref TRow row, TValue value);

        /// <summary>
        /// The compiled getter (no boxing).
        /// </summary>
        public readonly Getter Get;
        /// <summary>
        /// The compiled setter (no boxing). For a read only member filled by the constructor it is the constructor path's concern, not a setter.
        /// </summary>
        public readonly Setter Set;

        internal DbMember(MemberInfo info, String column, int index, in DbColumnType dbType, Getter get, Setter set, DbMemberFlags flags = DbMemberFlags.None, IDbValueConverter converter = null)
            : base(info, typeof(TValue), column, index, dbType, flags, converter)
        {
            Get = get;
            Set = set;
        }

        /// <inheritdoc/>
        public override Object GetBoxed(Object row)
        {
            var r = (TRow)row;
            return Get(ref r);
        }

        /// <inheritdoc/>
        public override void SetBoxed(Object row, Object value)
        {
            var v = value == null ? default : (TValue)value;
            if (typeof(TRow).IsValueType || Set == null)
            {
                // a boxed struct (or a read only member): reflection writes into the box itself (slow path only)
                switch (Info)
                {
                    case FieldInfo f:
                        f.SetValue(row, v);
                        return;
                    case PropertyInfo p when p.CanWrite:
                        p.SetValue(row, v);
                        return;
                }
                throw new DbUsageException(String.Concat("Member ", Name, " of ", typeof(TRow).Name, " can't be assigned"), DbUsageRule.ImmutableRow);
            }
            var r = (TRow)row;
            Set(ref r, v);
        }

        internal override bool IsDefault(Object row)
        {
            var r = (TRow)row;
            return System.Collections.Generic.EqualityComparer<TValue>.Default.Equals(Get(ref r), default);
        }
    }

    /// <summary>
    /// Member flags (what the attributes and the type say about a member)
    /// </summary>
    [Flags]
    internal enum DbMemberFlags
    {
        None = 0,
        Nullable = 1,
        Key = 2,
        AutoIncrement = 4,
        Computed = 8,
        Version = 16,
        Settable = 32,
        Sensitive = 64,
        Constructor = 128,
    }

    /// <summary>
    /// A set of members (columns) of a row type, a fixed size bit set (no allocations when combining).
    /// Used for partial updates, partial selects, "columns that differ" etc.
    /// Up to 128 columns inline, larger types use an extra array (rare).
    /// </summary>
    /// <remarks>
    /// An immutable value (copy it freely, it is compared by value). Bit i = <see cref="DbMember.Index"/> i of the type's <see cref="DbTypeMap"/>, so a
    /// set only makes sense for one row type. Get one from <see cref="DbTypeMap.AllColumns"/>, <see cref="DbTypeMap.ResolveSet"/> or
    /// <see cref="DbColumns{T}.Of"/>; for a hot path keep it in a <c>static readonly</c> field (resolved once). Thread safe.
    /// </remarks>
    public readonly struct DbColumnSet : IEquatable<DbColumnSet>
    {
        readonly UInt64 Lo;
        readonly UInt64 Hi;
        readonly UInt64[] More;

        DbColumnSet(UInt64 lo, UInt64 hi, UInt64[] more)
        {
            Lo = lo;
            Hi = hi;
            More = more;
        }

        /// <summary>
        /// True if the member with this <see cref="DbMember.Index"/> is in the set.
        /// </summary>
        public bool Contains(int memberIndex)
        {
            if (memberIndex < 64)
                return memberIndex >= 0 && (Lo & (1UL << memberIndex)) != 0;
            if (memberIndex < 128)
                return (Hi & (1UL << (memberIndex - 64))) != 0;
            var m = More;
            var w = (memberIndex - 128) >> 6;
            return m != null && w < m.Length && (m[w] & (1UL << (memberIndex & 63))) != 0;
        }

        /// <summary>
        /// A copy of the set with the member added.
        /// </summary>
        public DbColumnSet With(int memberIndex)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(memberIndex);
            if (memberIndex < 64)
                return new DbColumnSet(Lo | (1UL << memberIndex), Hi, More);
            if (memberIndex < 128)
                return new DbColumnSet(Lo, Hi | (1UL << (memberIndex - 64)), More);
            var w = (memberIndex - 128) >> 6;
            var o = More;
            var m = new UInt64[Math.Max(w + 1, o?.Length ?? 0)];
            o?.CopyTo(m, 0);
            m[w] |= 1UL << (memberIndex & 63);
            return new DbColumnSet(Lo, Hi, m);
        }

        /// <summary>
        /// A copy of the set without the member.
        /// </summary>
        public DbColumnSet Without(int memberIndex)
        {
            if (!Contains(memberIndex))
                return this;
            if (memberIndex < 64)
                return new DbColumnSet(Lo & ~(1UL << memberIndex), Hi, More);
            if (memberIndex < 128)
                return new DbColumnSet(Lo, Hi & ~(1UL << (memberIndex - 64)), More);
            var m = (UInt64[])More.Clone();
            m[(memberIndex - 128) >> 6] &= ~(1UL << (memberIndex & 63));
            return new DbColumnSet(Lo, Hi, m);
        }

        /// <summary>
        /// Number of members in the set.
        /// </summary>
        public int Count
        {
            get
            {
                var c = System.Numerics.BitOperations.PopCount(Lo) + System.Numerics.BitOperations.PopCount(Hi);
                var m = More;
                if (m != null)
                    foreach (var x in m)
                        c += System.Numerics.BitOperations.PopCount(x);
                return c;
            }
        }

        /// <summary>
        /// True when the set has no members.
        /// </summary>
        public bool IsEmpty => Count == 0;

        /// <summary>
        /// Union of two sets.
        /// </summary>
        public static DbColumnSet operator |(in DbColumnSet a, in DbColumnSet b) => new DbColumnSet(a.Lo | b.Lo, a.Hi | b.Hi, Combine(a.More, b.More, true));
        /// <summary>
        /// Intersection of two sets.
        /// </summary>
        public static DbColumnSet operator &(in DbColumnSet a, in DbColumnSet b) => new DbColumnSet(a.Lo & b.Lo, a.Hi & b.Hi, Combine(a.More, b.More, false));

        static UInt64[] Combine(UInt64[] a, UInt64[] b, bool or)
        {
            if (a == null && b == null)
                return null;
            var n = Math.Max(a?.Length ?? 0, b?.Length ?? 0);
            var r = new UInt64[n];
            for (var i = 0; i < n; ++i)
            {
                var x = a != null && i < a.Length ? a[i] : 0;
                var y = b != null && i < b.Length ? b[i] : 0;
                r[i] = or ? x | y : x & y;
            }
            return r;
        }

        /// <summary>
        /// Same members.
        /// </summary>
        public bool Equals(DbColumnSet other)
        {
            if (Lo != other.Lo || Hi != other.Hi)
                return false;
            var a = More;
            var b = other.More;
            var n = Math.Max(a?.Length ?? 0, b?.Length ?? 0);
            for (var i = 0; i < n; ++i)
            {
                var x = a != null && i < a.Length ? a[i] : 0;
                var y = b != null && i < b.Length ? b[i] : 0;
                if (x != y)
                    return false;
            }
            return true;
        }

        /// <inheritdoc/>
        public override bool Equals(object obj) => obj is DbColumnSet o && Equals(o);

        /// <inheritdoc/>
        public override int GetHashCode()
        {
            var h = Hash64();
            return (int)(h ^ (h >> 32));
        }

        /// <summary>
        /// A 64 bit hash of the content (statement shape keys)
        /// </summary>
        internal UInt64 Hash64()
        {
            var h = (Lo * 0x9E3779B97F4A7C15UL) ^ (Hi * 0xC2B2AE3D27D4EB4FUL);
            var m = More;
            if (m != null)
                foreach (var x in m)
                    if (x != 0)
                        h = (h ^ x) * 0x100000001B3UL;
            return h;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the member indices in the set
        /// </summary>
        public override String ToString()
        {
            var sb = new System.Text.StringBuilder("{");
            var max = 128 + (More?.Length ?? 0) * 64;
            for (var i = 0; i < max; ++i)
                if (Contains(i))
                    sb.Append(sb.Length > 1 ? ", " : "").Append(i);
            return sb.Append('}').ToString();
        }
#endif//DEBUG
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// Column sets resolved once (keep them in static readonly fields for hot paths)
    /// </summary>
    public static class DbColumns<T>
    {
        /// <summary>
        /// Resolve a member selector (<c>x => new { x.A, x.B }</c> or <c>x => x.A</c>) to a <see cref="DbColumnSet"/>. Throws <see cref="DbTranslationException"/>
        /// at the call for a member that is not mapped (so a static field fails at type initialization, not on the hot path).
        /// </summary>
        public static DbColumnSet Of<TCols>(System.Linq.Expressions.Expression<Func<T, TCols>> columns) => DbTypeMap<T>.Instance.ResolveSet(columns);
    }
}
