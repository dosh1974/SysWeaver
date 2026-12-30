using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Docs;
using SysWeaver.Search;
using SysWeaver.Translation;

namespace SysWeaver.Data
{

    /// <summary>
    /// Shared boxes of the column values that only have a few values (bool, enums, small numbers): the rows of a table are Object arrays,
    /// so every value of a value type is boxed (24 bytes or more per cell). The values of these types are boxed once and the boxes are shared
    /// (a box can't be changed, the value and its type are the same as a new box).
    /// </summary>
    static class TableDataBoxes
    {
        static readonly Object True = true;
        static readonly Object False = false;

        public static Object Box(bool value) => value ? True : False;

        public static Object Box(bool? value) => value.HasValue ? (value.GetValueOrDefault() ? True : False) : null;

        /// <summary>
        /// The smallest number that has a shared box
        /// </summary>
        const int MinInt32 = -1;

        /// <summary>
        /// The number of numbers that have a shared box (-1 to 255)
        /// </summary>
        const int Int32Count = 257;

        static readonly Object[] Int32s = CreateInt32s();

        static Object[] CreateInt32s()
        {
            var b = new Object[Int32Count];
            for (int i = 0; i < b.Length; ++i)
                b[i] = i + MinInt32;
            return b;
        }

        public static Object Box(int value)
        {
            var i = (uint)(value - MinInt32);
            var b = Int32s;
            if (i < (uint)b.Length)
                return b[i];
            return value;
        }

        public static Object Box(int? value) => value.HasValue ? Box(value.GetValueOrDefault()) : null;

        static readonly Object[] Bytes = CreateBytes();

        static Object[] CreateBytes()
        {
            var b = new Object[256];
            for (int i = 0; i < b.Length; ++i)
                b[i] = (Byte)i;
            return b;
        }

        public static Object Box(Byte value) => Bytes[value];

        public static Object Box(Byte? value) => value.HasValue ? Bytes[value.GetValueOrDefault()] : null;

        /// <summary>
        /// The boxes of an enum type: the values 0 to 255 (as unsigned), made when first used
        /// </summary>
        static class Enums<TEnum> where TEnum : struct, Enum
        {
            public static readonly Object[] Boxes = new Object[256];
        }

        public static Object BoxEnum<TEnum>(TEnum value) where TEnum : struct, Enum
        {
            ulong v;
            switch (Unsafe.SizeOf<TEnum>())
            {
                case 1:
                    v = Unsafe.As<TEnum, Byte>(ref value);
                    break;
                case 2:
                    v = Unsafe.As<TEnum, UInt16>(ref value);
                    break;
                case 4:
                    v = Unsafe.As<TEnum, UInt32>(ref value);
                    break;
                default:
                    v = Unsafe.As<TEnum, UInt64>(ref value);
                    break;
            }
            if (v >= 256)
                return value;
            var boxes = Enums<TEnum>.Boxes;
            return boxes[(int)v] ?? (boxes[(int)v] = value);
        }

        public static Object BoxNullableEnum<TEnum>(TEnum? value) where TEnum : struct, Enum
            => value.HasValue ? BoxEnum(value.GetValueOrDefault()) : null;

        /// <summary>
        /// Get the expression that boxes a value: with a shared box for the types that have them, else a new box
        /// </summary>
        /// <param name="value">The value (of any type but Object)</param>
        /// <returns>An expression of the type Object</returns>
        public static Expression ToObject(Expression value)
        {
            var t = value.Type;
            if (t.IsValueType)
            {
                var ut = Nullable.GetUnderlyingType(t);
                var vt = ut ?? t;
                if (vt.IsEnum)
                    return Expression.Call(typeof(TableDataBoxes).GetMethod(ut != null ? nameof(BoxNullableEnum) : nameof(BoxEnum)).MakeGenericMethod(vt), value);
                if ((vt == typeof(bool)) || (vt == typeof(int)) || (vt == typeof(Byte)))
                    return Expression.Call(typeof(TableDataBoxes).GetMethod(nameof(Box), [t]), value);
            }
            return Expression.Convert(value, typeof(Object));
        }

        static String TextOf(Object value) => value == null ? "" : value.ToString();

        /// <summary>
        /// Get the expression that makes a text of an enum value, using the shared boxes (the same text as the ToString() of the value)
        /// </summary>
        /// <param name="value">The value (of any type)</param>
        /// <returns>An expression of the type String, null if the value isn't an enum</returns>
        public static Expression EnumText(Expression value)
        {
            var t = value.Type;
            return (Nullable.GetUnderlyingType(t) ?? t).IsEnum ? Expression.Call(typeof(TableDataBoxes).GetMethod(nameof(TextOf), BindingFlags.Static | BindingFlags.NonPublic), ToObject(value)) : null;
        }
    }

    /// <summary>
    /// Text compares of values that aren't texts (numbers, dates etc): the text of a value is made on the stack, not as a String per row
    /// </summary>
    static class TableDataTexts
    {
        static bool Compare<V>(V value, String text, StringComparison comparison, int op) where V : struct, ISpanFormattable
        {
            Span<Char> buffer = stackalloc Char[64];
            ReadOnlySpan<Char> v = value.TryFormat(buffer, out var length, default, null) ? buffer.Slice(0, length) : value.ToString();
            return op switch
            {
                0 => v.Contains(text, comparison),
                1 => v.StartsWith(text, comparison),
                _ => v.EndsWith(text, comparison),
            };
        }

        static bool CompareNullable<V>(V? value, String text, StringComparison comparison, int op) where V : struct, ISpanFormattable
            => value.HasValue ? Compare(value.GetValueOrDefault(), text, comparison, op) : (text.Length == 0);

        /// <summary>
        /// Get the expression that compares the text of a value
        /// </summary>
        /// <param name="op">The index of the compare function in <see cref="TableDataTools.StringCmpFuncs"/></param>
        /// <param name="value">The value (of any type)</param>
        /// <param name="text">The text to compare to</param>
        /// <param name="caseSensitive">True for a case sensitive compare</param>
        /// <returns>An expression of the type bool, null if the type of the value isn't handled</returns>
        public static Expression Compare(int op, Expression value, Expression text, bool caseSensitive)
        {
            var t = value.Type;
            var ut = Nullable.GetUnderlyingType(t);
            var vt = ut ?? t;
            var code = Type.GetTypeCode(vt);
            if (vt.IsEnum || !(((code >= TypeCode.SByte) && (code <= TypeCode.DateTime)) || (vt == typeof(TimeSpan)) || (vt == typeof(Guid)) || (vt == typeof(DateOnly)) || (vt == typeof(TimeOnly))))
                return null;
            return Expression.Call(typeof(TableDataTexts), ut != null ? nameof(CompareNullable) : nameof(Compare), [vt], value, text, caseSensitive ? TableDataTools.CompCaseExp : TableDataTools.CompNoCaseExp, Expression.Constant(op));
        }
    }

    /// <summary>
    /// Compares members by name and declaring type full name, so that the same member obtained through different
    /// reflected types (ex: base and derived) is considered equal.
    /// </summary>
    sealed class MemberInfoComparer : IEqualityComparer<MemberInfo>
    {
        /// <summary>
        /// The shared instance.
        /// </summary>
        public static readonly MemberInfoComparer Inst = new MemberInfoComparer();

        public bool Equals(MemberInfo x, MemberInfo y)
        {
            if (!x.Name.FastEquals(y.Name))
                return false;
            return x.DeclaringType.FullName.FastEquals(y.DeclaringType.FullName);
        }

        public int GetHashCode([DisallowNull] MemberInfo obj)
        {
            int h0 = String.GetHashCode(obj.Name);
            int h1 = String.GetHashCode(obj.DeclaringType.FullName);
            return h0 ^ (h1 * 37);
        }
    }

    /// <summary>
    /// Per row type metadata and compiled code used by <see cref="TableDataTools"/>.
    /// The static constructor reflects over <typeparamref name="T"/> once and compiles expression trees for value extraction,
    /// sorting, filtering, text search and translation; everything is immutable afterwards and thread safe.
    /// </summary>
    /// <typeparam name="T">The row type.</typeparam>
    /// <remarks>
    /// Columns are created from public instance fields and properties (ordered by <see cref="TableDataOrderAttribute"/>) whose type is a supported
    /// primitive (see <see cref="TableDataTools.ValidDataTypes"/>), an enum or a nullable of these.
    /// Members of other types are skipped, unless the member or its type has a <see cref="TableDataExpandAttribute"/>, in which case its members are added as prefixed columns.
    /// Invalid configuration (ex: unknown primary key column names) throws from the static constructor, i.e. a <see cref="TypeInitializationException"/> on first use.
    /// </remarks>
    static class TableDataType<T>
    {

        /// <summary>
        /// Column name to index (in <see cref="Cols"/> and in the extracted value arrays).
        /// </summary>
        public static readonly IReadOnlyDictionary<String, int> NameToColumnIndex;

        /// <summary>
        /// The names of the primary key columns (in key order), from <see cref="TableDataPrimaryKeyAttribute"/> or the first member with a <see cref="TableDataKeyAttribute"/>.
        /// </summary>
        public static readonly IReadOnlyList<String> PrimaryKey;

        /// <summary>
        /// The names of the (non primary) key columns, members with a <see cref="TableDataKeyAttribute"/>.
        /// </summary>
        public static readonly IReadOnlyList<String> Keys;

        /// <summary>
        /// Translates the <see cref="AutoTranslateAttribute"/> columns of an extracted values array in place, null if no column is translatable.
        /// Parameters: translator, target language, values array, effort, retention.
        /// </summary>
        public static readonly Func<ITranslator, String, Object[], TranslationEffort, TranslationCacheRetention, Task> TranslateRow;

        /// <summary>
        /// The default sort order of the row type (<see cref="TableDataDefaultOrderAttribute"/>), used when a request has no order, null if none.
        /// </summary>
        public static readonly String[] DefaultOrder = GetDefaultOrder();

        /// <summary>
        /// The card template of the row type (<see cref="TableDataCardAttribute"/>), null if none.
        /// </summary>
        public static readonly String Card = typeof(T).GetCustomAttribute<TableDataCardAttribute>(true)?.Card;

        static String[] GetDefaultOrder()
        {
            var o = typeof(T).GetCustomAttribute<TableDataDefaultOrderAttribute>(true)?.Order;
            return (o == null) || (o.Length == 0) ? null : o;
        }

        static TableDataType()
        {
            var t = typeof(T);
            var ot = typeof(Object);
            var et = typeof(IEnumerable<T>);
            var eot = typeof(IOrderedEnumerable<T>);
            var op = Expression.Parameter(t, "o");
            var ep = Expression.Parameter(et, "e");

            List<Expression> extract = new();
            List<TableDataColumn> cols = new();
            List<Type> colTypes = new();
            List<LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>> sort = new();
            List<LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>> sortDesc = new();
            List<LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>> thenBy = new();
            List<LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>> thenByDesc = new();

            List<ColumnFilters> filters = new();
            List<Func<T, String, bool>[]> singleFilters = new();

            Dictionary<String, int> nameToColumnIndex = new(StringComparer.Ordinal);
            var valid = TableDataTools.ValidDataTypes;
            var cmpValueExp = TableDataTools.CmpValueExp;


            HashSet<String> keys = new HashSet<string>(StringComparer.Ordinal);
            List<String> key = new List<string>();

            List<String> primaryKey = new List<string>();
            HashSet<String> primaryKeys = new HashSet<string>(StringComparer.Ordinal);

            var pk = t.GetCustomAttribute<TableDataPrimaryKeyAttribute>(true);
            if (pk != null)
            {
                var x = pk.PrimaryKeyNames;
                if (x != null)
                {
                    foreach (var y in x)
                        if (primaryKeys.Add(y))
                            primaryKey.Add(y);
                    if (primaryKey.Count > 7)
                        throw new InvalidOperationException("At most 7 columns can be part of the primary key! Found in type " + t.FullName.ToQuoted());
                }
            }


            //  Text search: public string members that are columns (not ignored), plus any string member with a TableDataSearchAttribute (even non-public or ignored ones).
            //  Compiler generated members (auto property backing fields) are never searched and each member (name) is only searched once.
            //  Ordered by weight (descending), members with the same weight are in member order.
            List<Tuple<double, Expression>> getSearchText = new ();
            var strType = typeof(String);
            HashSet<String> searchNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var x in TableDataTools.GetInstanceMembers(t, BindingFlags.Public | BindingFlags.NonPublic))
            {
                bool isPublic;
                Expression getText;
                switch (x.MemberType)
                {
                    case MemberTypes.Field:
                        {
                            var ft = x as FieldInfo;
                            if (ft.FieldType != strType)
                                continue;
                            isPublic = ft.IsPublic;
                            getText = Expression.Field(op, ft);
                            break;
                        }
                    case MemberTypes.Property:
                        {
                            var ft = x as PropertyInfo;
                            if (ft.PropertyType != strType)
                                continue;
                            var getter = ft.GetMethod;
                            if ((getter == null) || (ft.GetIndexParameters().Length > 0))
                                continue;
                            isPublic = getter.IsPublic;
                            getText = Expression.Property(op, ft);
                            break;
                        }
                    default:
                        continue;
                }
                if (x.IsDefined(typeof(CompilerGeneratedAttribute), false))
                    continue;
                var sa = x.GetCustomAttribute<TableDataSearchAttribute>();
                if (sa == null)
                {
                    if (!isPublic)
                        continue;
                    if (x.GetCustomAttribute<TableDataIgnoreAttribute>() != null)
                        continue;
                }
                //  A protected member is never searched (a search would reveal the hidden part)
                if (x.GetCustomAttribute<TableDataProtectAttribute>() != null)
                    continue;
                var w = sa?.Weight ?? 1.0;
                if (w <= 0.0)
                    continue;
                if (!searchNames.Add(x.Name))
                    continue;
                var at = getSearchText.Count;
                while ((at > 0) && (getSearchText[at - 1].Item1 < w))
                    --at;
                getSearchText.Insert(at, Tuple.Create(w, getText));
            }
            var count = getSearchText.Count;
            if (count > 0)
            {
                //  Compiled when a text search is first used
                GetTexts = new LazyFn<Func<T, String[]>>(() => Expression.Lambda<Func<T, String[]>>(Expression.NewArrayInit(strType, getSearchText.Select(x => x.Item2)), op).Compile());
                FillTexts = new LazyFn<Action<T, String[]>>(() =>
                {
                    var textsParam = Expression.Parameter(typeof(String[]), "texts");
                    return Expression.Lambda<Action<T, String[]>>(
                        Expression.Block(getSearchText.Select((x, i) => (Expression)Expression.Assign(Expression.ArrayAccess(textsParam, Expression.Constant(i)), x.Item2))), op, textsParam).Compile();
                });
                //  The ranker weight of a text is its search weight times 0.95 per preceding searched member (in this order),
                //  so the attribute weight scales the score and members with equal weights still prefer the first one
                var weights = new double[count];
                double decay = 1.0;
                for (int i = 0; i < count; ++i)
                {
                    weights[i] = getSearchText[i].Item1 * decay;
                    decay *= 0.95;
                }
                SearchWeights = weights;
            }
            Dictionary<MemberInfo, int> memberCols = new (MemberInfoComparer.Inst);
            List<(MemberInfo Member, bool IsRowMember)> protectedMembers = new();
            foreach (var x in TableDataTools.GetInstanceMembers(t))//t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy))
            {
                try
                {
                    GetColumn(x, memberCols, cols, colTypes, filters, singleFilters, nameToColumnIndex, extract, op, op, ep, keys, key, primaryKey, primaryKeys, sort, sortDesc, thenBy, thenByDesc, protectedMembers);
                }
                catch (AmbiguousMatchException e)
                {
                    throw MemberAttributeError(x, e);
                }
            }
            ProtectRow = GetProtectRow(protectedMembers, out ProtectRowError);
            //  Have invalid names in primary key
            if (primaryKeys.Count > 0)
                throw new InvalidOperationException("The following table data column-names are not available in " + t.FullName.ToQuoted() + ": \"" + String.Join("\", \"", primaryKeys) + "\"");
            var pc = primaryKey.Count;
            for (int i = 0; i < pc; ++i)
            {
                var keyN = primaryKey[i];
                cols[nameToColumnIndex[keyN]].Props |= (TableDataColumnProps)((1 + i) << 8);
            }

            NameToColumnIndex = nameToColumnIndex.Freeze();
            PrimaryKey = primaryKey.ToArray();
            Keys = key.ToArray();

            if (pc > 0)
            {
                var ct = TableDataTools.ChartTypes;
                foreach (var x in cols)
                {
                    if (!ct.Contains(x.Type))
                        continue;
                    if ((x.Props & TableDataColumnProps.AnyPrimaryKey) != 0)
                        continue;
                    x.Props |= TableDataColumnProps.CanChart;
                }
            }

            //  Compiled when it's first used (typed tables never use it)
            Extract = new LazyFn<Func<T, Object[]>>(() => Expression.Lambda<Func<T, Object[]>>(Expression.NewArrayInit(ot, extract), op).Compile());

            ColTypes = colTypes.ToArray();
            Cols = cols.ToArray();
            TypedCols = cols.Where(x => (x.Props & (TableDataColumnProps.IsComputed | TableDataColumnProps.IsReadOnly)) == 0).ToArray();
            List<TableDataColumn> typedCols = new();


            SortFn = sort.ToArray();
            SortDesc = sortDesc.ToArray();

            ThenBy = thenBy.ToArray();
            ThenByDesc = thenByDesc.ToArray();


            Filters = filters.ToArray();
            //  Translation
            List<Expression> translateCols = new List<Expression>();
            var colMembers = new MemberInfo[cols.Count];
            foreach (var kv in memberCols)
                colMembers[kv.Value] = kv.Key;
            for (int i = 0; i < colMembers.Length; ++i)
            {
                //  (a member that is expanded more than once only has its first column)
                if (colMembers[i] == null)
                    continue;
                var exp = GetTranslateColumnExp(colMembers[i], i, memberCols);
                if (exp == null)
                    continue;
                translateCols.Add(exp);
            }
            var tc = translateCols.Count;
            if (tc > 0)
            {
                var translate = tc == 1 ? translateCols[0] : Expression.Call(TypeTranslator.TaskWhenAllArrayMethod, Expression.NewArrayInit(typeof(Task), translateCols));
                var prog = Expression.Lambda<Func<ITranslator, String, Object[], TranslationEffort, TranslationCacheRetention, Task>>(translate, TypeTranslator.ParamTranslator, TypeTranslator.ParamTo, ValuesParam, TypeTranslator.ParamEffort, TypeTranslator.ParamRetention);
                //  Compiled when something is translated (most types of a service never are)
                Func<ITranslator, String, Object[], TranslationEffort, TranslationCacheRetention, Task> compiled = null;
                TranslateRow = (tr, to, values, effort, retention) => (compiled ??= prog.Compile())(tr, to, values, effort, retention);
            }



        }


        static readonly ParameterExpression ValuesParam = Expression.Parameter(typeof(Object[]), "values");
        

        /// <summary>
        /// Build an expression that translates the value at <paramref name="colIndex"/> in the values array (if the member has an <see cref="AutoTranslateAttribute"/>),
        /// including static and dynamic (other column values) contexts from <see cref="AutoTranslateContextAttribute"/>'s.
        /// A dynamic context gets one format argument per member name: a column value, the value of a static member, or null (an empty text) for other members.
        /// A null column value or (reference type) static value drops that dynamic context, as does a context where no member can be read.
        /// </summary>
        /// <returns>An expression returning a <see cref="Task"/> (a completed task for a null cell), or null if the member isn't translatable.</returns>
        static Expression GetTranslateColumnExp(MemberInfo mi, int colIndex, IReadOnlyDictionary<MemberInfo, int> memberCols)
        {
            var attr = mi.GetCustomAttribute<AutoTranslateAttribute>(true);
            if (attr == null)
                return null;
            var p = ValuesParam;
            var context = attr.NoContext ? null : mi.XmlDoc();

            //  Get the context expression
            List<Expression> contexts = new List<Expression>();
            String prevConstant = null;
            void AddConstant(String s)
            {
                if (String.IsNullOrEmpty(s))
                    return;
                if (prevConstant == null)
                {
                    contexts.Add(Expression.Constant(s));
                    prevConstant = s;
                }
                else
                {
                    prevConstant = TypeTranslator.MergeContexts(prevConstant, s);
                    contexts[contexts.Count - 1] = Expression.Constant(prevConstant);
                }
            }

            if (context != null)
            {
                var sum = context.Summary;
                if (!String.IsNullOrEmpty(sum))
                {
                    if (!attr.NoContext)
                        AddConstant(String.Concat("The description is \"", sum, "\"."));
                }
            }

            var tempVal = TypeTranslator.TempVal;
            var fmt = TypeTranslator.StringFmt;
            var ns = TypeTranslator.NullString;
            var type = typeof(T);
            foreach (var c in mi.GetCustomAttributes<AutoTranslateContextAttribute>(true).OrderBy(x => x.Order))
            {
                var x = c.ContextText.Trim().TrimEnd('.');
                if (String.IsNullOrEmpty(x))
                    continue;
                x += '.';
                var argStart = x.IndexOf('{');
                if (argStart < 0)
                {
                    AddConstant(x);
                    continue;
                }
                var t = c.MemberNames;
                if (t == null)
                {
                    AddConstant(x);
                    continue;
                }
                var tl = t.Length;
                if (tl <= 0)
                {
                    AddConstant(x);
                    continue;
                }

#if DEBUG
                while (argStart >= 0)
                {
                    ++argStart;
                    var argEnd = x.IndexOf('}', argStart);
                    if (argEnd < 0)
                        throw new InvalidOperationException(String.Concat("Mismatched '{' found in \"", x, "\", on member \"", colIndex, "\" in type \"", type.FullName, '"'));
                    if (!int.TryParse(x.Substring(argStart, argEnd - argStart), out var ix))
                        throw new InvalidOperationException(String.Concat("Invalid argument index found in \"", x, "\", on member \"", colIndex, "\" in type \"", type.FullName, '"'));
                    if (ix < 0)
                        throw new InvalidOperationException(String.Concat("Negative argument index found in \"", x, "\", on member \"", colIndex, "\" in type \"", type.FullName, '"'));
                    if (ix >= tl)
                        throw new InvalidOperationException(String.Concat("Invalid argument index ", ix, ", found in \"", x, "\", on member \"", colIndex, "\" in type \"", type.FullName, '"'));
                    argStart = x.IndexOf('{', argEnd + 1);
                }
#endif//DEBUG


                //  One format argument per member name (the format indices must be kept):
                //  a column is read from the row values, a static field / property is read directly (as TypeTranslator does),
                //  any other member (non column instance member, unknown name in release builds) can't be read from the row and is formatted as an empty text.
                List<Expression> reads = new (tl);
                List<bool> checkNull = new (tl);
                int readCount = 0;
                for (int i = 0; i < tl; ++i)
                {
                    var name = t[i];

                    var fi = type.GetFieldWithBase(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy);
                    int cIndex = -1;
                    Expression staticRead = null;
#if DEBUG
                    bool found = false;
#endif//DEBUG
                    if (fi != null)
                    {
#if DEBUG
                        found = true;
#endif//DEBUG
                        if (!memberCols.TryGetValue(fi, out cIndex))
                            cIndex = -1;
                        if (fi.IsStatic)
                            staticRead = Expression.Field(null, fi);
                    }
                    else
                    {
                        var pi = type.GetPropertyWithBase(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy);
                        if (pi != null)
                        {
#if DEBUG
                            found = true;
#endif//DEBUG
                            if (!memberCols.TryGetValue(pi, out cIndex))
                                cIndex = -1;
                            if ((pi.GetMethod?.IsStatic ?? false) && (pi.GetIndexParameters().Length == 0))
                                staticRead = Expression.Property(null, pi);
                        }
                    }
#if DEBUG
                    if (!found)
                        throw new InvalidOperationException(String.Concat("Invalid member name \"", name, "\" found on attribute with text \"", x, "\", on member \"", colIndex, "\" in type \"", type.FullName, '"'));
#endif//DEBUG
                    if (cIndex >= 0)
                    {
                        reads.Add(Expression.ArrayAccess(p, Expression.Constant(cIndex)));
                        checkNull.Add(true);
                        ++readCount;
                        continue;
                    }
                    if (staticRead != null)
                    {
                        var isClass = staticRead.Type.IsClass;
                        reads.Add(Expression.Convert(staticRead, typeof(Object)));
                        //  Value types are boxed (not checked for null, a null Nullable<T> is formatted as an empty text)
                        checkNull.Add(isClass);
                        ++readCount;
                        continue;
                    }
                    reads.Add(Expression.Constant(null, typeof(Object)));
                    checkNull.Add(false);
                }
                //  Nothing can be read: no dynamic context
                if (readCount <= 0)
                    continue;
                List<ParameterExpression> dynP = new List<ParameterExpression>(tl);
                List<Expression> dynProg = new List<Expression>(tl + 1);
                for (int i = 0; i < tl; ++i)
                {
                    if (!checkNull[i])
                        continue;
                    var r = reads[i];
                    var tp = Expression.Variable(typeof(Object));
                    dynP.Add(tp);
                    dynProg.Add(Expression.Assign(tp, r));
                    reads[i] = tp;
                }
                Expression dynE = Expression.Call(fmt, Expression.Constant(x), Expression.NewArrayInit(typeof(Object), reads));
                var dynPC = dynP.Count;
                while (dynPC > 0)
                {
                    --dynPC;
                    var dynV = dynP[dynPC];
                    dynE = Expression.Condition(Expression.Equal(dynV, Expression.Constant(null, dynV.Type)), ns, dynE);
                }
                if (dynP.Count > 0)
                {
                    dynProg.Add(dynE);
                    dynE = Expression.Block(dynP, dynProg);
                }
                //  Dynamic context (formatted using other column values of the row), following constants starts a new context
                contexts.Add(dynE);
                prevConstant = null;
            }


            var typeContext = TypeTranslator.TypeContexts[(int)(mi.GetCustomAttribute<AutoTranslateTypeAttribute>(true)?.Type ?? TranslatorTypes.Text)];
            if (!String.IsNullOrEmpty(typeContext))
                AddConstant(typeContext);

            Expression con = ns;
            var count = contexts.Count;
            switch (count)
            {
                case 0:
                    break;
                case 1:
                    con = contexts[0];
                    break;
                default:
                    con = Expression.Call(TypeTranslator.MergeContextsMethod, Expression.NewArrayInit(typeof(String), contexts));
                    break;
            }

            Expression value = Expression.ArrayAccess(p, Expression.Constant(colIndex));
            //  (a method call, a nested expression would create a new delegate, slow, for every cell)
            var save = Expression.Call(TypeTranslator.SaveToMethod, p, Expression.Constant(colIndex));
            value = Expression.Convert(value, typeof(String));

            var from = attr.FromLanguage;
            if (String.IsNullOrEmpty(from))
                from = "en";
            var fnc = Expression.Call(
                TypeTranslator.TranslateOneMethod,
                TypeTranslator.ParamTranslator,
                Expression.Constant(from),
                TypeTranslator.ParamTo,
                value,
                con,
                save,
                TypeTranslator.ParamEffort, TypeTranslator.ParamRetention
                );
            //  Null cells are not translated
            return Expression.Condition(Expression.Equal(value, ns), TypeTranslator.ConstCompletedTask, fnc);
        }

        /// <summary>
        /// The error of a member whose attributes conflict, ex: two format attributes (TableDataNumber and TableDataAmountUSD both derive from
        /// TableDataRawFormatAttribute, so a member with both is ambiguous). The reflection error names only the attribute type: this names
        /// the row type and the member too (the original error is the inner exception).
        /// </summary>
        /// <param name="x">The member.</param>
        /// <param name="e">The reflection error.</param>
        /// <returns>The error to throw.</returns>
        static InvalidOperationException MemberAttributeError(MemberInfo x, AmbiguousMatchException e)
            => new InvalidOperationException(String.Concat(
                "The table row type ", typeof(T).FullName, " can't be used: its member \"", x.Name, "\" (declared in ", x.DeclaringType?.FullName ?? "?",
                ") has conflicting attributes. ", e.Message,
                " A member may have only one attribute of each kind, ex: one format attribute (TableDataNumber, TableDataAmountUSD, TableDataByteSize, TableDataDuration, TableDataUrl ... all derive from TableDataRawFormatAttribute)."), e);

        /// <summary>
        /// Add the column (or columns, for expanded members) for a member, including its extraction, sort and filter functions.
        /// </summary>
        /// <returns>True if a column was added for the member itself, false if it was ignored or expanded.</returns>
        static internal bool GetColumn(MemberInfo x,
            Dictionary<MemberInfo, int> members,
            List<TableDataColumn> cols,
            List<Type> colTypes,
            List<ColumnFilters> filters,
            List<Func<T, String, bool>[]> singleFilters,
            Dictionary<String, int> nameToColumnIndex,
            List<Expression> extract,
            Expression currentObj,
            ParameterExpression op,
            ParameterExpression ep,
            HashSet<String> keys,
            List<String> key,
            List<String> primaryKey,
            HashSet<String> primaryKeys,
            List<LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>> sort,
            List<LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>> sortDesc,
            List<LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>> thenBy,
            List<LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>> thenByDesc,
            List<(MemberInfo Member, bool IsRowMember)> protectedMembers,
            String namePrefix = "",
            String titlePrefix = ""
            )
        {
            var t = typeof(T);
            //  (most members don't have any attribute: a single look up instead of one per attribute)
            var hasAttributes = Attribute.IsDefined(x, typeof(Attribute));
            A attr<A>() where A : Attribute => hasAttributes ? x.GetCustomAttribute<A>() : null;
            if (attr<TableDataIgnoreAttribute>() != null)
                return false;
            bool isField = x.MemberType == MemberTypes.Field;
            bool isProperty = x.MemberType == MemberTypes.Property;
            bool isOk = isField | isProperty;
            if (!isOk)
                return false;
            bool isReadOnly = false;
            var name = (attr<TableDataNameAttribute>()?.Name ?? x.Name);
            var title = attr<TableDataTitleAttribute>()?.Value ?? StringTools.RemoveCamelCase(name);
            if (titlePrefix.Length > 0)
                title = titlePrefix + title.MakeFirstLowercase();
            if (namePrefix.Length > 0)
                name = namePrefix + name;

            String desc;
            String format = null;
            Type mt;
            Expression ee;
            if (isField)
            {
                var m = x as FieldInfo;
                mt = m.FieldType;
                ee = Expression.Field(currentObj, m);
                desc = m.XmlDoc().ToTitle();
                isReadOnly = m.IsInitOnly;
            }
            else
            {
                var m = x as PropertyInfo;
                mt = m.PropertyType;
                ee = Expression.Property(currentObj, m);
                desc = m.XmlDoc().ToTitle();
                isReadOnly = !m.CanWrite;
            }
            Func<String, Object> textToObj = null;
            Func<Expression, Expression> convert = null;
            bool isNullable = false;
            if (mt.IsGenericType)
                isNullable = mt.GetGenericTypeDefinition() == typeof(Nullable<>);
            var baseType = isNullable ? mt.GetGenericArguments()[0] : mt;
            if (!baseType.IsEnum)
            {
                if (!TableDataTools.ValidDataTypes.TryGetValue(baseType, out var tid))
                {
                    var exp = mt.GetCustomAttribute<TableDataExpandAttribute>(true) ?? x.GetCustomAttribute<TableDataExpandAttribute>(true);
                    if (exp != null)
                    {
                        var newCurrentObj = ee;
                        if (mt.IsClass)
                        {
                            var def = TableDataTools.GetStaticObject(mt);
                            if (def == null)
                                return false;
                            newCurrentObj = Expression.Coalesce(ee, def);
                        }
                        var newNamePrefix = String.Format(exp.MemberNamePrefix ?? "{0}_", name);
                        var newTitlePrefix = String.Format(exp.TitlePrefix ?? "{1} ", name, title);
                        foreach (var newX in TableDataTools.GetInstanceMembers(mt))
                        {
                            //  (the innermost member is named: an expanded member's own error, not the member it was expanded from)
                            try
                            {
                                GetColumn(newX, members, cols, colTypes, filters, singleFilters, nameToColumnIndex, extract, newCurrentObj, op, ep, keys, key, primaryKey, primaryKeys, sort, sortDesc, thenBy, thenByDesc, protectedMembers, newNamePrefix, newTitlePrefix);
                            }
                            catch (AmbiguousMatchException e)
                            {
                                throw MemberAttributeError(newX, e);
                            }
                        }
                    }
                    return false;
                }
                convert = tid.TypeToData;
                textToObj = tid.StringToData;
                //  Nullable value types: an empty filter value is null, else the value is parsed as the underlying type
                if (isNullable && StringToObject.TryGetConverter(mt, out var nullableTextToObj))
                    textToObj = nullableTextToObj;
            }
            var vt = ee.Type;
            //  A protected member: served masked, never sorted, filtered or searched (that would reveal the hidden part one guess at a time)
            bool protect = attr<TableDataProtectAttribute>() != null;
            if (protect)
            {
                if (mt != typeof(String))
                    throw new InvalidOperationException(String.Concat("The member \"", x.Name, "\" of ", t.FullName.ToQuoted(), " has a [TableDataProtect] but is a ", mt.FullName, ", only String members can be protected"));
                protectedMembers.Add((x, currentObj == op));
            }
            bool canSort = attr<TableDataNoSortAttribute>() == null;
            if (canSort)
            {
                //  A Nullable<T> is sorted and compared by value if T is comparable (Comparer<T?>.Default, null first)
                canSort &= typeof(IComparable<>).MakeGenericType(baseType).IsAssignableFrom(baseType);
            }
            bool sortRev = canSort && (attr<TableDataSortDescAttribute>() != null);
            bool hide = attr<TableDataHideAttribute>() != null;
            bool noTitle = attr<TableDataNoTitleAttribute>() != null;
            bool markRow = attr<TableDataMarkRowAttribute>() != null;
            bool invalidZero = attr<TableDataInvalidZeroAttribute>()?.InvalidZero ?? false;
            nameToColumnIndex[name] = cols.Count;

            TableDataColumnProps props = 0;

            primaryKeys.Remove(name);
            var k = attr<TableDataKeyAttribute>()?.IsKey ?? false;
            if (k)
            {
                if (primaryKey.Count <= 0)
                    primaryKey.Add(name);
                else
                {
                    if (keys.Add(name))
                    {
                        key.Add(name);
                        props |= TableDataColumnProps.IsKey;
                    }
                }
            }
            var da = attr<TableDataDescAttribute>();
            if (da != null)
                desc = da.Value;
            var fa = attr<TableDataRawFormatAttribute>();
            if (fa != null)
                format = fa.Value;


            var ww = attr<TableDataWordWrapAttribute>()?.WordWrap ?? false;
            //  Row action buttons: the value only feeds the buttons (ids, tokens), it can't be sorted or filtered on in a meaningful way
            var isActions = fa is TableDataActionsAttribute or TableDataActionsExAttribute or TableDataActionsFullAttribute;
            TableDataColumnProps sortFilter = (isActions || protect) ? 0 : (TableDataColumnProps.CanSort | TableDataColumnProps.Filter | TableDataColumnProps.TextFilter | TableDataColumnProps.OrderFilter);

            colTypes.Add(mt);
            //  The same member can be added multiple times when a type is expanded through multiple members (only the first one is used for translation)
            members.TryAdd(x, cols.Count);
            cols.Add(new TableDataColumn
            {
                Name = name,
                Title = title,
                Desc = desc,
                Type = mt.FullName,
                Format = format,
                Texts = fa?.Texts,
                Props = props
                    | sortFilter
                    | (sortRev ? TableDataColumnProps.SortedDesc : 0)
                    | (hide ? TableDataColumnProps.Hide : 0)
                    | (noTitle ? TableDataColumnProps.NoTitle : 0)
                    | (markRow ? TableDataColumnProps.MarkRow : 0)
                    | (invalidZero ? TableDataColumnProps.InvalidZero : 0)
                    | (isReadOnly ? TableDataColumnProps.IsReadOnly : 0)
                    | (ww ? TableDataColumnProps.WordWrap : 0)
            });
            //  String value
            var rawValue = ee;
            Expression stringValue() => mt.IsValueType
                ?
                    (TableDataBoxes.EnumText(rawValue) ?? Expression.Call(rawValue, nameof(Object.ToString), []))
                :
                    Expression.Condition(Expression.Equal(rawValue, Expression.Constant(null, mt)), Expression.Constant(""), Expression.Call(rawValue, nameof(Object.ToString), []));
            //  A protected column has no sort and no filter functions (sort orders and filters on it are ignored)
            if (protect)
            {
                sort.Add(null);
                sortDesc.Add(null);
                thenBy.Add(null);
                thenByDesc.Add(null);
                singleFilters.Add([]);
                filters.Add(ColumnFilters.None);
                extract.Add(Expression.Call(ProtectMethod, ee));
                return true;
            }
            //  Sorting
            var sortKey = canSort ? ee : stringValue();
            {
                var sorType = sortKey.Type;
                //  The functions are built and compiled when they are first used (most columns are never sorted on)
                var sortKeyFn = new LazyFn<Delegate>(() => Expression.Lambda(typeof(Func<,>).MakeGenericType(t, sorType), sortKey, op).Compile());
                LazyFn<Func<IEnumerable<T>, IEnumerable<T>>> sortFn(String name) => new(() => MakeFn<Func<IEnumerable<T>, IEnumerable<T>>>(name, sorType, sortKeyFn.Get()));
                //  A TableDataSortDescAttribute (sortRev) is only a hint for the client (its first sort is descending): "Name" always sorts
                //  ascending and "-Name" descending (the sort functions used to be swapped, so a client asking for "-Name" got ascending rows)
                sort.Add(sortFn(nameof(OrderByFn)));
                sortDesc.Add(sortFn(nameof(OrderByDescFn)));
                thenBy.Add(sortFn(nameof(ThenByFn)));
                thenByDesc.Add(sortFn(nameof(ThenByDescFn)));
            }
            //  Filter
            singleFilters.Add([]);
            //  The filters are built and compiled when they are first used
            filters.Add(new ColumnFilters(FilterCount, index => GetFilter(index, textToObj, sortKey, stringValue(), rawValue, TableDataTools.CmpValueExp, op)));

            //  Convert
            if (convert != null)
            {
                ee = convert(ee);
                vt = ee.Type;
            }
            var ot = typeof(Object);
            //  (the values of bool, enum and small number columns share their boxes, see TableDataBoxes)
            if (vt != ot)
                ee = TableDataBoxes.ToObject(ee);
            extract.Add(ee);
            return true;
        }

        

        /// <summary>
        /// Create a filter function for a column, there is one per <see cref="TableDataFilterOps"/> value times 4 (case sensitivity and inversion),
        /// in the order expected by <see cref="Filters"/>.
        /// </summary>
        /// <param name="index">The index of the filter function: (op * 4) + (case sensitive ? 2 : 0) + (invert ? 1 : 0)</param>
        /// <param name="textToValue">Converts the filter text to the type of the column, null to compare to the text</param>
        /// <param name="value">The value of the column</param>
        /// <param name="valueString">The value of the column as a text</param>
        /// <param name="valueRaw">The value of the column before it's made a text (see <see cref="TableDataTexts"/>)</param>
        /// <param name="compareValueObject">The filter text</param>
        /// <param name="op">The row</param>
        static Func<IEnumerable<T>, String, IEnumerable<T>> GetFilter(int index, Func<String, Object> textToValue, Expression value, Expression valueString, Expression valueRaw, ParameterExpression compareValueObject, ParameterExpression op)
        {
            bool invert = (index & 1) != 0;
            bool caseSensitive = (index & 2) != 0;
            index >>= 2;
            var vt = value.Type;

            //  Compare
            var cmpFuncs = TableDataTools.CmpFuncs;
            if (index < cmpFuncs.Length)
            {
                var cmpVar = textToValue == null ? compareValueObject : Expression.Parameter(vt, "cmpValue");
                var cmpExp = cmpFuncs[index](value, cmpVar, caseSensitive);
                if (invert)
                    cmpExp = Expression.Not(cmpExp);
                var cmp = Expression.Lambda(cmpExp, op, cmpVar).Compile();
                return textToValue == null ? TextFilter((Func<T, String, bool>)cmp) : MakeFn<Func<IEnumerable<T>, String, IEnumerable<T>>>(nameof(CompareFilter), vt, textToValue, cmp);
            }
            index -= cmpFuncs.Length;

            //  Text compare
            var stringCmpFuncs = TableDataTools.StringCmpFuncs;
            if (index < stringCmpFuncs.Length)
            {
                var cmpExp = TableDataTexts.Compare(index, valueRaw, compareValueObject, caseSensitive) ?? stringCmpFuncs[index](valueString, compareValueObject, caseSensitive);
                if (invert)
                    cmpExp = Expression.Not(cmpExp);
                return TextFilter(Expression.Lambda<Func<T, String, bool>>(cmpExp, op, compareValueObject).Compile());
            }
            index -= stringCmpFuncs.Length;

            var getVal = Expression.Lambda(value, op).Compile();
            //  Any of (0), none of (1)
            if (index < 2)
                return MakeFn<Func<IEnumerable<T>, String, IEnumerable<T>>>(nameof(SetFilter), vt, getVal, caseSensitive, invert ^ (index == 1));
            //  Ranges
            var paramMin = Expression.Parameter(vt, "min");
            var paramMax = Expression.Parameter(vt, "max");
            var paramVal = Expression.Parameter(vt, "val");
            var inRange = Expression.Lambda(TableDataTools.MinMaxCmpFuncs[index - 2](paramVal, paramMin, paramMax, caseSensitive), [paramMin, paramMax, paramVal]).Compile();
            return MakeFn<Func<IEnumerable<T>, String, IEnumerable<T>>>(nameof(RangeFilter), vt, getVal, inRange, invert);
        }

        //  The filter and sort functions: the compiled expressions only handle one row, a nested expression would create a new delegate (slow) every time it's used

        static TDelegate MakeFn<TDelegate>(String method, Type type, params Object[] args) where TDelegate : class
            => (TDelegate)typeof(TableDataType<T>).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(type).Invoke(null, args);

        static Func<IEnumerable<T>, String, IEnumerable<T>> TextFilter(Func<T, String, bool> cmp)
            => (data, text) => data.Where(x => cmp(x, text));

        static Func<IEnumerable<T>, String, IEnumerable<T>> CompareFilter<V>(Func<String, Object> parse, Func<T, V, bool> cmp)
            => (data, text) =>
            {
                var value = (V)parse(text);
                return data.Where(x => cmp(x, value));
            };

        /// <summary>
        /// Get the function that converts the values of a comma separated filter text, null for texts
        /// </summary>
        static Func<String, V> GetConverter<V>()
            => typeof(V) == typeof(String) ? null : StringConverter.GetMethod(typeof(V)).CreateDelegate<Func<String, V>>();

        static IEnumerable<V> GetValues<V>(String text, Func<String, V> convert)
        {
            var values = text.Split(',', StringSplitOptions.TrimEntries);
            return convert == null ? (IEnumerable<V>)(Object)values : values.Select(convert);
        }

        static Func<IEnumerable<T>, String, IEnumerable<T>> SetFilter<V>(Func<T, V> getValue, bool caseSensitive, bool not)
        {
            var convert = GetConverter<V>();
            var comparer = convert != null ? null : (IEqualityComparer<V>)(Object)(caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            return (data, text) =>
            {
                var set = new HashSet<V>(GetValues(text, convert), comparer);
                return data.Where(not ? HashSetHelper.CheckNot(set, getValue) : HashSetHelper.Check(set, getValue));
            };
        }

        static Func<IEnumerable<T>, String, IEnumerable<T>> RangeFilter<V>(Func<T, V> getValue, Func<V, V, V, bool> inRange, bool not)
        {
            var convert = GetConverter<V>();
            return (data, text) =>
            {
                var minMax = GetValues(text, convert).MinMax();
                return data.Where(not ? MinMaxHelper.CheckNot(minMax, getValue, inRange) : MinMaxHelper.Check(minMax, getValue, inRange));
            };
        }

        static Func<IEnumerable<T>, IEnumerable<T>> OrderByFn<V>(Func<T, V> key) => data => data.OrderBy(key);

        static Func<IEnumerable<T>, IEnumerable<T>> OrderByDescFn<V>(Func<T, V> key) => data => data.OrderByDescending(key);

        static Func<IEnumerable<T>, IEnumerable<T>> ThenByFn<V>(Func<T, V> key) => data => ((IOrderedEnumerable<T>)data).ThenBy(key);

        static Func<IEnumerable<T>, IEnumerable<T>> ThenByDescFn<V>(Func<T, V> key) => data => ((IOrderedEnumerable<T>)data).ThenByDescending(key);

        /// <summary>
        /// The number of filter functions of a column (see <see cref="GetFilter"/>): 4 per compare, text compare and range function and 8 for "any of" / "none of"
        /// </summary>
        static readonly int FilterCount = ((TableDataTools.CmpFuncs.Length + TableDataTools.StringCmpFuncs.Length + TableDataTools.MinMaxCmpFuncs.Length) << 2) + 8;

        /// <summary>
        /// The columns used for typed tables (<see cref="TypedTableData{T}"/>), i.e. <see cref="Cols"/> excluding read only and computed members.
        /// Note that indices in this array doesn't match <see cref="NameToColumnIndex"/>.
        /// </summary>
        internal static readonly TableDataColumn[] TypedCols;

        /// <summary>
        /// All columns of the type (shared instances, clone before modifying).
        /// </summary>
        internal static readonly TableDataColumn[] Cols;

        /// <summary>
        /// The member type of each column in <see cref="Cols"/>.
        /// </summary>
        internal static readonly Type[] ColTypes;

        /// <summary>
        /// Extract the (boxed) column values of a row, in <see cref="Cols"/> order.
        /// </summary>
        internal static readonly LazyFn<Func<T, Object[]>> Extract;

        static readonly MethodInfo ProtectMethod = typeof(StringTools).GetMethod(nameof(StringTools.Protect), BindingFlags.Public | BindingFlags.Static, [typeof(String)]);

        /// <summary>
        /// Returns a copy of a row with the <see cref="TableDataProtectAttribute"/> members masked (used for typed tables, the row objects are served as is),
        /// null if the type has no protected members (rows are served as is).
        /// </summary>
        internal static readonly Func<T, T> ProtectRow;

        /// <summary>
        /// Why the rows of a type with protected members can't be served as typed rows (a protected member that can't be written, or that is a member
        /// of an expanded member), null if they can
        /// </summary>
        internal static readonly String ProtectRowError;

        /// <summary>
        /// Build <see cref="ProtectRow"/>: a member wise copy of the row with every protected member replaced by its masked value
        /// </summary>
        static Func<T, T> GetProtectRow(List<(MemberInfo Member, bool IsRowMember)> members, out String error)
        {
            error = null;
            if (members.Count == 0)
                return null;
            var t = typeof(T);
            var src = Expression.Parameter(t, "row");
            var copy = Expression.Variable(t, "copy");
            List<Expression> body = new();
            body.Add(t.IsValueType
                ? Expression.Assign(copy, src)
                : Expression.Assign(copy, Expression.Convert(Expression.Call(src, typeof(Object).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic)), t)));
            foreach (var (m, isRowMember) in members)
            {
                if (!isRowMember)
                {
                    error = String.Concat("The protected member \"", m.Name, "\" is a member of an expanded member of ", t.FullName.ToQuoted(), ", typed rows can only mask members of the row type itself");
                    return null;
                }
                var writable = m is FieldInfo fi ? !(fi.IsInitOnly || fi.IsLiteral) : ((m as PropertyInfo)?.SetMethod != null);
                if (!writable)
                {
                    error = String.Concat("The protected member \"", m.Name, "\" of ", t.FullName.ToQuoted(), " is read only, typed rows can't mask it");
                    return null;
                }
                body.Add(Expression.Assign(Expression.MakeMemberAccess(copy, m), Expression.Call(ProtectMethod, Expression.MakeMemberAccess(src, m))));
            }
            body.Add(copy);
            Expression prog = Expression.Block([copy], body);
            if (!t.IsValueType)
                prog = Expression.Condition(Expression.Equal(src, Expression.Constant(null, t)), Expression.Constant(null, t), prog);
            return Expression.Lambda<Func<T, T>>(prog, src).Compile();
        }

        /// <summary>
        /// A function that is built and compiled the first time it's used.
        /// A row type has more than 50 filter and sort functions per column, most of them are never used: nothing is built, compiled or kept for those.
        /// </summary>
        /// <typeparam name="TDelegate">The type of the function</typeparam>
        internal sealed class LazyFn<TDelegate> where TDelegate : class
        {
            /// <param name="build">Builds and compiles the function (called once, by the first use)</param>
            public LazyFn(Func<TDelegate> build)
            {
                Build = build;
            }

            Func<TDelegate> Build;
            volatile TDelegate Fn;

            /// <summary>
            /// Get the function (compiled by the first call)
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public TDelegate Get() => Fn ?? Compile();

            [MethodImpl(MethodImplOptions.NoInlining)]
            TDelegate Compile()
            {
                lock (this)
                {
                    var fn = Fn;
                    if (fn == null)
                    {
                        fn = Build();
                        Fn = fn;
                        Build = null;
                    }
                    return fn;
                }
            }
        }

        /// <summary>
        /// The filter functions of a column, every function is built and compiled the first time it's used (most of them are never used)
        /// </summary>
        /// <param name="count">The number of functions</param>
        /// <param name="build">Builds and compiles a function</param>
        internal sealed class ColumnFilters(int count, Func<int, Func<IEnumerable<T>, String, IEnumerable<T>>> build)
        {
            /// <summary>
            /// A column that can't be filtered
            /// </summary>
            public static readonly ColumnFilters None = new(0, null);

            /// <summary>
            /// The number of functions
            /// </summary>
            public readonly int Count = count;

            Func<IEnumerable<T>, String, IEnumerable<T>>[] Fns;

            /// <summary>
            /// Get a function (compiled by the first call)
            /// </summary>
            /// <param name="index">The index of the function, less than <see cref="Count"/></param>
            public Func<IEnumerable<T>, String, IEnumerable<T>> Get(int index)
            {
                var fns = Volatile.Read(ref Fns);
                return (fns == null ? null : Volatile.Read(ref fns[index])) ?? Compile(index);
            }

            Func<IEnumerable<T>, String, IEnumerable<T>> Compile(int index)
            {
                lock (this)
                {
                    var fns = Fns;
                    if (fns == null)
                        Volatile.Write(ref Fns, fns = new Func<IEnumerable<T>, String, IEnumerable<T>>[Count]);
                    var fn = fns[index];
                    if (fn == null)
                        Volatile.Write(ref fns[index], fn = build(index));
                    return fn;
                }
            }
        }

        static readonly LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>[] SortFn;
        static readonly LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>[] SortDesc;
        static readonly LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>[] ThenBy;
        static readonly LazyFn<Func<IEnumerable<T>, IEnumerable<T>>>[] ThenByDesc;

        /// <summary>
        /// [Column index][(FilterOp * 4) | (CaseSensitive ? 2 : 0) | (Invert ? 1 : 0)]
        /// </summary>
        static readonly ColumnFilters[] Filters;


        /// <summary>
        /// Apply filters (lazily, using LINQ).
        /// Filters with a null value, an unknown column name or an undefined <see cref="TableDataFilterBase.Op"/> value are ignored.
        /// </summary>
        /// <param name="fs">The filters, may be null.</param>
        /// <param name="data">The source data.</param>
        /// <returns>The filtered sequence, null if <paramref name="data"/> is null.</returns>
        public static IEnumerable<T> Filter(TableDataFilter[] fs, IEnumerable<T> data)
        {
            if (data == null)
                return null;
            if (fs == null)
                return data;
            var fl = fs.Length;
            if (fl <= 0)
                return data;
            var nameToCol = NameToColumnIndex;
            var filters = Filters;
            for (int i = 0; i < fl; ++i)
            {
                var f = fs[i];
                var filterVal = f.Value;
                if (filterVal == null)
                    continue;
                if (!nameToCol.TryGetValue(f.ColName ?? "", out var colIndex))
                    continue;
                var colFilters = filters[colIndex];
                if ((uint)f.Op >= (uint)(colFilters.Count >> 2))
                    continue;
                var findex = ((int)f.Op) << 2;
                if (f.Invert)
                    findex |= 1;
                if (f.CaseSensitive)
                    findex |= 2;
                var filter = colFilters.Get(findex);
                data = filter(data, filterVal);
            }
            return data;
        }

        /// <summary>
        /// Sort data (lazily, using LINQ).
        /// </summary>
        /// <param name="o">Column names to sort by, in priority order, a '-' prefix sorts in reverse. Unknown names are ignored.
        /// "-" always means descending (a <see cref="TableDataSortDescAttribute"/> is only a client hint). A null or empty order uses the <see cref="TableDataDefaultOrderAttribute"/> of the row type, if any.</param>
        /// <param name="data">The source data.</param>
        /// <returns>The sorted sequence, null if <paramref name="data"/> is null.</returns>
        public static IEnumerable<T> Sort(String[] o, IEnumerable<T> data)
            => Sort(o, data, true);

        /// <summary>
        /// Sort data (lazily, using LINQ), see <see cref="Sort(string[], IEnumerable{T})"/>.
        /// </summary>
        /// <param name="o">Column names to sort by.</param>
        /// <param name="data">The source data.</param>
        /// <param name="first">False if the data is ordered already (an <see cref="IOrderedEnumerable{TElement}"/>): the sort order only decides the order of items that are equal in that order.</param>
        /// <returns>The sorted sequence (<paramref name="data"/> itself if there is nothing to sort by), null if <paramref name="data"/> is null.</returns>
        static IEnumerable<T> Sort(String[] o, IEnumerable<T> data, bool first)
        {
            if (data == null)
                return null;
            //  Sorting (no order: the default order of the row type, if any)
            if ((o == null) || (o.Length == 0))
                o = DefaultOrder;
            if (o == null)
                return data;
            var nameToCol = NameToColumnIndex;
            foreach (var x in o)
            {
                var t = x?.Trim();
                if (String.IsNullOrEmpty(t))
                    continue;
                var desc = t[0] == '-';
                if (desc)
                    t = t.Substring(1);
                if (!nameToCol.TryGetValue(t ?? "", out var colIndex))
                    continue;
                var ss = first ? (desc ? SortDesc : SortFn) : (desc ? ThenByDesc : ThenBy);
                var s = ss[colIndex];
                if (s != null)
                {
                    data = s.Get()(data);
                    first = false;
                }
            }
            return data;
        }

        /// <summary>
        /// Apply the column filters (<see cref="TableDataSortAndFilterRequest.Filters"/>) and the free text search
        /// (<see cref="TableDataRequest.SearchText"/>) of a request, without sorting or paging.
        /// The surviving sequence contains the same instances as the source (useful to keep the original objects).
        /// </summary>
        /// <returns>The filtered sequence (same instances), null if <paramref name="data"/> is null.</returns>
        public static IEnumerable<T> FilterAndSearch(TableDataRequest request, IEnumerable<T> data)
        {
            if (data == null)
                return null;
            if (request == null)
                return data;
            data = Filter(request.Filters, data);
            var st = request.SearchText?.Trim();
            if (!String.IsNullOrEmpty(st))
            {
                //  The same matching as a table request (every word must be found, see TextSearch)
                var rank = CreateRank(st, null);
                if (rank != null)
                    data = data.Where(x => rank(x) > 0.0);
            }
            return data;
        }

        /// <summary>
        /// Apply the column filters and the sorting of a request (without skip and take, see <see cref="SortAndFilterAndLimit"/>).
        /// Filters of unknown columns or operations are ignored, if the request has no order the default order of the row type is used (if any).
        /// </summary>
        /// <param name="request">The request, may not be null.</param>
        /// <param name="data">The source data.</param>
        /// <returns>The resulting sequence, null if <paramref name="data"/> is null.</returns>
        public static IEnumerable<T> SortAndFilter(TableDataOrderRequest request, IEnumerable<T> data)
            => Sort(request.Order, Filter(request.Filters, data));

        /// <summary>
        /// Apply filters, sorting, skip (<see cref="TableDataOrderRequest.Row"/>) and take (<see cref="TableDataOrderRequest.MaxRowCount"/> + <see cref="TableDataOrderRequest.LookAheadCount"/>, capped by <paramref name="maxAllowedRows"/>).
        /// If <see cref="TableDataOrderRequest.MaxRowCount"/> is zero or negative no limit is applied.
        /// </summary>
        /// <param name="request">The request, may not be null.</param>
        /// <param name="data">The source data.</param>
        /// <param name="maxAllowedRows">The maximum number of rows to take.</param>
        /// <returns>The resulting sequence, null if <paramref name="data"/> is null.</returns>
        public static IEnumerable<T> SortAndFilterAndLimit(TableDataOrderRequest request, IEnumerable<T> data, long maxAllowedRows= 10000)
        {
            if (data == null)
                return null;
            data = SortAndFilter(request, data);
            //  Skip
            data = SkipLong(data, request.Row);
            //  Limit
            var limit = request.MaxRowCount;
            if (limit <= 0)
                return data;
            var lookAhead = request.LookAheadCount;
            if (lookAhead < 0)
                lookAhead = 0;
            limit = limit > (long.MaxValue - lookAhead) ? long.MaxValue : (limit + lookAhead);
            if (limit > maxAllowedRows)
                limit = maxAllowedRows;
            if (limit > int.MaxValue)
                limit = int.MaxValue;
            data = data.Take((int)limit);
            return data;
        }

        /// <summary>
        /// Same as <see cref="SortAndFilterAndLimit"/> but without applying any filters.
        /// </summary>
        /// <param name="request">The request, may not be null.</param>
        /// <param name="data">The source data.</param>
        /// <param name="maxAllowedRows">The maximum number of rows to take.</param>
        /// <returns>The resulting sequence, null if <paramref name="data"/> is null.</returns>
        public static IEnumerable<T> SortAndLimit(TableDataOrderRequest request, IEnumerable<T> data, long maxAllowedRows = 10000)
        {
            if (data == null)
                return null;
            data = Sort(request.Order, data);
            //  Skip
            data = SkipLong(data, request.Row);
            //  Limit
            var limit = request.MaxRowCount;
            if (limit <= 0)
                return data;
            var lookAhead = request.LookAheadCount;
            if (lookAhead < 0)
                lookAhead = 0;
            limit = limit > (long.MaxValue - lookAhead) ? long.MaxValue : (limit + lookAhead);
            if (limit > maxAllowedRows)
                limit = maxAllowedRows;
            if (limit > int.MaxValue)
                limit = int.MaxValue;
            data = data.Take((int)limit);
            return data;
        }

        /// <summary>
        /// The number of rows to make room for (a limit is often much bigger than the data)
        /// </summary>
        static int RowCapacity(IEnumerable<T> data, long limit)
            => (int)Math.Min(limit, data.TryGetNonEnumeratedCount(out var count) ? count : 256);

        /// <summary>
        /// Enumerate data and extract up to <paramref name="limit"/> rows, then keep enumerating up to <paramref name="lookAhead"/> more items only to count them.
        /// </summary>
        /// <param name="count">The number of extracted rows plus the number of look ahead items found.</param>
        /// <param name="data">The data (should already be filtered, sorted and skipped).</param>
        /// <param name="limit">Maximum number of rows to extract, zero or negative means no limit.
        /// No server side cap is applied here: callers passing client supplied values must cap them first (as <see cref="Get"/> does, ex: using <see cref="TableDataTools.DefaultMaxAllowedRows"/>).</param>
        /// <param name="lookAhead">Number of additional items to count.</param>
        /// <returns>The extracted rows, never null.</returns>
        public static TableDataRow[] ExtractGet(out long count, IEnumerable<T> data, long limit = long.MaxValue, long lookAhead = 0)
        {
            count = 0;
            if (data == null)
                return Empty;
            if (limit <= 0)
                limit = long.MaxValue;
            var rows = new TableDataRow[RowCapacity(data, limit)];
            int rc = 0;
            var e = Extract.Get();
            using var it = data.GetEnumerator();
            while ((limit > 0) && it.MoveNext())
            {
                if (rc == rows.Length)
                    Array.Resize(ref rows, Math.Max(16, rc * 2));
                rows[rc] = new TableDataRow
                {
                    Values = e(it.Current),
                };
                ++rc;
                --limit;
            }
            count = rc;
            while ((lookAhead > 0) && it.MoveNext())
            {
                ++count;
                --lookAhead;
            }
            if (rc == 0)
                return Empty;
            if (rc != rows.Length)
                Array.Resize(ref rows, rc);
            return rows;
        }



        /// <summary>
        /// Same as <see cref="ExtractGet"/> but returns the row objects themselves.
        /// A type with <see cref="TableDataProtectAttribute"/> members returns copies of the rows with those members masked.
        /// </summary>
        /// <param name="count">The number of returned rows plus the number of look ahead items found.</param>
        /// <param name="data">The data (should already be filtered, sorted and skipped).</param>
        /// <param name="limit">Maximum number of rows to return, zero or negative means no limit.</param>
        /// <param name="lookAhead">Number of additional items to count.</param>
        /// <returns>The rows, never null.</returns>
        /// <exception cref="InvalidOperationException">The type has a protected member that a copy can't mask (read only, or a member of an expanded member).</exception>
        public static T[] ExtractTypedGet(out long count, IEnumerable<T> data, long limit = long.MaxValue, long lookAhead = 0)
        {
            count = 0;
            if (data == null)
                return EmptyT;
            if (ProtectRowError != null)
                throw new InvalidOperationException(ProtectRowError);
            var protect = ProtectRow;
            if (limit <= 0)
                limit = long.MaxValue;
            var rows = new T[RowCapacity(data, limit)];
            int rc = 0;
            using var it = data.GetEnumerator();
            while ((limit > 0) && it.MoveNext())
            {
                if (rc == rows.Length)
                    Array.Resize(ref rows, Math.Max(16, rc * 2));
                rows[rc] = protect == null ? it.Current : protect(it.Current);
                ++rc;
                --limit;
            }
            count = rc;
            while ((lookAhead > 0) && it.MoveNext())
            {
                ++count;
                --lookAhead;
            }
            if (rc == 0)
                return EmptyT;
            if (rc != rows.Length)
                Array.Resize(ref rows, rc);
            return rows;
        }

        /// <summary>
        /// Skip a number of items (lazily).
        /// Counts above <see cref="int.MaxValue"/> are skipped by enumerating (instead of creating a long chain of Skip iterators, a request with a huge start row would take hours to process).
        /// </summary>
        /// <param name="data">The data.</param>
        /// <param name="skip">The number of items to skip, zero or negative skips nothing.</param>
        /// <returns>The remaining items.</returns>
        static IEnumerable<T> SkipLong(IEnumerable<T> data, long skip)
        {
            if (skip <= 0)
                return data;
            if (skip <= int.MaxValue)
                return data.Skip((int)skip);
            return SkipLongIterator(data, skip);
        }

        /// <summary>
        /// Limit a sequence to the items that <see cref="ExtractGet"/> / <see cref="ExtractTypedGet"/> read (the rows and the look ahead), the result of reading it is the same.
        /// It lets an ordered sequence sort only the part that is read (a page of a large table), not every item.
        /// </summary>
        /// <param name="data">The data (filtered, sorted and skipped).</param>
        /// <param name="limit">The maximum number of rows that are extracted, zero or negative means no limit.</param>
        /// <param name="lookAhead">The number of additional items that are counted.</param>
        /// <returns>The data, limited if there is a limit.</returns>
        static IEnumerable<T> TakeRead(IEnumerable<T> data, long limit, long lookAhead)
        {
            if ((data == null) || (limit <= 0))
                return data;
            if (lookAhead < 0)
                lookAhead = 0;
            if ((limit > int.MaxValue) || (lookAhead > (int.MaxValue - limit)))
                return data;
            return data.Take((int)(limit + lookAhead));
        }

        static IEnumerable<T> SkipLongIterator(IEnumerable<T> data, long skip)
        {
            using var it = data.GetEnumerator();
            while (skip > 0)
            {
                if (!it.MoveNext())
                    yield break;
                --skip;
            }
            while (it.MoveNext())
                yield return it.Current;
        }

        static readonly TableDataRow[] Empty = Array.Empty<TableDataRow>();
        static readonly T[] EmptyT = Array.Empty<T>();

        /// <summary>
        /// Extract all rows (no filtering, sorting or limit) into a table with all columns.
        /// </summary>
        /// <param name="data">The data.</param>
        /// <returns>A new table, <see cref="CommonTableData.RowCount"/> is not set.</returns>
        public static TableData GetAll(IEnumerable<T> data)
        {
            var rows = ExtractGet(out var _, data);
            return new TableData
            {
                Rows = rows,
                Cols = Cols,
            };
        }
        /// <summary>
        /// Get all rows (no filtering, sorting or limit) into a typed table with the <see cref="TypedCols"/> columns.
        /// </summary>
        /// <typeparam name="R">The typed table type to create.</typeparam>
        /// <param name="data">The data.</param>
        /// <returns>A new table, <see cref="CommonTableData.RowCount"/> is not set.</returns>
        public static R GetAllTyped<R>(IEnumerable<T> data) where R : TypedTableData<T>, new()
        {
            var rows = ExtractTypedGet(out var _, data);
            return new R
            {
                Rows = rows,
                Cols = TypedCols,
            };
        }

        /// <summary>
        /// Compute the server side capped row limit and look ahead of a request (used by <see cref="Get"/> and <see cref="GetTyped{R}"/>).
        /// A <see cref="TableDataOrderRequest.MaxRowCount"/> that is zero or negative (no limit) or above <paramref name="maxAllowedRows"/> becomes <paramref name="maxAllowedRows"/>,
        /// and the look ahead is clamped so that limit + look ahead never exceeds <paramref name="maxAllowedRows"/>.
        /// </summary>
        /// <param name="request">The request, may not be null.</param>
        /// <param name="maxAllowedRows">The cap, zero or negative means no cap (the request values are used as is, a negative look ahead becomes zero).</param>
        /// <param name="limit">The number of rows to extract, zero or negative means no limit (only when there is no cap).</param>
        /// <param name="lookAhead">The number of additional rows to count, never negative.</param>
        internal static void CapLimit(TableDataOrderRequest request, long maxAllowedRows, out long limit, out long lookAhead)
        {
            limit = request.MaxRowCount;
            lookAhead = request.LookAheadCount;
            if (lookAhead < 0)
                lookAhead = 0;
            if (maxAllowedRows <= 0)
                return;
            if ((limit <= 0) || (limit > maxAllowedRows))
                limit = maxAllowedRows;
            var left = maxAllowedRows - limit;
            if (lookAhead > left)
                lookAhead = left;
        }

        /// <summary>
        /// Get the searchable texts of a row, ordered by descending <see cref="TableDataSearchAttribute"/> weight (default 1, members with a weight of zero or less are excluded):
        /// the public string fields and properties without a <see cref="TableDataIgnoreAttribute"/> (i.e. the string columns of <typeparamref name="T"/> itself, hidden ones included),
        /// plus non-public or ignored string members that have a <see cref="TableDataSearchAttribute"/>. Compiler generated members (backing fields) are never searched.
        /// Null if the type has no searchable members.
        /// </summary>
        static readonly LazyFn<Func<T, String[]>> GetTexts;

        /// <summary>
        /// Put the searchable texts of a row (the same texts as <see cref="GetTexts"/>) into an existing array (of at least that many texts).
        /// Null if the type has no searchable members.
        /// </summary>
        static readonly LazyFn<Action<T, String[]>> FillTexts;

        /// <summary>
        /// A texts array of the thread, used when a row is ranked by the default search (no array per row)
        /// </summary>
        [ThreadStatic]
        static String[] TextsBuffer;

        /// <summary>
        /// The ranker weight of each text returned by <see cref="GetTexts"/> (same order): the <see cref="TableDataSearchAttribute"/> weight (default 1)
        /// times 0.95 per preceding searched member, see <see cref="ITextRanker.Rank(double[], string[])"/>.
        /// Null if the type has no searchable members.
        /// </summary>
        static readonly double[] SearchWeights;

        /// <summary>
        /// The text search of a request: a row matches when every word and number of the search text is found in its searched texts (AND,
        /// in any of the texts; UX guide LST-7 "all words must match"), the matches are ordered by the rank of the whole search text.
        /// Each word is tested with a ranker of its own (<see cref="ITextSearch.CreateRanker(string)"/> of the word), so a custom search keeps its own
        /// matching per word. A search text with one word is a plain ranked search.
        /// </summary>
        /// <param name="data">The rows (filtered and sorted).</param>
        /// <param name="st">The trimmed, non empty search text.</param>
        /// <param name="search">The text search, null for <see cref="TableDataTools.DefaultSearch"/>.</param>
        /// <returns>The matching rows by descending rank, the input if the type has no searchable members.</returns>
        static IEnumerable<T> TextSearch(IEnumerable<T> data, String st, ITextSearch search)
        {
            var rank = CreateRank(st, search);
            if (rank == null)
                return data;
            return TextSearch(data, rank);
        }

        static IEnumerable<T> TextSearch(IEnumerable<T> data, Func<T, double> rank)
            => Ranked(data, rank).OrderByDescending(x => x.Item1).Select(x => x.Item2);

        static IEnumerable<ValueTuple<double, T>> Ranked(IEnumerable<T> data, Func<T, double> rank)
        {
            ArgumentNullException.ThrowIfNull(data, "source");
            foreach (var x in data)
            {
                var r = rank(x);
                if (r > 0.0)
                    yield return ValueTuple.Create(r, x);
            }
        }

        /// <summary>
        /// Sort data and apply the text search of a request, the result is the same as <see cref="Sort(string[], IEnumerable{T})"/> followed by <see cref="TextSearch(IEnumerable{T}, string, ITextSearch)"/>:
        /// the matching rows by descending rank, rows with the same rank in the sort order.
        /// Only the matching rows are sorted (one sort: by rank, then by the sort order), not every row before the search.
        /// </summary>
        /// <param name="o">Column names to sort by, see <see cref="Sort(string[], IEnumerable{T})"/>.</param>
        /// <param name="data">The rows (filtered).</param>
        /// <param name="st">The trimmed, non empty search text.</param>
        /// <param name="search">The text search, null for <see cref="TableDataTools.DefaultSearch"/>.</param>
        /// <returns>The matching rows by descending rank and then in the sort order, the sorted input if the type has no searchable members.</returns>
        static IEnumerable<T> SortAndTextSearch(String[] o, IEnumerable<T> data, String st, ITextSearch search)
        {
            if (data == null)
                return TextSearch(Sort(o, data), st, search);
            var rank = CreateRank(st, search);
            if (rank == null)
                return Sort(o, data);
            //  By rank, then by the sort order (the same order as a stable sort by rank of the sorted rows)
            IEnumerable<T> byRank = data.Where(x => rank(x) > 0.0).OrderByDescending(rank);
            var sorted = Sort(o, byRank, false);
            if (!ReferenceEquals(sorted, byRank))
                return sorted;
            //  No sort order: every row is ranked once
            return TextSearch(data, rank);
        }

        /// <summary>
        /// The rank function of a search text: the rank of the whole text, 0 when any of its words (more than one) isn't found
        /// </summary>
        /// <param name="st">The trimmed, non empty search text.</param>
        /// <param name="search">The text search, null for <see cref="TableDataTools.DefaultSearch"/>.</param>
        /// <returns>The rank of a row (0 for no match), null if the type has no searchable members.</returns>
        static Func<T, double> CreateRank(String st, ITextSearch search)
        {
            var sw = SearchWeights;
            if (sw == null)
                return null;
            var s = search ?? TableDataTools.DefaultSearch;
            if (s is SimpleTextSearch simple)
            {
                //  The default search: one ranker that tests every word (the texts are lower cased and scanned once per row),
                //  the texts of a row are put in an array of the thread (nothing is allocated per row)
                var all = simple.CreateAllWordsRanker(st);
                var fill = FillTexts.Get();
                return x =>
                {
                    var texts = TextsBuffer ?? new String[sw.Length];
                    TextsBuffer = null;
                    fill(x, texts);
                    var r = all.Rank(sw, texts);
                    Array.Clear(texts);
                    TextsBuffer = texts;
                    return r;
                };
            }
            var gt = GetTexts.Get();
            var ranker = s.CreateRanker(st);
            var words = st.ExtractWordsAndNumbers().Select(x => x.FastToLower()).Distinct(StringComparer.Ordinal).ToArray();
            var each = words.Length > 1 ? words.Select(s.CreateRanker).ToArray() : null;
            return x =>
            {
                var texts = gt(x);
                var r = ranker.Rank(sw, texts);
                if ((r > 0.0) && (each != null))
                {
                    foreach (var e in each)
                    {
                        if (e.Rank(sw, texts) > 0.0)
                            continue;
                        r = 0;
                        break;
                    }
                }
                return r;
            };
        }

        /// <summary>
        /// Process a table request: filter, sort, text search (results ordered by rank), skip, limit (with look ahead) and extract rows.
        /// </summary>
        /// <param name="request">The request, may not be null.</param>
        /// <param name="data">The source data.</param>
        /// <param name="title">The table title, only set when the columns are included.</param>
        /// <param name="search">The text search to use, defaults to <see cref="TableDataTools.DefaultSearch"/>.</param>
        /// <param name="maxAllowedRows">Server side cap on the number of rows returned (and rows + look ahead), see <see cref="CapLimit"/>.
        /// Zero or negative disables the cap (only for trusted server side callers).</param>
        /// <returns>The table. Columns and title are omitted if the request change counter matches (see <see cref="TableDataTools.HandleCc(TableData, long, TableDataColumn[], string)"/>).</returns>
        /// <remarks>
        /// Any exception during processing (including from the source enumerable) is swallowed and results in an empty table.
        /// A <see cref="TableDataOrderRequest.MaxRowCount"/> that is zero or negative (no limit), or above <paramref name="maxAllowedRows"/>, is limited to <paramref name="maxAllowedRows"/>.
        /// </remarks>
        public static TableData Get(TableDataRequest request, IEnumerable<T> data, String title, ITextSearch search = null, long maxAllowedRows = TableDataTools.DefaultMaxAllowedRows)
        {
            long count = 0;
            TableDataRow[] rows = Empty;
            try
            {
                //  Filter and sort
                var st = request.SearchText?.Trim();
                if (String.IsNullOrEmpty(st))
                    data = SortAndFilter(request, data);
                else
                    //  Text search (only the matching rows are sorted)
                    data = SortAndTextSearch(request.Order, Filter(request.Filters, data), st, search);
                //  Skip
                data = SkipLong(data, request.Row);
                CapLimit(request, maxAllowedRows, out var limit, out var lookAhead);
                rows = ExtractGet(out count, TakeRead(data, limit, lookAhead), limit, lookAhead);
                count += Math.Max(0, request.Row);
            }
            catch
            {
            }
            return new TableData
            {
                Rows = rows,
                RowCount = count,
            }.HandleCc(request.Cc, Cols, title).WithDefaultOrder(DefaultOrder).WithCard(Card);
        }

        /// <summary>
        /// Same as <see cref="Get"/> but returns the row objects in a typed table with the <see cref="TypedCols"/> columns.
        /// </summary>
        /// <typeparam name="R">The typed table type to create.</typeparam>
        /// <param name="request">The request, may not be null.</param>
        /// <param name="data">The source data.</param>
        /// <param name="title">The table title, only set when the columns are included.</param>
        /// <param name="search">The text search to use, defaults to <see cref="TableDataTools.DefaultSearch"/>.</param>
        /// <param name="maxAllowedRows">Server side cap on the number of rows returned (and rows + look ahead), see <see cref="CapLimit"/>.
        /// Zero or negative disables the cap (only for trusted server side callers).</param>
        /// <returns>The typed table.</returns>
        /// <remarks>Any exception during processing is swallowed and results in an empty table.</remarks>
        public static R GetTyped<R>(TableDataRequest request, IEnumerable<T> data, String title, ITextSearch search = null, long maxAllowedRows = TableDataTools.DefaultMaxAllowedRows) where R : TypedTableData<T>, new()
        {
            long count = 0;
            T[] rows = EmptyT;
            //  A configuration error (a protected member a copy can't mask): thrown, not served as an empty table
            if (ProtectRowError != null)
                throw new InvalidOperationException(ProtectRowError);
            try
            {
                //  Filter and sort
                var st = request.SearchText?.Trim();
                if (String.IsNullOrEmpty(st))
                    data = SortAndFilter(request, data);
                else
                    //  Text search (only the matching rows are sorted)
                    data = SortAndTextSearch(request.Order, Filter(request.Filters, data), st, search);
                //  Skip
                data = SkipLong(data, request.Row);
                CapLimit(request, maxAllowedRows, out var limit, out var lookAhead);
                rows = ExtractTypedGet(out count, TakeRead(data, limit, lookAhead), limit, lookAhead);
                count += Math.Max(0, request.Row);
            }
            catch
            {
            }
            return new R
            {
                Rows = rows,
                RowCount = count,
            }.HandleCc<T, R>(request.Cc, TypedCols, title).WithDefaultOrder(DefaultOrder).WithCard(Card);

        }





    }




}
