using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace SysWeaver.Db
{
    /// <summary>
    /// Builds the compiled column reads of the materializers: one expression per (provider field type, member type, converter), no boxing
    /// (GetFieldValue&lt;TProvider&gt; + a conversion where the types differ). Compiled once per layout, cached on the statement.
    /// </summary>
    internal static class DbColumnReads
    {
        static readonly MethodInfo GetFieldValueMethod = typeof(DbDataReader).GetMethod(nameof(DbDataReader.GetFieldValue), 1, [typeof(int)]);
        static readonly MethodInfo IsDBNullMethod = typeof(DbDataReader).GetMethod(nameof(DbDataReader.IsDBNull), [typeof(int)]);
        static readonly MethodInfo GetValueMethod = typeof(DbDataReader).GetMethod(nameof(DbDataReader.GetValue), [typeof(int)]);

        /// <summary>
        /// The typed getters of DbDataReader (plain virtual calls) for the types whose GetFieldValue&lt;T&gt; the providers implement as that getter
        /// (MySqlConnector: GetFieldValue&lt;int&gt; = GetInt32 ..., Npgsql / the fake: GetInt32 = GetFieldValue&lt;int&gt;): GetFieldValue&lt;T&gt; is a
        /// generic virtual method (a dispatch lookup per call), and for String MySqlConnector's shared generic code tests typeof(T) against
        /// 20 types at run time per value
        /// </summary>
        static MethodInfo Typed(Type t)
        {
            String name = null;
            if (t == typeof(int))
                name = nameof(DbDataReader.GetInt32);
            else if (t == typeof(long))
                name = nameof(DbDataReader.GetInt64);
            else if (t == typeof(String))
                name = nameof(DbDataReader.GetString);
            else if (t == typeof(bool))
                name = nameof(DbDataReader.GetBoolean);
            else if (t == typeof(decimal))
                name = nameof(DbDataReader.GetDecimal);
            else if (t == typeof(double))
                name = nameof(DbDataReader.GetDouble);
            else if (t == typeof(float))
                name = nameof(DbDataReader.GetFloat);
            else if (t == typeof(DateTime))
                name = nameof(DbDataReader.GetDateTime);
            else if (t == typeof(short))
                name = nameof(DbDataReader.GetInt16);
            else if (t == typeof(byte))
                name = nameof(DbDataReader.GetByte);
            else if (t == typeof(Guid))
                name = nameof(DbDataReader.GetGuid);
            return name == null ? null : typeof(DbDataReader).GetMethod(name, [typeof(int)]);
        }

        static Expression Get(Expression r, Expression ordinal, Type t)
        {
            var m = Typed(t);
            return m != null ? Expression.Call(r, m, ordinal) : Expression.Call(r, GetFieldValueMethod.MakeGenericMethod(t), ordinal);
        }

        /// <summary>
        /// r.IsDBNull(i) ? default : read (every column read is assigned, NULL included)
        /// </summary>
        public static Expression Read(Expression r, int ordinal, Type ft, Type target, IDbValueConverter conv, MethodInfo text = null) => Read(r, Expression.Constant(ordinal), ft, target, conv, text);

        /// <summary>
        /// The same with the ordinal as an expression (a lambda parameter for the cached scalar readers)
        /// </summary>
        public static Expression Read(Expression r, Expression ordinal, Type ft, Type target, IDbValueConverter conv, MethodInfo text = null)
            => Checked(r, ordinal, target, NotNull(r, ordinal, ft, target, conv, text));

        /// <summary>
        /// r.IsDBNull(i) ? default : notNull (notNull = the <see cref="NotNull"/> read of the column, shared with an unchecked read of it)
        /// </summary>
        public static Expression Checked(Expression r, Expression ordinal, Type target, Expression notNull)
            => Expression.Condition(Expression.Call(r, IsDBNullMethod, ordinal), Expression.Default(target), notNull);

        /// <summary>
        /// True when the <see cref="NotNull"/> read of these types ends in a typed getter / GetFieldValue&lt;non Object&gt; / the dialect's text
        /// read for every path (mirrors NotNull): with a reader whose getters throw on NULL (DbDialect.NullReadThrows) it THROWS on a NULL
        /// value. False for the paths that return something on NULL: a direct read converter (user code), GetValue + ChangeType, Object.
        /// </summary>
        public static bool NullThrows(Type ft, Type target, IDbValueConverter conv)
        {
            var u = Nullable.GetUnderlyingType(target);
            if (u != null)
                return NullThrows(ft, u, conv);
            if (conv != null && conv.ClrType == target)
            {
                if (conv is IDbDirectRead && ft == conv.ProviderType && conv.GetType().GetMethod("ReadDirect", [typeof(DbDataReader), typeof(int)]) is { } direct && direct.ReturnType == target)
                    return false;
                return conv.ProviderType != null && NullThrows(ft, conv.ProviderType, null);
            }
            if (target == typeof(Object) || target == typeof(DBNull))
                return false;
            ft ??= typeof(Object);
            if (ft == typeof(Object) || ft == typeof(DBNull) || ft == target)
                return true;
            if (target.IsEnum)
                return ft == typeof(String) || NullThrows(ft, Enum.GetUnderlyingType(target), null);
            if (target == typeof(bool) && (IsNumeric(ft) || ft.IsEnum))
                return true;
            if (IsNumeric(target) && ft == typeof(bool))
                return true;
            if (target == typeof(Guid) && (ft == typeof(String) || ft == typeof(byte[])))
                return true;
            if ((target == typeof(TimeSpan) || target == typeof(DateTime) || target == typeof(DateTimeOffset) || target == typeof(TimeOnly) || target == typeof(char)) && IsNumeric(ft))
                return true;
            if (target == typeof(DateTime) && ft == typeof(DateTimeOffset))
                return true;
            if (target == typeof(DateTimeOffset) && ft == typeof(DateTime))
                return true;
            if (target == typeof(DateOnly) && ft == typeof(DateTime))
                return true;
            if (target == typeof(TimeOnly) && ft == typeof(TimeSpan))
                return true;
            if (target == typeof(char) && ft == typeof(String))
                return true;
            return IsNumeric(target) && IsNumeric(ft);
        }

        static bool IsNumeric(Type t)
        {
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
                case TypeCode.Single:
                case TypeCode.Double:
                case TypeCode.Decimal:
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The read of a value known not to be NULL
        /// </summary>
        public static Expression NotNull(Expression r, Expression ordinal, Type ft, Type target, IDbValueConverter conv, MethodInfo text = null, MethodInfo utf8 = null, MethodInfo bytes = null)
        {
            var u = Nullable.GetUnderlyingType(target);
            if (u != null)
                return Expression.Convert(NotNull(r, ordinal, ft, u, conv, text, utf8, bytes), target);
            if (conv != null && conv.ClrType == target)
            {
                // a converter that reads straight from the reader (no provider value object per row), when the reader gives the provider type
                if (conv is IDbDirectRead && !(bytes != null && conv is IDbCodec) && ft == conv.ProviderType && conv.GetType().GetMethod("ReadDirect", [typeof(DbDataReader), typeof(int)]) is { } direct && direct.ReturnType == target)
                    return Expression.Call(Expression.Constant(conv), direct, r, ordinal);
                if (utf8 != null && ft == typeof(String) && typeof(IDbUtf8Read<>).MakeGenericType(target).IsInstanceOfType(conv))
                    return Expression.Call(utf8.MakeGenericMethod(target), r, ordinal, Expression.Constant(conv, typeof(IDbUtf8Read<>).MakeGenericType(target)));
                var from = conv.GetType().GetMethod("FromProvider", [conv.ProviderType]);
                return Expression.Call(Expression.Constant(conv), from, NotNull(r, ordinal, ft, conv.ProviderType, null, text, null, bytes));
            }
            if (bytes != null && target == typeof(byte[]) && ft == typeof(byte[]))
                return Expression.Call(bytes, r, ordinal);
            ft ??= typeof(Object);
            if (ft == typeof(Object) || ft == typeof(DBNull))
                return Utc(Get(r, ordinal, target), target);
            if (ft == target)
                return target == typeof(String) && text != null ? Text(r, ordinal, text) : Utc(Get(r, ordinal, target), target);
            if (target.IsEnum)
            {
                if (ft == typeof(String))
                    return Expression.Call(typeof(DbColumnReads).GetMethod(nameof(ParseEnum), BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(target), text != null ? Text(r, ordinal, text) : Get(r, ordinal, typeof(String)));
                var under = Enum.GetUnderlyingType(target);
                return Expression.Convert(NotNull(r, ordinal, ft, under, null), target);
            }
            if (target == typeof(bool) && (IsNumeric(ft) || ft.IsEnum))
                return Expression.NotEqual(Get(r, ordinal, ft), Expression.Default(ft));
            if (IsNumeric(target) && ft == typeof(bool))
                return Expression.Condition(Get(r, ordinal, ft), Expression.Convert(Expression.Constant(1), target), Expression.Default(target));
            if (target == typeof(Guid))
            {
                if (ft == typeof(String))
                    return Expression.Call(typeof(Guid).GetMethod(nameof(Guid.Parse), [typeof(String)]), Get(r, ordinal, typeof(String)));
                if (ft == typeof(byte[]))
                    return Expression.Call(typeof(DbColumnReads).GetMethod(nameof(GuidOf), BindingFlags.NonPublic | BindingFlags.Static), Get(r, ordinal, typeof(byte[])));
            }
            if (target == typeof(TimeSpan) && IsNumeric(ft))
                return Expression.Call(typeof(TimeSpan).GetMethod(nameof(TimeSpan.FromTicks), [typeof(long)]), Expression.Convert(Get(r, ordinal, ft), typeof(long)));
            // a stored form read as a value ([DbRoundtrip] ticks, char codes: a computed column of a query, Sql.AddDays of a ticks column ...)
            if ((target == typeof(DateTime) || target == typeof(DateTimeOffset) || target == typeof(TimeOnly) || target == typeof(char)) && IsNumeric(ft))
            {
                var sc = DbRoundtrip.Converter(target, target == typeof(char) ? DbStoredForm.CharCode : DbStoredForm.Ticks);
                var pt = sc.ProviderType;
                return Expression.Call(Expression.Constant(sc), sc.GetType().GetMethod("FromProvider", [pt]), Expression.Convert(Get(r, ordinal, ft), pt));
            }
            if (target == typeof(DateTime) && ft == typeof(DateTimeOffset))
                return Expression.Property(Get(r, ordinal, ft), nameof(DateTimeOffset.UtcDateTime));
            if (target == typeof(DateTimeOffset) && ft == typeof(DateTime))
                return Expression.Call(typeof(DbColumnReads).GetMethod(nameof(OffsetOf), BindingFlags.NonPublic | BindingFlags.Static), Get(r, ordinal, ft));
            if (target == typeof(DateOnly) && ft == typeof(DateTime))
                return Expression.Call(typeof(DateOnly).GetMethod(nameof(DateOnly.FromDateTime), [typeof(DateTime)]), Get(r, ordinal, ft));
            if (target == typeof(TimeOnly) && ft == typeof(TimeSpan))
                return Expression.Call(typeof(TimeOnly).GetMethod(nameof(TimeOnly.FromTimeSpan), [typeof(TimeSpan)]), Get(r, ordinal, ft));
            if (target == typeof(char) && ft == typeof(String))
                return Expression.Call(typeof(DbColumnReads).GetMethod(nameof(FirstChar), BindingFlags.NonPublic | BindingFlags.Static), Get(r, ordinal, ft));
            if (IsNumeric(target) && IsNumeric(ft))
                return Expression.Convert(Get(r, ordinal, ft), target);
            return Expression.Call(typeof(DbColumnReads).GetMethod(nameof(ChangeType), BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(target), Expression.Call(r, GetValueMethod, ordinal));
        }

        /// <summary>
        /// The provider's text read with a <see cref="DbTextCache"/> of its own (one per column of a compiled reader)
        /// </summary>
        static Expression Text(Expression r, Expression ordinal, MethodInfo text) => Expression.Call(text, r, ordinal, Expression.Constant(new DbTextCache()));

        static Expression Utc(Expression e, Type target)
            => target == typeof(DateTime) ? Expression.Call(typeof(DateTime).GetMethod(nameof(DateTime.SpecifyKind)), e, Expression.Constant(DateTimeKind.Utc)) : e;

        static T ParseEnum<T>(String s) where T : struct, Enum => Enum.Parse<T>(s, true);

        /// <summary>
        /// A date time read from the server is UTC
        /// </summary>
        static DateTimeOffset OffsetOf(DateTime d) => new(d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : DateTime.SpecifyKind(d, DateTimeKind.Utc), TimeSpan.Zero);

        static Guid GuidOf(byte[] b) => b.Length == 16 ? new Guid(b, true) : Guid.Parse(System.Text.Encoding.ASCII.GetString(b));

        /// <summary>
        /// A char is never stored as an empty text: an empty one is a space whose trailing spaces the server removed (MySql CHAR(n))
        /// </summary>
        static char FirstChar(String s) => s.Length == 0 ? ' ' : s[0];

        static T ChangeType<T>(Object v)
        {
            if (v is T t)
                return t;
            if (v == null || v is DBNull)
                return default;
            var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            if (target == typeof(String))
                return (T)(Object)(v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v.ToString());
            return (T)Convert.ChangeType(v, target, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The converter of a member for a reader column: <see cref="ConverterOf(DbMember, IReadOnlyList{DbColumnBinding}, DbConverterList)"/>,
        /// else the dialect's converter for the actual column type when the reader returns another type than the member (MySql BINARY(16) guids
        /// as byte[], BIT(1) as UInt64) and the converter's provider type is that reader type
        /// </summary>
        public static IDbValueConverter ConverterOf(DbMember m, IReadOnlyList<DbColumnBinding> bindings, DbConverterList converters, DbDialect dialect, Type fieldType)
        {
            var c = ConverterOf(m, bindings, converters);
            if (c != null || dialect == null || fieldType == null || fieldType == m.UnderlyingType || fieldType == typeof(Object))
                return c;
            var actual = m.DbType;
            if (bindings != null)
                foreach (var b in bindings)
                    if (b.Member != null && b.Member.Name == m.Name)
                    {
                        actual = b.Actual;
                        break;
                    }
            try
            {
                var dc = dialect.GetConverter(m.UnderlyingType, actual);
                return dc != null && dc.ClrType == m.UnderlyingType && dc.ProviderType == fieldType ? dc : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// The converter of a member: [DbConverter] on the member, then the adopted binding, then the Database's converters by type
        /// </summary>
        public static IDbValueConverter ConverterOf(DbMember m, IReadOnlyList<DbColumnBinding> bindings, DbConverterList converters)
        {
            if (m.Converter != null)
                return m.Converter;
            var a = (DbConverterAttribute)Attribute.GetCustomAttribute(m.Info, typeof(DbConverterAttribute), true);
            if (a != null)
                return (IDbValueConverter)Activator.CreateInstance(a.ConverterType);
            if (bindings != null)
                foreach (var b in bindings)
                    if (b.Member != null && b.Member.Name == m.Name && b.Converter != null && b.Converter.ClrType == m.UnderlyingType)
                        return b.Converter;
            return converters?.Find(m.UnderlyingType);
        }
    }

    /// <summary>
    /// The layout a row reader was compiled for (field count and names): a cached reader is reused only for the same layout
    /// </summary>
    internal sealed class DbLayout
    {
        readonly String[] Names;

        public DbLayout(DbDataReader r, int offset, int count)
        {
            Names = new String[count];
            for (var i = 0; i < count; ++i)
                Names[i] = r.GetName(offset + i);
            Offset = offset;
        }

        public readonly int Offset;

        public bool Matches(DbDataReader r, int offset, int count, bool fixedNames = false)
        {
            if (offset != Offset || count != Names.Length)
                return false;
            if (fixedNames)
                return true;
            for (var i = 0; i < count; ++i)
                if (!String.Equals(Names[i], r.GetName(offset + i), StringComparison.Ordinal))
                    return false;
            return true;
        }
    }

    /// <summary>
    /// A row reader cached on a statement together with the layout it was compiled for
    /// </summary>
    internal sealed class DbCachedReader<T>
    {
        public DbLayout Layout;
        public DbRowReader<T> Reader;
    }

    /// <summary>
    /// Builds the compiled row readers of a row type (by column name) and of projections / tuples / scalars (by position)
    /// </summary>
    internal static class DbMaterializer<T>
    {
        /// <summary>
        /// The row reader of a statement for the current reader layout (compiled once per statement and layout)
        /// </summary>
        public static DbRowReader<T> Of(DbStatement st, DbDataReader r, IReadOnlyList<DbColumnBinding> bindings, DbConverterList converters)
        {
            var count = r.FieldCount;
            if (st != null && st.Materializer is DbCachedReader<T> c && c.Layout.Matches(r, 0, count, st.FixedColumns && r is not Testing.DbFakeReader))
                return c.Reader;
            var reader = Build(r, 0, count, bindings, converters, st?.Dialect);
            if (st != null)
                st.Materializer = new DbCachedReader<T> { Layout = new DbLayout(r, 0, count), Reader = reader };
            return reader;
        }

        /// <summary>
        /// Compile a reader of the columns [offset, offset + count) mapped by name to the members of T
        /// </summary>
        public static DbRowReader<T> Build(DbDataReader r, int offset, int count, IReadOnlyList<DbColumnBinding> bindings, DbConverterList converters, DbDialect dialect = null)
        {
            var map = DbTypeMap<T>.Instance;
            map.ThrowIfInvalid();
            var t = typeof(T);
            if (t.IsInterface || t.IsAbstract)
                throw new DbUsageException(String.Concat(t.Name, " can't be created (an interface / abstract type): read the table's row type, or a class view"), DbUsageRule.ImmutableRow);
            if (count < 0)
                count = r.FieldCount - offset;
            var reader = Expression.Parameter(typeof(DbDataReader), "r");
            var row = Expression.Parameter(t.MakeByRefType(), "row");
            var text = dialect?.TextRead;
            var utf8 = dialect?.Utf8Read;
            var bytes = dialect?.BytesRead;
            var ctor = map.Constructor;
            var byMember = new int[map.Members.Count];
            Array.Fill(byMember, -1);
            // the members whose adopted column is NOT NULL (by the binding the column was matched with) are read without IsDBNull
            // when the reader's getters throw on NULL; the unchecked body falls back to the checked one (below)
            var notNull = dialect != null && bindings != null && dialect.NullReadThrows(r) ? new bool[map.Members.Count] : null;
            for (var i = 0; i < count; ++i)
            {
                var name = r.GetName(offset + i);
                // the adopted column of a member first (a [DbRenamedFrom] member reads its actual, old column name)
                DbMember m = null;
                DbColumnBinding mb = null;
                if (bindings != null)
                    foreach (var b in bindings)
                        if (b.Member != null && b.Column != null && String.Equals(b.Column, name, StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var cand in map.Members)
                                if (String.Equals(cand.Name, b.Member.Name, StringComparison.Ordinal))
                                {
                                    m = cand;
                                    break;
                                }
                            if (m != null)
                            {
                                mb = b;
                                break;
                            }
                        }
                m ??= map.Find(name);
                if (m != null && byMember[m.Index] < 0)
                {
                    byMember[m.Index] = offset + i;
                    if (notNull != null && mb != null)
                        notNull[m.Index] = mb.NotNull;
                }
            }
            // per read: the checked (IsDBNull) read and the read used by the unchecked body (the same NotNull node: one text cache per column)
            var anyUnchecked = false;
            void Reads(DbMember m, int o, Type type, out Expression safe, out Expression fast)
            {
                var ft = r.GetFieldType(o);
                var conv = DbColumnReads.ConverterOf(m, bindings, converters, dialect, ft);
                var ord = Expression.Constant(o);
                var nn = DbColumnReads.NotNull(reader, ord, ft, type, conv, text, utf8, bytes);
                safe = DbColumnReads.Checked(reader, ord, type, nn);
                fast = safe;
                if (notNull != null && notNull[m.Index] && DbColumnReads.NullThrows(ft, type, conv))
                {
                    fast = nn;
                    anyUnchecked = true;
                }
            }
            var pre = new List<Expression>();
            var safeBody = new List<Expression>();
            var fastBody = new List<Expression>();
            HashSet<int> inCtor = null;
            if (ctor != null)
            {
                inCtor = new HashSet<int>();
                var ps = ctor.GetParameters();
                var args = new Expression[ps.Length];
                var fastArgs = new Expression[ps.Length];
                for (var j = 0; j < ps.Length; ++j)
                {
                    var pt = ps[j].ParameterType.IsByRef ? ps[j].ParameterType.GetElementType() : ps[j].ParameterType;
                    DbMember m = null;
                    foreach (var x in map.Members)
                        if (String.Equals(x.Info.Name, ps[j].Name, StringComparison.OrdinalIgnoreCase) && x.Type == pt)
                            m = x;
                    if (m == null || byMember[m.Index] < 0)
                    {
                        args[j] = fastArgs[j] = Expression.Default(pt);
                        continue;
                    }
                    inCtor.Add(m.Index);
                    Reads(m, byMember[m.Index], pt, out args[j], out fastArgs[j]);
                }
                safeBody.Add(Expression.Assign(row, Expression.New(ctor, args)));
                fastBody.Add(Expression.Assign(row, Expression.New(ctor, fastArgs)));
            }
            else if (!t.IsValueType)
            {
                if (map.Create == null)
                    throw new DbUsageException(String.Concat(t.Name, " has no usable constructor for reading"), DbUsageRule.ImmutableRow);
                // the parameterless constructor inline (map.Create is a compiled New of it: one delegate call per row less)
                var c0 = t.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes);
                Expression create = c0 != null ? Expression.New(c0) : Expression.Invoke(Expression.Constant(map.Create));
                pre.Add(Expression.IfThen(Expression.Equal(row, Expression.Constant(null, t)), Expression.Assign(row, create)));
            }
            foreach (var m in map.Members)
            {
                var o = byMember[m.Index];
                if (o < 0 || (inCtor != null && inCtor.Contains(m.Index)) || !m.IsSettable)
                    continue;
                Expression target = m.Info is FieldInfo fi ? Expression.Field(row, fi) : Expression.Property(row, (PropertyInfo)m.Info);
                Reads(m, o, m.Type, out var safe, out var fast);
                safeBody.Add(Expression.Assign(target, safe));
                fastBody.Add(Expression.Assign(target, fast));
            }
            var body = pre;
            if (!anyUnchecked)
                body.AddRange(safeBody);
            else
            {
                // if (checked) <checked reads> else try { <unchecked reads> } catch { <checked reads>; checked = true }
                // A NULL in a column adopted as NOT NULL (made nullable after Start, an outer join) makes a typed getter throw: the row is read
                // again with the checked reads (every member assigned again, the same result as before: default for NULL), and the reader
                // stays checked from then on (set only when the checked read succeeded: a value that fails both ways throws as before).
                var isChecked = Expression.Field(Expression.Constant(new StrongBox<bool>()), nameof(StrongBox<bool>.Value));
                var safeBlock = Expression.Block(typeof(void), safeBody);
                body.Add(Expression.IfThenElse(isChecked, safeBlock,
                    Expression.TryCatch(Expression.Block(typeof(void), fastBody),
                        Expression.Catch(typeof(Exception), Expression.Block(typeof(void), safeBlock, Expression.Assign(isChecked, Expression.Constant(true)))))));
            }
            body.Add(Expression.Empty());
            var read = Expression.Lambda<DbRowReader<T>.ReadDelegate>(Expression.Block(body), reader, row).Compile();
            return new DbRowReader<T>(read, count);
        }
    }

    /// <summary>
    /// Positional readers: projections (the parts of the projection body are the columns in order), value tuples and scalars
    /// </summary>
    internal static class DbPositional<TResult>
    {
        static readonly ConcurrentDictionary<Type, Func<DbDataReader, int, TResult>> Scalars = new();

        /// <summary>
        /// True when TResult is read as one value (not a row type, not a tuple)
        /// </summary>
        public static readonly bool IsScalar = ScalarType(typeof(TResult));

        /// <summary>
        /// The element types of a value tuple result (null = not a tuple)
        /// </summary>
        public static readonly Type[] TupleTypes = TupleElements(typeof(TResult));

        static bool ScalarType(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            return t.IsPrimitive || t.IsEnum || t == typeof(String) || t == typeof(decimal) || t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(Guid)
                || t == typeof(TimeSpan) || t == typeof(DateOnly) || t == typeof(TimeOnly) || t == typeof(byte[]) || t == typeof(Object);
        }

        static Type[] TupleElements(Type t)
        {
            if (!t.IsValueType || !t.IsGenericType || !t.FullName.StartsWith("System.ValueTuple`", StringComparison.Ordinal))
                return null;
            var a = t.GetGenericArguments();
            return a.Length <= 7 ? a : null;
        }

        /// <summary>
        /// Read one value of column i (NULL = default)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TResult Scalar(DbDataReader r, int i)
        {
            var ft = r.GetFieldType(i);
            if (ft == typeof(TResult))
                return r.IsDBNull(i) ? default : r.GetFieldValue<TResult>(i);
            return Scalars.GetOrAdd(ft ?? typeof(Object), static f =>
            {
                var rd = Expression.Parameter(typeof(DbDataReader), "r");
                var ord = Expression.Parameter(typeof(int), "i");
                return Expression.Lambda<Func<DbDataReader, int, TResult>>(DbColumnReads.Read(rd, ord, f, typeof(TResult), null), rd, ord).Compile();
            })(r, i);
        }

        static readonly ConcurrentDictionary<(IDbValueConverter, Type), Func<DbDataReader, int, TResult>> Converted = new();

        /// <summary>
        /// Read one value of column i through the converter of the projected member (null = as it is)
        /// </summary>
        public static TResult Scalar(DbDataReader r, int i, IDbValueConverter conv)
        {
            if (conv == null)
                return Scalar(r, i);
            return Converted.GetOrAdd((conv, r.GetFieldType(i) ?? typeof(Object)), static k =>
            {
                var rd = Expression.Parameter(typeof(DbDataReader), "r");
                var ord = Expression.Parameter(typeof(int), "i");
                return Expression.Lambda<Func<DbDataReader, int, TResult>>(DbColumnReads.Read(rd, ord, k.Item2, typeof(TResult), k.Item1), rd, ord).Compile();
            })(r, i);
        }

        /// <summary>
        /// A reader for a value tuple (positional, the column count must equal the tuple arity)
        /// </summary>
        public static Func<DbDataReader, TResult> Tuple(DbDataReader r)
        {
            var types = TupleTypes;
            if (r.FieldCount != types.Length)
                throw new DbUsageException(String.Concat("The result has ", r.FieldCount.ToString(), " columns, ", typeof(TResult).Name, " has ", types.Length.ToString(), " elements (positional mapping)"), DbUsageRule.ResultShape);
            var rd = Expression.Parameter(typeof(DbDataReader), "r");
            var args = new Expression[types.Length];
            for (var i = 0; i < args.Length; ++i)
                args[i] = DbColumnReads.Read(rd, i, r.GetFieldType(i), types[i], null);
            var ctor = typeof(TResult).GetConstructor(types);
            return Expression.Lambda<Func<DbDataReader, TResult>>(Expression.New(ctor, args), rd).Compile();
        }

        /// <summary>
        /// A reader for a projection: the body is rebuilt with every projected part replaced by the read of its column
        /// </summary>
        public static Func<DbDataReader, TResult> Projection(LambdaExpression projection, DbDataReader r)
        {
            var rd = Expression.Parameter(typeof(DbDataReader), "r");
            var parts = DbShapeBuilder.ProjectionParts(projection.Body);
            if (r.FieldCount < parts.Count)
                throw new DbUsageException(String.Concat("The result has ", r.FieldCount.ToString(), " columns, the projection ", parts.Count.ToString()), DbUsageRule.ResultShape);
            // a JSON path whose SQL value is text in the document's formats (DateTime / Guid text, sub documents), a column with a converter
            Expression Part(int i, Type t, Expression part) => DbJsonPaths.ReadsAsJsonText(part) ? DbJsonPaths.ReadExpression(rd, i, t) : DbColumnReads.Read(rd, i, r.GetFieldType(i), t, DbJsonPaths.ColumnConverter(part));
            Expression body;
            var b = projection.Body;
            if (b is UnaryExpression u && u.NodeType == ExpressionType.Convert && u.Type == typeof(Object))
                b = u.Operand;
            switch (b)
            {
                case NewExpression ne when ne.Arguments.Count > 0:
                    {
                        var args = new Expression[ne.Arguments.Count];
                        for (var i = 0; i < args.Length; ++i)
                            args[i] = Part(i, ne.Arguments[i].Type, ne.Arguments[i]);
                        body = ne.Members != null ? Expression.New(ne.Constructor, args, ne.Members) : Expression.New(ne.Constructor, args);
                        break;
                    }
                case MemberInitExpression mi:
                    {
                        var n = 0;
                        var args = new Expression[mi.NewExpression.Arguments.Count];
                        for (var i = 0; i < args.Length; ++i)
                            args[i] = Part(n++, mi.NewExpression.Arguments[i].Type, mi.NewExpression.Arguments[i]);
                        var binds = new List<MemberBinding>();
                        foreach (var bi in mi.Bindings)
                            if (bi is MemberAssignment ma)
                                binds.Add(Expression.Bind(ma.Member, Part(n++, ma.Expression.Type, ma.Expression)));
                        body = Expression.MemberInit(Expression.New(mi.NewExpression.Constructor, args), binds);
                        break;
                    }
                default:
                    body = Part(0, b.Type, b);
                    break;
            }
            if (body.Type != typeof(TResult))
                body = Expression.Convert(body, typeof(TResult));
            return Expression.Lambda<Func<DbDataReader, TResult>>(body, rd).Compile();
        }
    }

    /// <summary>
    /// A positional reader cached on a statement (projections)
    /// </summary>
    internal sealed class DbCachedProjection<TResult>
    {
        public Func<DbDataReader, TResult> Read;
    }
}
