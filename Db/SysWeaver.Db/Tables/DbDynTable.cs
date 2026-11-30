using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// A table bound WITHOUT a row type: the columns come from the catalog (DbTableInfo).
    /// For generic tools: table browsers (TableData), exports, admin / debug pages, scripts over tables nobody wrote a type for.
    ///
    /// No type is emitted per table (unlike TableDataTools.GetDynType): values are read with typed GetFieldValue&lt;TColumn&gt; per column
    /// into columnar storage (<see cref="DbDynRows"/>), or exposed from the reader row by row (<see cref="DbDynRow"/>).
    /// Column types without a natural CLR type (PostgreSql inet / interval / ranges, MySql SET / BIT(n &gt; 1) / YEAR / geometry ...) are read as
    /// their text form (ClrType = String, cast to text in the SELECT), so every column can be shown.
    /// Selects without a Limit get DefaultLimit (10000): a dynamic select can never read a whole multi TB table by accident.
    /// Read only by design: writes go through typed tables or raw SQL.
    /// </summary>
    public sealed class DbDynTable : IDbSqlContext
    {
        /// <summary>
        /// The row cap of a select / stream without a Limit
        /// </summary>
        internal const int DefaultLimit = 10000;

        public Database Db => TheDb;
        public DbDialect Dialect => TheDb.Dialect;
        public DbTableRef Ref => TheInfo.Ref;
        public String Name => Ref.Name;

        /// <summary>
        /// The catalog description this binding was made from
        /// </summary>
        public DbTableInfo Info => TheInfo;

        /// <summary>
        /// The columns (ClrType = String for the columns that are read as text)
        /// </summary>
        public IReadOnlyList<DbColumnInfo> Columns => TheColumns;

        /// <summary>
        /// Column ordinal by name, -1 if missing
        /// </summary>
        public int IndexOf(ReadOnlySpan<char> column)
        {
            var cs = TheColumns;
            for (var i = 0; i < cs.Length; ++i)
                if (column.SequenceEqual(cs[i].Name))
                    return i;
            for (var i = 0; i < cs.Length; ++i)
                if (column.Equals(cs[i].Name, StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }

        /// <summary>
        /// Quoted column for raw SQL
        /// </summary>
        public DbColumnRef Col(String column) => new DbColumnRef(Quoted[Require(column)], null);

        /// <summary>
        /// True if the column is the first column of some index (or the primary key): cheap to filter / sort on.
        /// The TableData integration only allows filters / sorting on these by default (a filter on a non indexed column of a 2 TB table is a full scan).
        /// </summary>
        public bool IsIndexed(String column)
        {
            var i = IndexOf(column);
            return i >= 0 && Indexed[i];
        }

#if DEBUG
        /// <summary>
        /// Debug only: the quoted table name
        /// </summary>
        public override String ToString() => Ref.Quoted;
#endif//DEBUG

        readonly Database TheDb;
        readonly DbTableInfo TheInfo;
        readonly DbColumnInfo[] TheColumns;
        /// <summary>
        /// Quoted column names
        /// </summary>
        internal readonly String[] Quoted;
        /// <summary>
        /// The select list expression per column (the quoted name, or a cast to text)
        /// </summary>
        internal readonly String[] SelectExpr;
        readonly bool[] Indexed;

        DbTextCache[] TextCaches;

        /// <summary>
        /// The string cache of a text column (shared by the results of the table, like the columns of a compiled row reader)
        /// </summary>
        internal DbTextCache TextCacheOf(DbColumnInfo column)
        {
            var i = Array.IndexOf(TheColumns, column);
            if (i < 0)
                return new DbTextCache();
            var c = TextCaches ??= new DbTextCache[TheColumns.Length];
            return c[i] ??= new DbTextCache();
        }

        internal DbDynTable(Database db, DbTableInfo info)
        {
            TheDb = db;
            TheInfo = info;
            var d = db.Dialect;
            var src = info.Columns;
            var n = src.Count;
            TheColumns = new DbColumnInfo[n];
            Quoted = new String[n];
            SelectExpr = new String[n];
            Indexed = new bool[n];
            for (var i = 0; i < n; ++i)
            {
                var c = src[i];
                var q = d.Quote(c.Name);
                Quoted[i] = q;
                if (c.Type.Kind == DbTypeKind.Custom || c.ClrType == null)
                {
                    TheColumns[i] = AsText(c);
                    SelectExpr[i] = CastToText(d, q);
                }
                else
                {
                    TheColumns[i] = c;
                    SelectExpr[i] = q;
                }
            }
            if (info.PrimaryKey != null && info.PrimaryKey.Count > 0)
                MarkIndexed(info.PrimaryKey[0]);
            if (info.Indices != null)
                foreach (var ix in info.Indices)
                    if (ix.Columns != null && ix.Columns.Count > 0 && ix.Columns[0].Column != null)
                        MarkIndexed(ix.Columns[0].Column);
        }

        void MarkIndexed(String column)
        {
            var i = IndexOf(column);
            if (i >= 0)
                Indexed[i] = true;
        }

        static DbColumnInfo AsText(DbColumnInfo c) => new DbColumnInfo
        {
            Name = c.Name,
            Ordinal = c.Ordinal,
            RawType = c.RawType,
            Type = c.Type,
            Nullable = c.Nullable,
            Identity = c.Identity,
            PrimaryKey = c.PrimaryKey,
            Default = c.Default,
            DefaultName = c.DefaultName,
            Computed = c.Computed,
            CharSet = c.CharSet,
            Collation = c.Collation,
            Comment = c.Comment,
            ClrType = typeof(String),
        };

        static String CastToText(DbDialect d, String quoted)
        {
            var w = new DbSqlWriter(d, 64);
            try
            {
                d.WriteExpression(ref w, new DbCastNode { Value = new DbRawNode { Sql = quoted }, Type = new DbColumnType(DbTypeKind.Text) });
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        /// <summary>
        /// The ordinal of a column, an unknown name throws <see cref="DbTranslationException"/> (with the name as Member)
        /// </summary>
        internal int Require(String column)
        {
            ArgumentNullException.ThrowIfNull(column);
            var i = IndexOf(column);
            if (i < 0)
                throw new DbTranslationException(String.Concat("Column \"", column, "\" doesn't exist in ", Ref.Quoted, " (columns: ", ColumnNames(TheColumns), ")"), null, column);
            return i;
        }

        internal static String ColumnNames(IReadOnlyList<DbColumnInfo> cs)
        {
            var names = new String[cs.Count];
            for (var i = 0; i < names.Length; ++i)
                names[i] = cs[i].Name;
            return String.Join(", ", names);
        }
    }


    /// <summary>
    /// Select builder for dynamic tables, columns by name (validated against the catalog: an unknown column throws
    /// <see cref="DbTranslationException"/> with its Member, when the statement is built).
    /// </summary>
    public interface IDbDynSelect : IDbSqlContext
    {
        /// <summary>
        /// Typed value (no boxing), converted to the column's provider type
        /// </summary>
        IDbDynSelect Where<TValue>(String column, DbOp op, TValue value);
        IDbDynSelect Where(String column, DbOp op);
        IDbDynSelect Where([InterpolatedStringHandlerArgument("")] DbSqlHandler sql);
        IDbDynSelect OrderBy(String column);
        IDbDynSelect OrderByDesc(String column);
        IDbDynSelect Limit(int rows);
        IDbDynSelect Skip(long rows);
        /// <summary>
        /// Only read these columns (default all)
        /// </summary>
        IDbDynSelect Columns(params String[] columns);
        IDbDynSelect TimeoutSeconds(int seconds);
    }

    public enum DbOp
    {
        Eq,
        Ne,
        Lt,
        Le,
        Gt,
        Ge,
        /// <summary>
        /// value is a collection
        /// </summary>
        In,
        StartsWith,
        EndsWith,
        Contains,
        /// <summary>
        /// value is the pattern (not escaped)
        /// </summary>
        Like,
        IsNull,
        IsNotNull,
    }


    /// <summary>
    /// A buffered dynamic result in columnar form: one typed array per column (long[], String[], DateTime[] ...) plus a null bitmap.
    /// No object per row and no boxing while reading, arrays are pooled and returned on Dispose.
    /// </summary>
    public sealed class DbDynRows : IDisposable
    {
        public IReadOnlyList<DbColumnInfo> Columns => TheColumns;
        public int Count => TheCount;

        /// <summary>
        /// A whole column, typed, with its NULL mask (a NULL is default(TValue) in Values: always check IsNull).
        /// TValue must be the column's ClrType, else it throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.ColumnValueType"/>) naming
        /// the column and its type; an unknown name throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.UnknownColumn"/>).
        /// </summary>
        public DbDynColumn<TValue> Column<TValue>(int column)
        {
            var st = Store<TValue>(column);
            return new DbDynColumn<TValue>(new ReadOnlySpan<TValue>(st.Values, 0, TheCount), st.Nulls);
        }

        public DbDynColumn<TValue> Column<TValue>(String column) => Column<TValue>(Ordinal(column));

        /// <summary>
        /// A whole column by name as a NEW array (a copy, safe to keep after Dispose; a NULL is default(TValue), use Column / IsNull to tell
        /// them apart). Same type and name rules as <see cref="Column{TValue}(String)"/>.
        /// </summary>
        public TValue[] GetColumn<TValue>(String name)
        {
            var st = Store<TValue>(Ordinal(name));
            var a = new TValue[TheCount];
            Array.Copy(st.Values, a, TheCount);
            return a;
        }

        public TValue Get<TValue>(int row, int column)
        {
            var st = Store<TValue>(column);
            CheckRow(row);
            return st.Values[row];
        }

        /// <summary>
        /// One value by row index and column name (the name is resolved once per result, cached ordinal); NULL gives default(TValue). Same
        /// type and name rules as <see cref="Column{TValue}(String)"/>; a row outside 0 .. Count - 1 throws ArgumentOutOfRangeException.
        /// </summary>
        public TValue Get<TValue>(int row, String name) => Get<TValue>(row, Ordinal(name));

        public bool IsNull(int row, int column)
        {
            CheckColumn(column);
            CheckRow(row);
            return Stores[column].IsNull(row);
        }

        /// <summary>
        /// Boxed values of a row (for TableData rows / JSON), DBNull -> null
        /// </summary>
        public void CopyTo(int row, Span<Object> values)
        {
            CheckRow(row);
            var n = Math.Min(values.Length, Stores.Length);
            for (var i = 0; i < n; ++i)
                values[i] = Stores[i].Box(row);
        }

        public void Dispose()
        {
            var ss = Stores;
            if (ss == null)
                return;
            Stores = null;
            foreach (var s in ss)
                s.Release();
        }

#if DEBUG
        /// <summary>
        /// Debug only: rows and columns
        /// </summary>
        public override String ToString() => String.Concat(TheCount.ToString(), " rows x ", TheColumns.Length.ToString(), " columns (", DbDynTable.ColumnNames(TheColumns), ")");
#endif//DEBUG

        readonly DbColumnInfo[] TheColumns;
        readonly DbDynNames Names;
        DbDynStore[] Stores;
        int TheCount;

        /// <param name="columns">The columns of the result</param>
        /// <param name="capacity">Rows to make room for</param>
        /// <param name="table">The table the columns are of (its text caches are used)</param>
        internal DbDynRows(DbColumnInfo[] columns, int capacity, DbDynTable table)
        {
            TheColumns = columns;
            Names = new DbDynNames(columns);
            Stores = new DbDynStore[columns.Length];
            var text = table.Dialect.TextReader;
            for (var i = 0; i < columns.Length; ++i)
            {
                var c = columns[i];
                var s = Stores[i] = DbDynStore.Create(c.ClrType, capacity);
                if (text != null && c.ClrType == typeof(String) && c.Type.Kind is DbTypeKind.String or DbTypeKind.FixedString or DbTypeKind.Text)
                    s.UseText(text, table.TextCacheOf(c));
            }
        }

        /// <summary>
        /// Append the current row of the reader
        /// </summary>
        internal void Add(DbDataReader r)
        {
            var ss = Stores;
            var row = TheCount;
            for (var i = 0; i < ss.Length; ++i)
                ss[i].Read(r, i, row);
            TheCount = row + 1;
        }

        int Ordinal(String name) => Names.Ordinal(name);

        void CheckColumn(int column)
        {
            if (Stores == null)
                throw new DbUsageException("The dynamic result was disposed", DbUsageRule.Disposed);
            if ((uint)column >= (uint)TheColumns.Length)
                throw new DbUsageException(String.Concat("Column #", column.ToString(), " doesn't exist (columns: ", DbDynTable.ColumnNames(TheColumns), ")"), DbUsageRule.UnknownColumn);
        }

        void CheckRow(int row)
        {
            if ((uint)row >= (uint)TheCount)
                throw new ArgumentOutOfRangeException(nameof(row), row, String.Concat("The result has ", TheCount.ToString(), " rows"));
        }

        DbDynStore<TValue> Store<TValue>(int column)
        {
            CheckColumn(column);
            if (Stores[column] is DbDynStore<TValue> st)
                return st;
            throw DbDynNames.WrongType(TheColumns[column], typeof(TValue));
        }
    }


    /// <summary>
    /// A typed column of a DbDynRows result
    /// </summary>
    public readonly ref struct DbDynColumn<T>
    {
        public readonly ReadOnlySpan<T> Values;
        readonly ReadOnlySpan<ulong> Nulls;

        internal DbDynColumn(ReadOnlySpan<T> values, ReadOnlySpan<ulong> nulls)
        {
            Values = values;
            Nulls = nulls;
        }

        public bool IsNull(int row)
        {
            if ((uint)row >= (uint)Values.Length)
                throw new ArgumentOutOfRangeException(nameof(row));
            var w = row >> 6;
            return w < Nulls.Length && (Nulls[w] & (1UL << (row & 63))) != 0;
        }

        public int Count => Values.Length;
    }

    /// <summary>
    /// The current row of a dynamic stream (a thin view over the reader, valid until the next row).
    /// Get(String) resolves the name once per result (cached ordinal), unknown names throw <see cref="DbUsageException"/>
    /// (<see cref="DbUsageRule.UnknownColumn"/>) listing the columns; a TValue other than the column's ClrType throws
    /// <see cref="DbUsageException"/> (<see cref="DbUsageRule.ColumnValueType"/>).
    /// </summary>
    public sealed class DbDynRow
    {
        public IReadOnlyList<DbColumnInfo> Columns => TheColumns;

        public TValue Get<TValue>(int column)
        {
            if ((uint)column >= (uint)TheColumns.Length)
                throw new DbUsageException(String.Concat("Column #", column.ToString(), " doesn't exist (columns: ", DbDynTable.ColumnNames(TheColumns), ")"), DbUsageRule.UnknownColumn);
            if (TheColumns[column].ClrType != typeof(TValue))
                throw DbDynNames.WrongType(TheColumns[column], typeof(TValue));
            var r = R;
            return r.IsDBNull(column) ? default : DbDynStore<TValue>.ReadValue(r, column);
        }

        public TValue Get<TValue>(String column) => Get<TValue>(Names.Ordinal(column));

        public bool IsNull(int column)
        {
            if ((uint)column >= (uint)TheColumns.Length)
                throw new DbUsageException(String.Concat("Column #", column.ToString(), " doesn't exist (columns: ", DbDynTable.ColumnNames(TheColumns), ")"), DbUsageRule.UnknownColumn);
            return R.IsDBNull(column);
        }

        public void CopyTo(Span<Object> values)
        {
            var r = R;
            var n = Math.Min(values.Length, TheColumns.Length);
            for (var i = 0; i < n; ++i)
                values[i] = r.IsDBNull(i) ? null : DbDynStore.BoxValue(r, i, TheColumns[i].ClrType);
        }

#if DEBUG
        /// <summary>
        /// Debug only: the columns
        /// </summary>
        public override String ToString() => String.Concat("Dynamic row (", DbDynTable.ColumnNames(TheColumns), ")");
#endif//DEBUG

        readonly DbColumnInfo[] TheColumns;
        readonly DbDynNames Names;
        internal DbDataReader R;

        internal DbDynRow(DbColumnInfo[] columns)
        {
            TheColumns = columns;
            Names = new DbDynNames(columns);
        }
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// Column name resolution of a dynamic result (exact, then case insensitive; the last name is cached by reference)
    /// </summary>
    internal sealed class DbDynNames
    {
        readonly DbColumnInfo[] Columns;
        Dictionary<String, int> Exact;
        Dictionary<String, int> Folded;
        String LastName;
        int LastOrdinal;

        public DbDynNames(DbColumnInfo[] columns)
        {
            Columns = columns;
        }

        /// <summary>
        /// Results with more columns than this get dictionaries on the first name lookup (a result read by ordinal only makes none)
        /// </summary>
        const int Linear = 8;

        bool Find(String name, out int i)
        {
            var cols = Columns;
            if (cols.Length <= Linear)
            {
                for (i = 0; i < cols.Length; ++i)
                    if (String.Equals(cols[i].Name, name, StringComparison.Ordinal))
                        return true;
                for (i = 0; i < cols.Length; ++i)
                    if (String.Equals(cols[i].Name, name, StringComparison.OrdinalIgnoreCase))
                        return true;
                return false;
            }
            if (Folded == null)
            {
                var exact = new Dictionary<String, int>(cols.Length, StringComparer.Ordinal);
                var folded = new Dictionary<String, int>(cols.Length, StringComparer.OrdinalIgnoreCase);
                for (var k = 0; k < cols.Length; ++k)
                {
                    exact.TryAdd(cols[k].Name, k);
                    folded.TryAdd(cols[k].Name, k);
                }
                Exact = exact;
                Folded = folded;
            }
            return Exact.TryGetValue(name, out i) || Folded.TryGetValue(name, out i);
        }

        public int Ordinal(String name)
        {
            if (ReferenceEquals(name, LastName))
                return LastOrdinal;
            ArgumentNullException.ThrowIfNull(name);
            if (!Find(name, out var i))
                throw new DbUsageException(String.Concat("Column \"", name, "\" doesn't exist in the result (columns: ", DbDynTable.ColumnNames(Columns), ")"), DbUsageRule.UnknownColumn);
            LastOrdinal = i;
            LastName = name;
            return i;
        }

        public static DbUsageException WrongType(DbColumnInfo c, Type wanted)
            => new DbUsageException(String.Concat("Column \"", c.Name, "\" (", c.RawType, ") is read as ", c.ClrType?.Name, ", not as ", wanted.Name), DbUsageRule.ColumnValueType);

#if DEBUG
        /// <summary>
        /// Debug only: the columns
        /// </summary>
        public override String ToString() => DbDynTable.ColumnNames(Columns);
#endif//DEBUG
    }

    /// <summary>
    /// Shared boxes of bool and small integers (values of dynamic results and served tables; a box is never written)
    /// </summary>
    internal static class DbBoxes
    {
        const int Min = -16;
        const int Count = 16 + 1024;

        static readonly Object True = true;
        static readonly Object False = false;
        static readonly Object[] Ints = Make(i => (Object)i);
        static readonly Object[] Longs = Make(i => (Object)(long)i);

        static Object[] Make(Func<int, Object> f)
        {
            var r = new Object[Count];
            for (var i = 0; i < Count; ++i)
                r[i] = f(Min + i);
            return r;
        }

        public static Object Of(bool v) => v ? True : False;

        public static Object Of(int v)
        {
            var i = (uint)(v - Min);
            return i < Count ? Ints[i] : v;
        }

        public static Object Of(long v)
        {
            var i = (ulong)(v - Min);
            return i < Count ? Longs[i] : v;
        }
    }

    /// <summary>
    /// The storage of one column of a DbDynRows result (a pooled typed array + a null bitmap)
    /// </summary>
    internal abstract class DbDynStore
    {
        public ulong[] Nulls = Array.Empty<ulong>();

        public abstract void Read(DbDataReader r, int ordinal, int row);
        public abstract Object Box(int row);
        public abstract void Release();

        /// <summary>
        /// Read a text column through a string cache (DbDialect.TextReader): repeating values make no string per row
        /// </summary>
        public virtual void UseText(Func<DbDataReader, int, DbTextCache, String> read, DbTextCache cache)
        {
        }

        public bool IsNull(int row)
        {
            var w = row >> 6;
            return w < Nulls.Length && (Nulls[w] & (1UL << (row & 63))) != 0;
        }

        protected void SetNull(int row)
        {
            var w = row >> 6;
            if (w >= Nulls.Length)
                Array.Resize(ref Nulls, Math.Max(w + 1, Nulls.Length * 2));
            Nulls[w] |= 1UL << (row & 63);
        }

        static readonly ConcurrentDictionary<Type, Func<int, DbDynStore>> Factories = new();

        public static DbDynStore Create(Type clr, int capacity)
        {
            var f = Factories.GetOrAdd(clr ?? typeof(String), static t => (Func<int, DbDynStore>)typeof(DbDynStore<>).MakeGenericType(t).GetMethod(nameof(DbDynStore<int>.New)).CreateDelegate(typeof(Func<int, DbDynStore>)));
            return f(capacity);
        }

        /// <summary>
        /// A boxed value read as the column's CLR type
        /// </summary>
        public static Object BoxValue(DbDataReader r, int ordinal, Type clr)
        {
            var v = r.GetValue(ordinal);
            if (v is DBNull)
                return null;
            if (v is DateTime d && d.Kind == DateTimeKind.Unspecified)
                return DateTime.SpecifyKind(d, DateTimeKind.Utc);
            if (clr != null && v.GetType() != clr)
            {
                if (clr == typeof(String))
                    return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
                try
                {
                    return Convert.ChangeType(v, clr, System.Globalization.CultureInfo.InvariantCulture);
                }
                catch (Exception)
                {
                    return v;
                }
            }
            return v;
        }
    }

    internal sealed class DbDynStore<T> : DbDynStore
    {
        public T[] Values;

        Func<DbDataReader, int, DbTextCache, String> TextRead;
        DbTextCache TextCache;
        bool TextChecked;

        public override void UseText(Func<DbDataReader, int, DbTextCache, String> read, DbTextCache cache)
        {
            if (typeof(T) != typeof(String))
                return;
            TextRead = read;
            TextCache = cache;
        }

        DbDynStore(int capacity) => Values = ArrayPool<T>.Shared.Rent(Math.Max(16, capacity));

        public static DbDynStore New(int capacity) => new DbDynStore<T>(capacity);

        public static T ReadValue(DbDataReader r, int ordinal)
        {
            if (typeof(T) == typeof(DateTime))
            {
                var d = r.GetDateTime(ordinal);
                if (d.Kind == DateTimeKind.Unspecified)
                    d = DateTime.SpecifyKind(d, DateTimeKind.Utc);
                return Unsafe.As<DateTime, T>(ref d);
            }
            if (typeof(T) == typeof(String))
            {
                var o = r.GetValue(ordinal);
                var s = o as String ?? Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture);
                return Unsafe.As<String, T>(ref s);
            }
            // a ulong column of a server without unsigned integers (numeric(20) / decimal(20,0))
            if (typeof(T) == typeof(ulong) && r.GetFieldType(ordinal) == typeof(decimal))
            {
                var u = (ulong)r.GetDecimal(ordinal);
                return Unsafe.As<ulong, T>(ref u);
            }
            return r.GetFieldValue<T>(ordinal);
        }

        public override void Read(DbDataReader r, int ordinal, int row)
        {
            var a = Values;
            if (row >= a.Length)
            {
                var n = ArrayPool<T>.Shared.Rent(Math.Max(16, a.Length * 2));
                Array.Copy(a, n, row);
                if (a.Length > 0)
                    ArrayPool<T>.Shared.Return(a, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
                Values = a = n;
            }
            if (r.IsDBNull(ordinal))
            {
                a[row] = default;
                SetNull(row);
            }
            else if (typeof(T) == typeof(String) && TextRead != null && CanText(r, ordinal))
            {
                var s = TextRead(r, ordinal, TextCache);
                a[row] = Unsafe.As<String, T>(ref s);
            }
            else
                a[row] = ReadValue(r, ordinal);
        }

        /// <summary>
        /// The reader gives the column as a String (checked once per result)
        /// </summary>
        bool CanText(DbDataReader r, int ordinal)
        {
            if (TextChecked)
                return true;
            TextChecked = r.GetFieldType(ordinal) == typeof(String);
            if (!TextChecked)
                TextRead = null;
            return TextChecked;
        }

        public override Object Box(int row)
        {
            if (IsNull(row))
                return null;
            ref var v = ref Values[row];
            if (typeof(T) == typeof(bool))
                return DbBoxes.Of(Unsafe.As<T, bool>(ref v));
            if (typeof(T) == typeof(int))
                return DbBoxes.Of(Unsafe.As<T, int>(ref v));
            if (typeof(T) == typeof(long))
                return DbBoxes.Of(Unsafe.As<T, long>(ref v));
            return v;
        }

        public override void Release()
        {
            var a = Values;
            Values = Array.Empty<T>();
            if (a.Length > 0)
                ArrayPool<T>.Shared.Return(a, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
        }

#if DEBUG
        /// <summary>
        /// Debug only: the element type and capacity
        /// </summary>
        public override String ToString() => String.Concat(typeof(T).Name, "[", Values.Length.ToString(), "]");
#endif//DEBUG
    }

    /// <summary>
    /// The select builder of dynamic tables: every condition is a raw piece (shape text + typed values), assembled into one cached statement
    /// shape (values are always parameters, so the statement text is bounded by the columns / operators used)
    /// </summary>
    internal sealed class DbDynSelect : IDbDynSelect
    {
        readonly DbDynTable T;
        readonly List<(DbRawSql Piece, bool Parenthesize)> Wheres = new();
        readonly List<(int Column, bool Desc)> Orders = new();
        int? LimitRows;
        long SkipRows;
        int[] Cols;
        int? Timeout;

        /// <summary>
        /// Text written before the statement (DbTableData: the dialect's JSON EXPLAIN prefix), null = none. Part of the statement text (cache key).
        /// </summary>
        internal String Prefix;

        /// <summary>
        /// Text written right after the SELECT keyword (DbTableData: the dialect's server time limit hint), null = none. Part of the statement text.
        /// </summary>
        internal String SelectHint;

        public DbDynSelect(DbDynTable t) => T = t;

        public Database Db => T.Db;
        public DbDialect Dialect => T.Dialect;

        static String OpText(DbOp op) => op switch
        {
            DbOp.Eq => " = ",
            DbOp.Ne => " <> ",
            DbOp.Lt => " < ",
            DbOp.Le => " <= ",
            DbOp.Gt => " > ",
            DbOp.Ge => " >= ",
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Not a comparison"),
        };

        public IDbDynSelect Where<TValue>(String column, DbOp op, TValue value)
        {
            var c = T.Require(column);
            var q = T.Quoted[c];
            switch (op)
            {
                case DbOp.IsNull:
                case DbOp.IsNotNull:
                    return Where(column, op);
                case DbOp.Eq:
                case DbOp.Ne:
                    if (value is null)
                        return Where(column, op == DbOp.Eq ? DbOp.IsNull : DbOp.IsNotNull);
                    break;
                case DbOp.In:
                    if (value is null || DbRawListWriter<TValue>.Instance == null)
                        throw new ArgumentException(String.Concat("DbOp.In needs a collection of values (column \"", column, "\")"), nameof(value));
                    break;
                case DbOp.StartsWith:
                case DbOp.EndsWith:
                case DbOp.Contains:
                case DbOp.Like:
                    if (value is not String)
                        throw new ArgumentException(String.Concat("DbOp.", op.ToString(), " needs a String value (column \"", column, "\")"), nameof(value));
                    break;
                default:
                    if (value is null)
                        throw new ArgumentException(String.Concat("DbOp.", op.ToString(), " can't compare with NULL (column \"", column, "\"), use DbOp.IsNull / IsNotNull"), nameof(value));
                    break;
            }
            var h = new DbSqlHandler(q.Length + 8, 1, this);
            h.AppendLiteral(q);
            switch (op)
            {
                case DbOp.In:
                    h.AppendLiteral(" IN ");
                    h.AppendFormatted(value);
                    break;
                case DbOp.StartsWith:
                case DbOp.EndsWith:
                case DbOp.Contains:
                    {
                        var e = Dialect.EscapeLike((String)(Object)value);
                        h.AppendLiteral(" LIKE ");
                        h.AppendFormatted(op == DbOp.StartsWith ? String.Concat(e, "%") : op == DbOp.EndsWith ? String.Concat("%", e) : String.Concat("%", e, "%"));
                        if (Dialect.LikeEscapeClause != null)
                            h.AppendLiteral(Dialect.LikeEscapeClause);
                    }
                    break;
                case DbOp.Like:
                    h.AppendLiteral(" LIKE ");
                    h.AppendFormatted((String)(Object)value);
                    if (Dialect.LikeEscapeClause != null)
                        h.AppendLiteral(Dialect.LikeEscapeClause);
                    break;
                default:
                    h.AppendLiteral(OpText(op));
                    h.AppendFormatted(value);
                    break;
            }
            Wheres.Add((h.ToRaw(), false));
            return this;
        }

        public IDbDynSelect Where(String column, DbOp op)
        {
            var c = T.Require(column);
            if (op != DbOp.IsNull && op != DbOp.IsNotNull)
                throw new ArgumentException(String.Concat("DbOp.", op.ToString(), " needs a value (column \"", column, "\")"), nameof(op));
            var h = new DbSqlHandler(T.Quoted[c].Length + 12, 0, this);
            h.AppendLiteral(T.Quoted[c]);
            h.AppendLiteral(op == DbOp.IsNull ? " IS NULL" : " IS NOT NULL");
            Wheres.Add((h.ToRaw(), false));
            return this;
        }

        public IDbDynSelect Where([InterpolatedStringHandlerArgument("")] DbSqlHandler sql)
        {
            var r = sql.ToRaw();
            if (r != null)
                Wheres.Add((r, true));
            return this;
        }

        public IDbDynSelect OrderBy(String column)
        {
            Orders.Add((T.Require(column), false));
            return this;
        }

        public IDbDynSelect OrderByDesc(String column)
        {
            Orders.Add((T.Require(column), true));
            return this;
        }

        public IDbDynSelect Limit(int rows)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(rows);
            LimitRows = rows;
            return this;
        }

        public IDbDynSelect Skip(long rows)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(rows);
            SkipRows = rows;
            return this;
        }

        public IDbDynSelect Columns(params String[] columns)
        {
            ArgumentNullException.ThrowIfNull(columns);
            var l = new int[columns.Length];
            for (var i = 0; i < l.Length; ++i)
                l[i] = T.Require(columns[i]);
            Cols = l;
            return this;
        }

        public IDbDynSelect TimeoutSeconds(int seconds)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(seconds);
            Timeout = seconds;
            return this;
        }

        /// <summary>
        /// The selected columns (the select list order)
        /// </summary>
        public DbColumnInfo[] SelectedColumns()
        {
            var all = T.Columns;
            if (Cols == null)
            {
                var a = new DbColumnInfo[all.Count];
                for (var i = 0; i < a.Length; ++i)
                    a[i] = all[i];
                return a;
            }
            var l = new DbColumnInfo[Cols.Length];
            for (var i = 0; i < l.Length; ++i)
                l[i] = all[Cols[i]];
            return l;
        }

        /// <summary>
        /// The row cap of this select (the explicit Limit, else DefaultLimit)
        /// </summary>
        public int RowLimit => LimitRows ?? DbDynTable.DefaultLimit;

        /// <summary>
        /// Build the statement (count: SELECT COUNT(*) with the filter only)
        /// </summary>
        public DbSql Build(bool count)
        {
            var d = Dialect;
            var w = new DbSqlWriter(d, 256);
            var values = DbParamValues.Rent();
            var n = 0;
            try
            {
                if (Prefix != null)
                    w.Append(Prefix);
                w.Append("SELECT ");
                if (SelectHint != null)
                    w.Append(SelectHint);
                if (count)
                    w.Append("COUNT(*)");
                else
                {
                    if (Cols == null)
                        for (var i = 0; i < T.SelectExpr.Length; ++i)
                        {
                            if (i > 0)
                                w.Append(", ");
                            w.Append(T.SelectExpr[i]);
                        }
                    else
                        for (var i = 0; i < Cols.Length; ++i)
                        {
                            if (i > 0)
                                w.Append(", ");
                            w.Append(T.SelectExpr[Cols[i]]);
                        }
                }
                w.Append(" FROM ");
                w.Table(T.Ref);
                for (var i = 0; i < Wheres.Count; ++i)
                {
                    var (p, paren) = Wheres[i];
                    w.Append(i == 0 ? " WHERE " : " AND ");
                    if (paren)
                        w.Append('(');
                    w.Append(p.Shape);
                    if (paren)
                        w.Append(')');
                    p.Values.CopyTo(values, n);
                    n += p.ParamCount;
                }
                if (!count)
                {
                    for (var i = 0; i < Orders.Count; ++i)
                    {
                        w.Append(i == 0 ? " ORDER BY " : ", ");
                        w.Append(T.Quoted[Orders[i].Column]);
                        if (Orders[i].Desc)
                            w.Append(" DESC");
                    }
                    // the dialect's paging tail with markers (standard LIMIT m [OFFSET m], SQL Server OFFSET m ROWS FETCH NEXT m ROWS ONLY)
                    if (d.RawPaging(ref w, Orders.Count > 0, SkipRows > 0, DbSqlHandler.Marker))
                    {
                        values.Set(n++, (long)SkipRows);
                        values.Set(n++, RowLimit);
                    }
                    else
                    {
                        values.Set(n++, RowLimit);
                        if (SkipRows > 0)
                            values.Set(n++, SkipRows);
                    }
                }
                var st = DbRawSql.Statement(Db, d, w.Span, n, values, T.Ref, DbStatementKind.Select);
                var sql = new DbSql(st, values) { LogValues = Db.LogValues, TimeoutSeconds = Timeout };
                values = null;
                return sql;
            }
            finally
            {
                w.Dispose();
                if (values != null)
                    DbParamValues.Return(values);
            }
        }

        /// <summary>
        /// Return the pooled values of the pieces
        /// </summary>
        public void Release()
        {
            foreach (var (p, _) in Wheres)
                if (p.Values != null)
                {
                    DbParamValues.Return(p.Values);
                    p.Values = null;
                }
            Wheres.Clear();
        }

#if DEBUG
        /// <summary>
        /// Debug only: the table and the number of conditions
        /// </summary>
        public override String ToString() => String.Concat("Dynamic select on ", T.Ref.Quoted, ", ", Wheres.Count.ToString(), " conditions, ", Orders.Count.ToString(), " order terms");
#endif//DEBUG
    }

    /// <summary>
    /// The execution of the dynamic table operations of DbSession (select, stream, count)
    /// </summary>
    internal static class DbDynExec
    {
        static DbSql Build(DbDynTable table, Action<IDbDynSelect> query, bool count, out DbColumnInfo[] columns, out int limit)
        {
            ArgumentNullException.ThrowIfNull(table);
            var b = new DbDynSelect(table);
            try
            {
                query?.Invoke(b);
                columns = b.SelectedColumns();
                limit = b.RowLimit;
                return b.Build(count);
            }
            finally
            {
                b.Release();
            }
        }

        public static async ValueTask<DbDynRows> SelectAsync(DbSession s, DbDynTable table, Action<IDbDynSelect> query, String file, int line, CancellationToken ct)
        {
            using var sql = Build(table, query, false, out var columns, out var limit);
            var rows = new DbDynRows(columns, Math.Min(limit, 256), table);
            try
            {
                await using var r = await s.ReaderAsync(sql, ct, file, line);
                var inner = r.Inner;
                while (await r.ReadAsync(ct))
                    rows.Add(inner);
                return rows;
            }
            catch
            {
                rows.Dispose();
                throw;
            }
        }

        public static async IAsyncEnumerable<DbDynRow> StreamAsync(DbSession s, DbDynTable table, Action<IDbDynSelect> query, String file, int line, [EnumeratorCancellation] CancellationToken ct = default)
        {
            using var sql = Build(table, query, false, out var columns, out _);
            await using var r = await s.ReaderAsync(sql, ct, file, line);
            var row = new DbDynRow(columns) { R = r.Inner };
            while (await r.ReadAsync(ct))
                yield return row;
        }

        public static async ValueTask<long> CountAsync(DbSession s, DbDynTable table, Action<IDbDynSelect> query, String file, int line, CancellationToken ct)
        {
            using var sql = Build(table, query, true, out _, out _);
            await using var r = await s.ReaderAsync(sql, ct, file, line);
            if (!await r.ReadAsync(ct))
                return 0;
            var v = r.Inner.GetValue(0);
            return v is DBNull ? 0 : Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
