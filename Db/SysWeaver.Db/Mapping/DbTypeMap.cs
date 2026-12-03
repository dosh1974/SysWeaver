using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq.Expressions;
using System.Reflection;

namespace SysWeaver.Db
{
    /// <summary>
    /// Provider neutral metadata of a row type (members, keys, attributes), built once per type by reflection.
    ///
    /// This is the "code" view only. A <see cref="DbTableDef"/> = DbTypeMap + per table options + provider refinements,
    /// so one type can back many tables with different definitions (partitioning, row format, data directories).
    ///
    /// Member discovery:
    /// - Public instance fields and properties with get + set (or init), base classes first (declaration order), [DbOrder] overrides.
    /// - READ ONLY members (readonly fields, get-only properties) are columns too WHEN the construction constructor has a parameter for them
    ///   (matched by name, case insensitive, same type): records, primary constructors, immutable classes and structs. A get-only property
    ///   without a matching parameter is computed, not a column (as before). [DbIgnore] / [DbColumn] override both rules.
    ///   A PUBLIC readonly field or get-only AUTO property (it has a backing field: data) that is dropped because no parameter matches logs a
    ///   warning naming it when the type is first mapped (no silent data loss); computed properties (no backing field) don't warn.
    ///
    /// Construction (how a row is created when reading), chosen once per type:
    /// 1. [DbConstructor] on a constructor, else
    /// 2. a public parameterless constructor: new T(), then members are assigned (the fastest path, and the only one that allows REUSING an
    ///    instance: TryFirstAsync(into), cursors, DbRowBuffer, DbAccumulator need settable members), else
    /// 3. the public constructor whose parameters ALL match columns, with the most parameters (records: the primary constructor).
    ///    Members not covered by the constructor but settable / init are assigned after it. Columns missing from a result: default(T) arguments.
    /// The compiled reader calls the constructor directly (no reflection, no boxing): new T(r.GetFieldValue&lt;long&gt;(0), r.GetFieldValue&lt;String&gt;(1), ...).
    /// Types that can't be constructed (no usable constructor) throw <see cref="DbDefinitionException"/> when bound, naming the members that couldn't be matched.
    /// Writes only read members, so they work with any of these types.
    /// - Attributes are read with inherit: true (a subclass doesn't have to repeat the attributes of its base).
    /// - An OBJECT member (no primitive, no binary data: a class, list, array, Half ...) is a column only when an attribute says how it is stored
    ///   ([DbJson], [DbBlob], [DbConverter], [DbType]); binary data (byte[], Memory, ReadOnlyMemory) is always one, compressed by default ([DbBinary]).
    /// - Interface types: a map for an interface has members but no table definition, it's used for views (DbTable&lt;T&gt;.As&lt;TView&gt;()).
    /// </summary>
    /// <remarks>
    /// Lifetime: one per row type for the life of the process (cached statically, types are finite; built lazily on first use by reflection and
    /// runtime compiled accessors). Thread safe and immutable once built. It does not depend on a database or provider: the provider specific part
    /// (actual types, converters) lives in <see cref="DbTable.Bindings"/>. Relation: <see cref="DbMember"/> are its elements, <see cref="DbColumnSet"/>
    /// selects some of them, <see cref="DbTableDef"/> combines it with table options, <see cref="DbRowReader{T}"/> reads rows with it.
    /// </remarks>
    public abstract class DbTypeMap
    {
        /// <summary>
        /// The mapped row type.
        /// </summary>
        public readonly Type Type;

        /// <summary>
        /// All mapped members in column order
        /// </summary>
        public abstract IReadOnlyList<DbMember> Members { get; }

        /// <summary>
        /// Primary key members in key order (may be empty)
        /// </summary>
        public abstract IReadOnlyList<DbMember> Key { get; }

        /// <summary>
        /// The auto increment member (or null)
        /// </summary>
        public abstract DbMember Identity { get; }

        /// <summary>
        /// Every mapped column.
        /// </summary>
        public abstract DbColumnSet AllColumns { get; }
        /// <summary>
        /// The primary key columns.
        /// </summary>
        public abstract DbColumnSet KeyColumns { get; }
        /// <summary>
        /// All columns except the key, identity and computed ones (the default "update" set)
        /// </summary>
        public abstract DbColumnSet ValueColumns { get; }
        /// <summary>
        /// All columns written on insert (all except identity and computed)
        /// </summary>
        public abstract DbColumnSet InsertColumns { get; }

        /// <summary>
        /// Find a member by code name or column name (case insensitive, span based, no allocation). Returns null if not found
        /// (never a default column).
        /// </summary>
        public abstract DbMember Find(ReadOnlySpan<char> name);

        /// <summary>
        /// Resolve a member expression (x => x.Name, also through interfaces / base classes / casts) to a mapped member.
        /// Throws <see cref="DbTranslationException"/> with the expression text if the member isn't mapped.
        /// </summary>
        public abstract DbMember Resolve(LambdaExpression member);

        /// <summary>
        /// Resolve "x => new { x.A, x.B }" or "x => x.A" to a column set (partial updates, partial selects).
        /// The walk only looks at the member nodes of the selector (no compilation, no allocation besides the expression itself).
        /// </summary>
        public abstract DbColumnSet ResolveSet(LambdaExpression members);

        /// <summary>
        /// Table level attributes (indices, partitioning, comment, provider options), used to build the default <see cref="DbTableDef"/>
        /// </summary>
        public abstract IReadOnlyList<Attribute> TableAttributes { get; }

        /// <summary>
        /// For <see cref="DbTypeMap{T}"/> only.
        /// </summary>
        protected DbTypeMap(Type type) => Type = type;

        static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, DbTypeMap> Maps = new();

        /// <summary>
        /// Get the map for a type (cached forever, types are finite)
        /// </summary>
        public static DbTypeMap Get(Type type)
        {
            ArgumentNullException.ThrowIfNull(type);
            if (Maps.TryGetValue(type, out var m))
                return m;
            m = (DbTypeMap)typeof(DbTypeMap<>).MakeGenericType(type).GetProperty(nameof(DbTypeMap<int>.Instance), BindingFlags.Public | BindingFlags.Static).GetValue(null);
            return Maps.GetOrAdd(type, m);
        }

        /// <summary>
        /// Why the type can't be a row type (null = it can): thrown as <see cref="DbDefinitionException"/> when a table of it is bound
        /// </summary>
        internal String Error;

        /// <summary>
        /// The member the error is about (null = the type)
        /// </summary>
        internal String ErrorMember;

        /// <summary>
        /// Public members that look like data but are not mapped (readonly field / get-only auto property without a constructor parameter),
        /// logged once as a warning when the first table of the type is bound
        /// </summary>
        internal IReadOnlyList<String> Warnings = Array.Empty<String>();

        /// <summary>
        /// Throw the definition error of the type, if any
        /// </summary>
        internal void ThrowIfInvalid()
        {
            var e = Error;
            if (e != null)
                throw new DbDefinitionException(e, Type, ErrorMember);
        }

        /// <summary>
        /// Resolve a member of a column selector body, null if the node isn't a member of the row parameter
        /// </summary>
        internal DbMember ResolveNode(Expression e, ParameterExpression row)
        {
            while (e.NodeType == ExpressionType.Convert || e.NodeType == ExpressionType.ConvertChecked || e.NodeType == ExpressionType.TypeAs)
                e = ((UnaryExpression)e).Operand;
            if (e is not MemberExpression me)
                return null;
            var inner = me.Expression;
            while (inner != null && (inner.NodeType == ExpressionType.Convert || inner.NodeType == ExpressionType.TypeAs))
                inner = ((UnaryExpression)inner).Operand;
            if (inner != row)
                return null;
            return Find(me.Member.Name);
        }

        static String NodeText(Expression e) => e?.ToString();

        internal DbMember ResolveImpl(LambdaExpression member)
        {
            ArgumentNullException.ThrowIfNull(member);
            var row = DbLambdaParams.Get(member, 0);
            var m = ResolveNode(member.Body, row);
            if (m != null)
                return m;
            var b = member.Body;
            while (b.NodeType == ExpressionType.Convert || b.NodeType == ExpressionType.ConvertChecked)
                b = ((UnaryExpression)b).Operand;
            var name = (b as MemberExpression)?.Member.Name;
            throw new DbTranslationException(name == null
                ? String.Concat("\"", NodeText(member), "\" is not a member of ", Type.Name)
                : String.Concat("\"", NodeText(member), "\": ", name, " is not a mapped member of ", Type.Name, " (ignored, computed or not public)"), member, name);
        }

        internal DbColumnSet ResolveSetImpl(LambdaExpression members)
        {
            ArgumentNullException.ThrowIfNull(members);
            var row = DbLambdaParams.Get(members, 0);
            var set = default(DbColumnSet);
            var b = members.Body;
            while (b.NodeType == ExpressionType.Convert || b.NodeType == ExpressionType.ConvertChecked)
                b = ((UnaryExpression)b).Operand;
            switch (b)
            {
                case NewExpression ne:
                    {
                        // (IArgumentProvider: the Arguments property makes a collection)
                        var args = (IArgumentProvider)ne;
                        for (var i = 0; i < args.ArgumentCount; ++i)
                            set = set.With(Need(args.GetArgument(i), row, members).Index);
                        return set;
                    }
                case MemberInitExpression mi:
                    foreach (var a in ne_Args(mi))
                        set = set.With(Need(a, row, members).Index);
                    return set;
                case NewArrayExpression na:
                    {
                        var ex = na.Expressions;
                        for (var i = 0; i < ex.Count; ++i)
                            set = set.With(Need(ex[i], row, members).Index);
                        return set;
                    }
            }
            return set.With(Need(b, row, members).Index);
        }

        static IEnumerable<Expression> ne_Args(MemberInitExpression mi)
        {
            foreach (var a in mi.NewExpression.Arguments)
                yield return a;
            foreach (var bi in mi.Bindings)
                if (bi is MemberAssignment ma)
                    yield return ma.Expression;
        }

        DbMember Need(Expression e, ParameterExpression row, LambdaExpression all)
        {
            var m = ResolveNode(e, row);
            if (m != null)
                return m;
            while (e.NodeType == ExpressionType.Convert || e.NodeType == ExpressionType.ConvertChecked)
                e = ((UnaryExpression)e).Operand;
            var name = (e as MemberExpression)?.Member.Name;
            throw new DbTranslationException(String.Concat("\"", NodeText(all), "\": ", name ?? NodeText(e), " is not a mapped member of ", Type.Name), all, name);
        }
    }

    /// <summary>
    /// The typed map, exposes typed accessors and the compiled per row type delegates.
    /// </summary>
    public sealed class DbTypeMap<T> : DbTypeMap
    {
        static readonly DbTypeMap<T> TheInstance = new DbTypeMap<T>();

        /// <summary>
        /// The singleton (static generic cache, no dictionary lookup)
        /// </summary>
        public static DbTypeMap<T> Instance => TheInstance;

        DbMember[] TheMembers = Array.Empty<DbMember>();
        DbMember[] TheKey = Array.Empty<DbMember>();
        DbMember TheIdentity;
        DbColumnSet TheAll, TheKeyCols, TheValue, TheInsert;
        Attribute[] TheTableAttributes = Array.Empty<Attribute>();
        Dictionary<String, DbMember>.AlternateLookup<ReadOnlySpan<char>> Lookup;
        Func<T> TheCreate;
        ConstructorInfo TheConstructor;
        bool Mutable;

        /// <summary>
        /// Some member has a converter (Set values are written in the stored form)
        /// </summary>
        internal bool HasConverters;

        DbTypeMap() : base(typeof(T))
        {
            var lookup = new Dictionary<String, DbMember>(StringComparer.OrdinalIgnoreCase);
            Lookup = lookup.GetAlternateLookup<ReadOnlySpan<char>>();
            try
            {
                Build(lookup);
            }
            catch (Exception ex)
            {
                Error ??= String.Concat("Type ", typeof(T).Name, " can't be mapped: ", ex.Message);
            }
        }

#if DEBUG
        /// <summary>
        /// Debug only: the type, its members, key and construction
        /// </summary>
        public override String ToString() => String.Concat("Map of ", typeof(T).Name, ": ", String.Join(", ", (IEnumerable<DbMember>)TheMembers), TheKey.Length == 0 ? "" : String.Concat(", key ", String.Join("+", (IEnumerable<DbMember>)TheKey)),
            TheConstructor == null ? "" : String.Concat(", ctor(", TheConstructor.GetParameters().Length.ToString(), ")"), Error == null ? "" : String.Concat(", ERROR: ", Error));
#endif//DEBUG

        sealed class Candidate
        {
            public MemberInfo Info;
            public Type Type;
            public bool Settable;
            public bool HasBackingField;
            public int Order = int.MaxValue;
            public int Seq;
        }

        void Build(Dictionary<String, DbMember> lookup)
        {
            var t = typeof(T);
            if (t.IsPrimitive || t == typeof(String) || t.IsArray || t.IsPointer || t.IsEnum || t == typeof(Object) || t == typeof(decimal) || t.IsGenericTypeDefinition
                || (typeof(System.Collections.IEnumerable).IsAssignableFrom(t)))
            {
                Error = String.Concat("Type ", t.Name, " can't be a row type (collections, arrays, strings and primitive types have no columns)");
                return;
            }
            TheTableAttributes = Attribute.GetCustomAttributes(t, true);
            var tableAttrs = new List<Attribute>();
            foreach (var a in TheTableAttributes)
                if (a.GetType().Namespace == typeof(DbTypeMap).Namespace)
                    tableAttrs.Add(a);
            TheTableAttributes = tableAttrs.ToArray();

            // 1. Candidates, base classes first, declaration order (properties then fields per declaring type)
            var hierarchy = new List<Type>();
            if (t.IsInterface)
            {
                foreach (var i in t.GetInterfaces())
                    hierarchy.Add(i);
                hierarchy.Add(t);
            }
            else
            {
                for (var x = t; x != null && x != typeof(Object) && x != typeof(ValueType); x = x.BaseType)
                    hierarchy.Insert(0, x);
            }
            var cands = new List<Candidate>();
            var seen = new HashSet<String>(StringComparer.Ordinal);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var warnings = new List<String>();
            foreach (var x in hierarchy)
            {
                var props = x.GetProperties(flags);
                Array.Sort(props, (a, b) => a.MetadataToken.CompareTo(b.MetadataToken));
                foreach (var p in props)
                {
                    if (p.GetIndexParameters().Length > 0 || p.GetMethod == null)
                        continue;
                    if (Attribute.IsDefined(p, typeof(DbIgnoreAttribute), true))
                        continue;
                    var isPublic = p.GetMethod.IsPublic;
                    if (!isPublic && !Attribute.IsDefined(p, typeof(DbColumnAttribute), true))
                        continue;
                    if (!seen.Add(p.Name))
                        continue;
                    var backing = x.GetField(String.Concat("<", p.Name, ">k__BackingField"), flags) != null;
                    cands.Add(new Candidate { Info = p, Type = p.PropertyType, Settable = p.SetMethod != null, HasBackingField = backing || t.IsInterface });
                }
                if (x.IsInterface)
                    continue;
                var fields = x.GetFields(flags);
                Array.Sort(fields, (a, b) => a.MetadataToken.CompareTo(b.MetadataToken));
                foreach (var f in fields)
                {
                    if (f.IsLiteral || f.IsStatic || f.Name.StartsWith('<'))
                        continue;
                    if (Attribute.IsDefined(f, typeof(DbIgnoreAttribute), true))
                        continue;
                    if (!f.IsPublic && !Attribute.IsDefined(f, typeof(DbColumnAttribute), true))
                        continue;
                    if (!seen.Add(f.Name))
                        continue;
                    cands.Add(new Candidate { Info = f, Type = f.FieldType, Settable = !f.IsInitOnly, HasBackingField = true });
                }
            }
            for (var i = 0; i < cands.Count; ++i)
            {
                var c = cands[i];
                c.Seq = i;
                var o = (DbOrderAttribute)Attribute.GetCustomAttribute(c.Info, typeof(DbOrderAttribute), true);
                if (o != null)
                    c.Order = o.Order;
            }

            // 2. Construction
            ConstructorInfo ctor = null;
            var useDefault = false;
            if (!t.IsInterface && !t.IsAbstract)
            {
                var all = t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                foreach (var c in all)
                    if (c.IsDefined(typeof(DbConstructorAttribute), false))
                    {
                        ctor = c;
                        break;
                    }
                if (ctor == null)
                {
                    var pl = t.GetConstructor(BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes);
                    if (pl != null)
                        useDefault = true;
                    else
                    {
                        String unmatched = null;
                        foreach (var c in all)
                        {
                            if (!c.IsPublic)
                                continue;
                            var ps = c.GetParameters();
                            String bad = null;
                            foreach (var p in ps)
                                if (MatchParam(cands, p) == null)
                                {
                                    bad = p.Name;
                                    break;
                                }
                            if (bad != null)
                            {
                                unmatched ??= bad;
                                continue;
                            }
                            if (ctor == null || ps.Length > ctor.GetParameters().Length)
                                ctor = c;
                        }
                        if (ctor == null)
                        {
                            if (t.IsValueType)
                                useDefault = true;
                            else
                            {
                                Error = unmatched == null
                                    ? String.Concat("Type ", t.Name, " has no usable constructor (a public parameterless one, one marked [DbConstructor], or one whose parameters all match members)")
                                    : String.Concat("Type ", t.Name, " has no usable constructor: parameter \"", unmatched, "\" doesn't match a member (name and type), add [DbConstructor] or a parameterless constructor");
                                ErrorMember = unmatched;
                            }
                        }
                    }
                }
            }

            // 3. Members: settable ones plus readonly ones filled by the constructor
            var ctorParams = ctor?.GetParameters();
            var mapped = new List<Candidate>();
            foreach (var c in cands)
            {
                var inCtor = false;
                if (ctorParams != null)
                    foreach (var p in ctorParams)
                        if (String.Equals(p.Name, c.Info.Name, StringComparison.OrdinalIgnoreCase) && SameType(p.ParameterType, c.Type))
                        {
                            inCtor = true;
                            break;
                        }
                // an object (no primitive, no binary data) is a column only when an attribute says how it is stored ([DbJson], [DbBlob] ...)
                if (!DbMapping.IsColumn(c.Info, c.Type))
                    continue;
                if (c.Settable || inCtor || Attribute.IsDefined(c.Info, typeof(DbColumnAttribute), true))
                    mapped.Add(c);
                else if (c.HasBackingField && IsPublic(c.Info))
                    warnings.Add(String.Concat(t.Name, ".", c.Info.Name, " is read only and has no constructor parameter: not mapped (add [DbIgnore] to state it)"));
            }
            mapped.Sort((a, b) =>
            {
                var r = a.Order.CompareTo(b.Order);
                return r != 0 ? r : a.Seq.CompareTo(b.Seq);
            });
            Warnings = warnings;

            // 4. Members with accessors and types
            var nctx = new NullabilityInfoContext();
            var members = new DbMember[mapped.Count];
            var keys = new List<(DbMember M, int Order)>();
            var columns = new Dictionary<String, DbMember>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < members.Length; ++i)
            {
                var c = mapped[i];
                var info = c.Info;
                var colAttr = (DbColumnAttribute)Attribute.GetCustomAttribute(info, typeof(DbColumnAttribute), true);
                var column = String.IsNullOrEmpty(colAttr?.Name) ? info.Name : colAttr.Name;
                var dbType = DbMapping.Default(info, c.Type);
                var f = DbMemberFlags.None;
                if (c.Settable)
                    f |= DbMemberFlags.Settable;
                var key = (DbKeyAttribute)Attribute.GetCustomAttribute(info, typeof(DbKeyAttribute), true);
                // primary key columns are NOT NULL on every server (a String key without [DbNotNull] too)
                if (key == null && DbMapping.IsNullable(info, c.Type, nctx))
                    f |= DbMemberFlags.Nullable;
                if (Attribute.IsDefined(info, typeof(DbAutoIncrementAttribute), true))
                    f |= DbMemberFlags.AutoIncrement;
                if (Attribute.IsDefined(info, typeof(DbComputedAttribute), true))
                    f |= DbMemberFlags.Computed;
                if (Attribute.IsDefined(info, typeof(DbVersionAttribute), true))
                    f |= DbMemberFlags.Version;
                if (Attribute.IsDefined(info, typeof(DbSensitiveAttribute), true) || Attribute.IsDefined(info, typeof(DbProtectAttribute), true))
                    f |= DbMemberFlags.Sensitive;
                if (key != null)
                    keys.Add((null, key.Order));
                var m = (DbMember)MakeMemberMethod.MakeGenericMethod(c.Type).Invoke(null, [info, column, i, dbType, f | (key != null ? DbMemberFlags.Key : 0)]);
                if (key != null)
                    keys[^1] = (m, key.Order);
                members[i] = m;
                if (!columns.TryAdd(column, m))
                {
                    Error ??= String.Concat("Type ", t.Name, ": members ", columns[column].Name, " and ", m.Name, " both map to column \"", column, "\"");
                    ErrorMember ??= m.Name;
                }
                lookup.TryAdd(m.Name, m);
            }
            foreach (var m in members)
                lookup.TryAdd(m.Column, m);
            TheMembers = members;
            foreach (var m in members)
                HasConverters |= m.Converter != null;

            // 5. Key and identity
            if (keys.Count == 0)
            {
                foreach (var m in members)
                    if (String.Equals(m.Name, "Id", StringComparison.OrdinalIgnoreCase))
                    {
                        var nm = (DbMember)MakeMemberMethod.MakeGenericMethod(m.Type).Invoke(null, [m.Info, m.Column, m.Index, m.DbType, (m.Flags | DbMemberFlags.Key) & ~DbMemberFlags.Nullable]);
                        members[m.Index] = nm;
                        lookup[nm.Name] = nm;
                        lookup[nm.Column] = nm;
                        keys.Add((nm, 0));
                        break;
                    }
            }
            keys.Sort((a, b) =>
            {
                var r = a.Order.CompareTo(b.Order);
                return r != 0 ? r : a.M.Index.CompareTo(b.M.Index);
            });
            TheKey = new DbMember[keys.Count];
            for (var i = 0; i < keys.Count; ++i)
                TheKey[i] = keys[i].M;
            foreach (var m in members)
            {
                if (!m.IsAutoIncrement)
                    continue;
                if (TheIdentity != null)
                {
                    Error ??= String.Concat("Type ", t.Name, ": only one member can be [DbAutoIncrement], found ", TheIdentity.Name, " and ", m.Name);
                    ErrorMember ??= m.Name;
                    continue;
                }
                if (!DbMapping.IsInteger(m.UnderlyingType))
                {
                    Error ??= String.Concat("Type ", t.Name, ": the [DbAutoIncrement] member ", m.Name, " must be an integer, not ", m.Type.Name);
                    ErrorMember ??= m.Name;
                }
                TheIdentity = m;
            }

            // 6. Column sets
            var allSet = default(DbColumnSet);
            var keySet = default(DbColumnSet);
            var valueSet = default(DbColumnSet);
            var insertSet = default(DbColumnSet);
            var mutable = true;
            foreach (var m in members)
            {
                allSet = allSet.With(m.Index);
                if (m.IsKey)
                    keySet = keySet.With(m.Index);
                if (!m.IsComputed && !m.IsAutoIncrement)
                {
                    insertSet = insertSet.With(m.Index);
                    if (!m.IsKey)
                        valueSet = valueSet.With(m.Index);
                }
                if (!m.IsSettable)
                    mutable = false;
            }
            TheAll = allSet;
            TheKeyCols = keySet;
            TheValue = valueSet;
            TheInsert = insertSet;
            TheConstructor = ctor;
            Mutable = mutable && ctor == null && !t.IsInterface && !t.IsAbstract;
            if (useDefault && ctor == null && !t.IsInterface && !t.IsAbstract)
                TheCreate = Expression.Lambda<Func<T>>(Expression.New(t)).Compile();
            else if (ctor != null && ctor.GetParameters().Length == 0)
            {
                TheCreate = Expression.Lambda<Func<T>>(Expression.New(ctor)).Compile();
                TheConstructor = null;
                Mutable = mutable;
            }
        }

        static bool IsPublic(MemberInfo m) => m switch
        {
            FieldInfo f => f.IsPublic,
            PropertyInfo p => p.GetMethod?.IsPublic == true,
            _ => false,
        };

        static bool SameType(Type a, Type b) => a == b || (a.IsByRef && a.GetElementType() == b);

        static Candidate MatchParam(List<Candidate> cands, ParameterInfo p)
        {
            foreach (var c in cands)
                if (String.Equals(p.Name, c.Info.Name, StringComparison.OrdinalIgnoreCase) && SameType(p.ParameterType, c.Type))
                    return c;
            return null;
        }

        static MethodInfo MakeMemberMethod => typeof(DbTypeMap<T>).GetMethod(nameof(MakeMember), BindingFlags.NonPublic | BindingFlags.Static);

        static DbMember MakeMember<TValue>(MemberInfo info, String column, int index, DbColumnType dbType, DbMemberFlags flags)
        {
            var row = Expression.Parameter(typeof(T).MakeByRefType(), "row");
            Expression access = info is FieldInfo fi ? Expression.Field(row, fi) : Expression.Property(row, (PropertyInfo)info);
            var get = Expression.Lambda<DbMember<T, TValue>.Getter>(access, row).Compile();
            DbMember<T, TValue>.Setter set = null;
            var canWrite = info is FieldInfo f2 ? !f2.IsInitOnly : ((PropertyInfo)info).SetMethod != null;
            if (canWrite)
            {
                var v = Expression.Parameter(typeof(TValue), "value");
                set = Expression.Lambda<DbMember<T, TValue>.Setter>(Expression.Assign(access, v), row, v).Compile();
            }
            IDbValueConverter conv = null;
            if ((Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue)) == typeof(Guid))
            {
                var ga = (DbGuidAttribute)Attribute.GetCustomAttribute(info, typeof(DbGuidAttribute), true);
                if (ga != null && ga.Format != DbGuidFormat.Rfc4122)
                    conv = DbGuidBytesConverter.Of(ga.Format);
            }
            conv = DbMapping.Codec(info, typeof(TValue), dbType, conv);
            return new DbMember<T, TValue>(info, column, index, dbType, get, set, flags, conv);
        }

        /// <inheritdoc/>
        public override IReadOnlyList<DbMember> Members => TheMembers;
        /// <inheritdoc/>
        public override IReadOnlyList<DbMember> Key => TheKey;
        /// <inheritdoc/>
        public override DbMember Identity => TheIdentity;
        /// <inheritdoc/>
        public override DbColumnSet AllColumns => TheAll;
        /// <inheritdoc/>
        public override DbColumnSet KeyColumns => TheKeyCols;
        /// <inheritdoc/>
        public override DbColumnSet ValueColumns => TheValue;
        /// <inheritdoc/>
        public override DbColumnSet InsertColumns => TheInsert;
        /// <inheritdoc/>
        public override DbMember Find(ReadOnlySpan<char> name) => Lookup.TryGetValue(name, out var m) ? m : null;
        /// <inheritdoc/>
        public override DbMember Resolve(LambdaExpression member) => ResolveImpl(member);
        /// <inheritdoc/>
        public override DbColumnSet ResolveSet(LambdaExpression members) => ResolveSetImpl(members);
        /// <inheritdoc/>
        public override IReadOnlyList<Attribute> TableAttributes => TheTableAttributes;

        /// <summary>
        /// Create a new row with the parameterless constructor, null when the type is only constructible through a constructor with parameters
        /// (then the row readers call that constructor, and APIs that reuse an instance throw <see cref="DbUsageException"/>
        /// (<see cref="DbUsageRule.ImmutableRow"/>) at bind: "DbProduct is immutable, use ...")
        /// </summary>
        public Func<T> Create => TheCreate;

        /// <summary>
        /// The constructor used for reading (null = parameterless + member assignment), and whether instances can be reused (all mapped members settable)
        /// </summary>
        public ConstructorInfo Constructor => TheConstructor;
        /// <summary>
        /// True when every mapped member is settable, so an instance can be REUSED (<c>TryFirstAsync(into)</c>, cursors, <see cref="DbRowBuffer{T}"/>,
        /// <see cref="DbAccumulator{TKey, T}"/>). False for records / immutable types that are only built through their constructor.
        /// </summary>
        public bool IsMutable => Mutable;

        /// <summary>
        /// Typed member by index
        /// </summary>
        internal DbMember<T, TValue> Member<TValue>(int index) => (DbMember<T, TValue>)TheMembers[index];

        /// <summary>
        /// Get a materializer for a result set layout, compiled once per (provider, layout) and cached.
        /// The layout is the list of (column name, provider field type) of the reader, mapped to members by name (case insensitive).
        /// Columns not mapped to a member are skipped, members not in the result keep their default value.
        /// "offset" support: the materializer can start at any ordinal (raw SQL joins: SELECT a.*, b.* -> read A at 0, B at A's column count).
        /// DBNull is read as null for reference members.
        /// </summary>
        /// <remarks>Compiled per call: the execution pipeline caches the result on the statement (one per layout), cache it yourself when you
        /// read many results of the same layout through this method.</remarks>
        public DbRowReader<T> GetReader(DbDataReader reader, int offset = 0, int count = -1)
        {
            ArgumentNullException.ThrowIfNull(reader);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            return DbMaterializer<T>.Build(reader, offset, count < 0 ? reader.FieldCount - offset : count, null, null);
        }
    }

    /// <summary>
    /// The provider neutral default type mapping of members (attributes + CLR type), refined by DbDialect.MapType per provider
    /// </summary>
    internal static partial class DbMapping
    {
        /// <summary>
        /// Default string length (VARCHAR(255) / varchar(255))
        /// </summary>
        public const int DefaultStringLength = 255;

        public static bool IsInteger(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t.IsEnum)
                return false;
            switch (Type.GetTypeCode(t))
            {
                case TypeCode.SByte:
                case TypeCode.Byte:
                case TypeCode.Int16:
                case TypeCode.UInt16:
                case TypeCode.Int32:
                case TypeCode.UInt32:
                case TypeCode.Int64:
                case TypeCode.UInt64:
                    return true;
            }
            return false;
        }

        public static bool IsNullable(MemberInfo info, Type type, NullabilityInfoContext ctx)
        {
            if (Attribute.IsDefined(info, typeof(DbNotNullAttribute), true))
                return false;
            var n = (DbNullAttribute)Attribute.GetCustomAttribute(info, typeof(DbNullAttribute), true);
            if (n != null)
                return n.IsNullable;
            if (type.IsValueType)
                return Nullable.GetUnderlyingType(type) != null;
            try
            {
                var ni = info switch
                {
                    PropertyInfo p => ctx.Create(p),
                    FieldInfo f => ctx.Create(f),
                    _ => null,
                };
                if (ni != null && ni.ReadState == NullabilityState.NotNull)
                    return false;
            }
            catch (Exception)
            {
            }
            return true;
        }

        /// <summary>
        /// The kind of an integer CLR type (0 = not an integer)
        /// </summary>
        public static DbTypeKind IntegerKind(Type t) => Type.GetTypeCode(t) switch
        {
            TypeCode.SByte => DbTypeKind.Int8,
            TypeCode.Byte => DbTypeKind.UInt8,
            TypeCode.Int16 => DbTypeKind.Int16,
            TypeCode.UInt16 => DbTypeKind.UInt16,
            TypeCode.Int32 => DbTypeKind.Int32,
            TypeCode.UInt32 => DbTypeKind.UInt32,
            TypeCode.Int64 => DbTypeKind.Int64,
            TypeCode.UInt64 => DbTypeKind.UInt64,
            _ => DbTypeKind.Default,
        };

        /// <summary>
        /// The provider neutral type of a CLR type without attributes (also used for parameters of expressions)
        /// </summary>
        public static DbColumnType OfClr(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t.IsEnum)
                return new DbColumnType(IntegerKind(Enum.GetUnderlyingType(t)));
            if (t == typeof(String))
                return new DbColumnType(DbTypeKind.String, DefaultStringLength);
            if (DbJson.IsBinaryType(t))
                return new DbColumnType(DbTypeKind.Blob);
            if (t == typeof(bool))
                return new DbColumnType(DbTypeKind.Bool);
            var ik = IntegerKind(t);
            if (ik != DbTypeKind.Default)
                return new DbColumnType(ik);
            if (t == typeof(float))
                return new DbColumnType(DbTypeKind.Float32);
            if (t == typeof(double))
                return new DbColumnType(DbTypeKind.Float64);
            if (t == typeof(decimal))
                return new DbColumnType(DbTypeKind.Decimal, 0, 19, 4);
            if (t == typeof(DateTime))
                return new DbColumnType(DbTypeKind.DateTime, 0, 6);
            if (t == typeof(DateTimeOffset))
                return new DbColumnType(DbTypeKind.DateTimeOffset, 0, 6);
            if (t == typeof(DateOnly))
                return new DbColumnType(DbTypeKind.Date);
            if (t == typeof(TimeOnly))
                return new DbColumnType(DbTypeKind.Time, 0, 6);
            if (t == typeof(TimeSpan))
                return new DbColumnType(DbTypeKind.TimeSpan);
            if (t == typeof(Guid))
                return new DbColumnType(DbTypeKind.Guid);
            if (t == typeof(char))
                return new DbColumnType(DbTypeKind.FixedString, 1);
            return new DbColumnType(DbTypeKind.Default);
        }

        /// <summary>
        /// The type wanted by code for a member: attributes, else the CLR default (provider specific [DbType] variants are applied per table)
        /// </summary>
        public static DbColumnType Default(MemberInfo info, Type type)
        {
            var t = Nullable.GetUnderlyingType(type) ?? type;
            var len = (DbLengthAttribute)Attribute.GetCustomAttribute(info, typeof(DbLengthAttribute), true);
            var prec = (DbPrecisionAttribute)Attribute.GetCustomAttribute(info, typeof(DbPrecisionAttribute), true);
            var text = (DbTextAttribute)Attribute.GetCustomAttribute(info, typeof(DbTextAttribute), true);
            var opts = text?.Options ?? DbTextOptions.None;
            var coll = text?.Collation;
            foreach (DbTypeAttribute ta in Attribute.GetCustomAttributes(info, typeof(DbTypeAttribute), true))
            {
                if (ta.Provider != null)
                    continue;
                if (ta.SqlType != null)
                    return new DbColumnType(DbTypeKind.Custom, Custom: ta.SqlType);
                if (ta.Kind != DbTypeKind.Default)
                    return Facets(ta.Kind, len, prec, opts, coll);
            }
            if ((DbConverterAttribute)Attribute.GetCustomAttribute(info, typeof(DbConverterAttribute), true) is { } conv)
                return ((IDbValueConverter)Activator.CreateInstance(conv.ConverterType)).ColumnType;
            if (Attribute.IsDefined(info, typeof(DbBlobAttribute), true))
                return Binary(len);
            // a String with [DbBinary] / [DbProtect]: its UTF-8 bytes in a binary column (DbStringCodec)
            if (t == typeof(String) && (Attribute.IsDefined(info, typeof(DbBinaryAttribute), true) || Attribute.IsDefined(info, typeof(DbProtectAttribute), true)))
                return Binary(len);
            if (Json(info, t) is { } json)
                return json;
            if (t.IsEnum)
            {
                var ea = (DbEnumAttribute)Attribute.GetCustomAttribute(info, typeof(DbEnumAttribute), true);
                if (ea?.Storage == DbEnumStorage.String)
                    return new DbColumnType(DbTypeKind.String, len?.Length ?? DefaultStringLength, Text: opts, Collation: coll);
                if (ea?.Storage == DbEnumStorage.Native)
                    return new DbColumnType(DbTypeKind.Enum);
                return new DbColumnType(IntegerKind(Enum.GetUnderlyingType(t)));
            }
            if (t == typeof(String) || t == typeof(char))
            {
                if (len == null)
                    return t == typeof(char) ? new DbColumnType(DbTypeKind.FixedString, 1, Text: opts, Collation: coll) : new DbColumnType(DbTypeKind.String, DefaultStringLength, Text: opts, Collation: coll);
                if (len.Length == int.MaxValue)
                    return new DbColumnType(DbTypeKind.Text, int.MaxValue, Text: opts, Collation: coll);
                return new DbColumnType(len.Fixed ? DbTypeKind.FixedString : DbTypeKind.String, len.Length, Text: opts, Collation: coll);
            }
            if (DbJson.IsBinaryType(t))
                return Binary(len, !Attribute.IsDefined(info, typeof(DbComputedAttribute), true));
            if (t == typeof(Guid))
            {
                // A byte layout other than RFC 4122 is 16 bytes in a binary column on every server (MySql BINARY(16), PostgreSql bytea), a
                // native uuid column only holds the RFC 4122 layout
                var ga = (DbGuidAttribute)Attribute.GetCustomAttribute(info, typeof(DbGuidAttribute), true);
                if (ga != null && ga.Format != DbGuidFormat.Rfc4122)
                    return new DbColumnType(DbTypeKind.FixedBinary, 16);
            }
            var d = OfClr(t);
            if (prec != null)
            {
                if (d.Kind == DbTypeKind.Decimal)
                    return d with { Precision = (byte)prec.Precision, Scale = (byte)prec.Scale };
                if (d.Kind == DbTypeKind.DateTime || d.Kind == DbTypeKind.DateTimeOffset || d.Kind == DbTypeKind.Time || d.Kind == DbTypeKind.LocalDateTime)
                    return d with { Precision = (byte)prec.Precision };
            }
            return d;
        }

        static DbColumnType Facets(DbTypeKind kind, DbLengthAttribute len, DbPrecisionAttribute prec, DbTextOptions opts, String coll)
        {
            switch (kind)
            {
                case DbTypeKind.String:
                case DbTypeKind.FixedString:
                case DbTypeKind.Text:
                    return new DbColumnType(kind, len?.Length ?? (kind == DbTypeKind.String ? DefaultStringLength : 0), Text: opts, Collation: coll);
                case DbTypeKind.Binary:
                case DbTypeKind.FixedBinary:
                case DbTypeKind.Blob:
                    return new DbColumnType(kind, len?.Length ?? 0);
                case DbTypeKind.Decimal:
                    return new DbColumnType(kind, 0, (byte)(prec?.Precision ?? 19), (byte)(prec?.Scale ?? 4));
                case DbTypeKind.DateTime:
                case DbTypeKind.LocalDateTime:
                case DbTypeKind.DateTimeOffset:
                case DbTypeKind.Time:
                    return new DbColumnType(kind, 0, (byte)(prec?.Precision ?? 6));
            }
            return new DbColumnType(kind);
        }
    }


    /// <summary>
    /// A compiled row materializer for one result layout.
    /// Generated code per column: row.Member = r.IsDBNull(i) ? default : conv(r.GetFieldValue&lt;TProvider&gt;(i)); (no boxing, no GetValue).
    /// EVERY column read is assigned, NULL included, so a reused instance never keeps a value of a previous row.
    /// Guid on BINARY(16): read with GetBytes into a stack buffer (no byte[] per row). Strings / byte[] members still allocate per value.
    /// </summary>
    /// <remarks>
    /// Lifetime: cached on the statement (one per result layout) and shared by every execution; immutable and thread safe (it holds no reader).
    /// Used by the session internals and by <see cref="DbReader"/>; application code rarely touches it.
    /// </remarks>
    public sealed class DbRowReader<T>
    {
        /// <summary>
        /// Read the current row of <paramref name="reader"/> into <paramref name="row"/> (by ref: struct rows work, class rows are filled in place).
        /// </summary>
        public delegate void ReadDelegate(DbDataReader reader, ref T row);

        /// <summary>
        /// Read the current row into an existing instance
        /// </summary>
        public readonly ReadDelegate Read;

        /// <summary>
        /// Number of reader columns consumed (for chaining readers with offsets)
        /// </summary>
        public readonly int ColumnCount;

        /// <summary>
        /// Create a new instance and read the current row into it
        /// </summary>
        public T ReadNew(DbDataReader reader)
        {
            T row = default;
            Read(reader, ref row);
            return row;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the row type and the number of columns read
        /// </summary>
        public override String ToString() => String.Concat("Row reader of ", typeof(T).Name, ", ", ColumnCount.ToString(), " columns");
#endif//DEBUG

        internal DbRowReader(ReadDelegate read, int columnCount)
        {
            Read = read;
            ColumnCount = columnCount;
        }
    }
}
