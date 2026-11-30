using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Data;

namespace SysWeaver.Db
{
    /// <summary>
    /// Serve a db table as <see cref="TableData"/> (the SysWeaver table UI / api format): filters, sorting, text search and paging are
    /// translated to SQL, only the requested page is read.
    ///
    /// Typed tables use the row type's TableData metadata (formats, titles, docs). Dynamic tables (<see cref="DbDynTable"/>) build the columns
    /// from the catalog: no type is emitted per table (unlike TableDataTools.GetDynType), rows are read straight into TableDataRow.Values.
    /// <code>
    /// // Any table in the db, no type needed (admin / debug page):
    /// var fn = await DbTableData.GetFnAsync(db, "Base_BetTime_UtcHour_Agent");
    /// TableData page = await fn(request);
    ///
    /// // A typed table:
    /// var data = await DbTableData.GetAsync(s, users.As&lt;DbUserAdminRow&gt;(), request, o => o.Title = "Users");
    /// </code>
    /// Big table safety (15 TB of tables), every limit is a <see cref="DbTableDataOptions"/> member:
    /// - only conditions that can SEEK are accepted by default (filters / sorting on other columns are refused), see AllowUnindexed;
    /// - a filtered / searched request is EXPLAINed first (plan only, never run) and refused when the plan reads more than MaxEstimatedRows
    ///   rows or more than MaxPartitionsScanned partitions (<see cref="DbTableDataRefusedException"/>);
    /// - the statements have a server side time limit (MySql MAX_EXECUTION_TIME, PostgreSql statement_timeout) next to the client timeout;
    /// - the row count is a look ahead ("at least N") or the catalog estimate, COUNT(*) only on request and only below MaxEstimatedRows;
    /// - OFFSET is capped (MaxSkip), the response has a byte budget (MaxBytes / MaxCellBytes).
    /// Every refusal happens before the page is read: a refused request costs at most the EXPLAIN.
    /// </summary>
    /// <remarks>
    /// Filter semantics (TableDataFilter): a filter without a value (null) is ignored, filters are ANDed, a filter on a column that is not
    /// served is refused. Values are parsed to the column's type (invariant culture, DateTime as UTC; an empty value on a non text column is
    /// NULL for Equals / NotEqual). NULL never matches a comparison, a range, a pattern or AnyOf; NotEqual and NoneOf match NULL (NULL equals
    /// no value, as in the in memory TableData). Invert is the exact complement of the filter (the rows it rejects, NULL included), for every
    /// operation. InRange is [min, max), OutsideRange is below min or above max (TableDataFilterOps). Text operations (Contains / StartsWith /
    /// EndsWith) need a text column; the column's collation decides case sensitivity (CaseSensitive is ignored: MySql _ci collations compare
    /// case insensitively, PostgreSql LIKE is case sensitive).
    /// Search (TableDataRequest.SearchText): every word of the text must match (a prefix match per word), see
    /// <see cref="DbTableDataOptions.SearchIndex"/> for where it searches. Rows are not ranked by relevance (the request order applies).
    /// Round trips per page: the page, + 1 EXPLAIN when the request is checked, + 1 transaction scoped time limit on PostgreSql (and its
    /// rollback), + 1 COUNT(*) for RowCount Exact.
    /// Thread safety: the static methods and the returned handlers are thread safe (one session per call of a handler).
    /// </remarks>
    public static class DbTableData
    {
        /// <summary>
        /// A typed table served through its physical table (the columns of T only, [DbSensitive] members are never served)
        /// </summary>
        public static async ValueTask<TableData> GetAsync<T>(DbSession s, DbTable<T> table, TableDataRequest request, Action<DbTableDataOptions> options = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(table);
            var (dyn, o) = await TypedAsync(table, options, ct);
            var (page, cols) = await GetCoreAsync(s, dyn, request, o, SensitiveOf(table.Db, dyn.Ref, table), ct);
            return page.HandleCc((request ?? DefaultRequest).Cc, cols, page.Title);
        }

        /// <summary>
        /// A dynamic table (columns from the catalog, sensitive columns never served)
        /// </summary>
        public static async ValueTask<TableData> GetAsync(DbSession s, DbDynTable table, TableDataRequest request, Action<DbTableDataOptions> options = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(table);
            var o = new DbTableDataOptions();
            options?.Invoke(o);
            var (page, cols) = await GetCoreAsync(s, table, request, o, SensitiveOf(table.Db, table.Ref, null), ct);
            return page.HandleCc((request ?? DefaultRequest).Cc, cols, page.Title);
        }

        /// <summary>
        /// Typed result (TypedTableData&lt;T&gt;, rows are T instances, for server side consumers)
        /// </summary>
        public static async ValueTask<TypedTableData<T>> GetTypedAsync<T>(DbSession s, DbTable<T> table, TableDataRequest request, Action<DbTableDataOptions> options = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(table);
            var (dyn, o) = await TypedAsync(table, options, ct);
            var (page, cols) = await GetCoreAsync(s, dyn, request, o, SensitiveOf(table.Db, dyn.Ref, table), ct);
            var map = table.Map;
            var members = new DbMember[cols.Length];
            foreach (var m in map.Members)
                for (var i = 0; i < cols.Length; ++i)
                    if (String.Equals(cols[i].Name, m.Column, StringComparison.OrdinalIgnoreCase))
                        members[i] = m;
            var rows = new T[page.Rows.Length];
            for (var r = 0; r < rows.Length; ++r)
            {
                Object row = map.Create();
                var values = page.Rows[r].Values;
                for (var i = 0; i < members.Length; ++i)
                {
                    var m = members[i];
                    var v = values[i];
                    if (m == null || v == null)
                        continue;
                    m.SetBoxed(row, ConvertTo(v, Nullable.GetUnderlyingType(m.Type) ?? m.Type));
                }
                rows[r] = (T)row;
            }
            var res = new TypedTableData<T> { Rows = rows, RefreshRate = page.RefreshRate };
            res.CopyFrom(page);
            return res.HandleCc((request ?? DefaultRequest).Cc, cols, page.Title);
        }

        /// <summary>
        /// A request handler for ONE table chosen by code (the async counterpart of TableDataTools.GetStaticTableFn).
        /// Binds the dynamic table once (catalog read), each call opens a session, reads one page and returns it.
        /// Returns null if the table doesn't exist. Never pass a table name that came from a request: use GetBrowserFn for that.
        /// </summary>
        public static async ValueTask<Func<TableDataRequest, ValueTask<TableData>>> GetFnAsync(Database db, String table, Action<DbTableDataOptions> options = null, String schema = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(db);
            ArgumentException.ThrowIfNullOrEmpty(table);
            var dyn = await db.DynTableAsync(table, schema, ct);
            if (dyn == null)
                return null;
            var o = new DbTableDataOptions();
            options?.Invoke(o);
            var sensitive = SensitiveOf(db, dyn.Ref, null);
            return async request =>
            {
                await using var s = await db.OpenAsync();
                var (page, cols) = await GetCoreAsync(s, dyn, request, o, sensitive, default);
                return page.HandleCc((request ?? DefaultRequest).Cc, cols, page.Title);
            };
        }

        /// <summary>
        /// A "browse any table" handler for admin pages, where the table name comes from the request.
        /// allowTable is REQUIRED (an allow list or rule, ex: name => name.StartsWith("Log_")): there is no "any table" default.
        /// Sensitive columns ([DbSensitive] on a row type bound to the table, the exact names of DbParams.SensitiveColumns) are never served by
        /// the dynamic path, the same as on typed tables: never selected, filtered, sorted or searched.
        /// A table name that is not allowed throws UnauthorizedAccessException, an unknown one ArgumentException.
        /// </summary>
        public static Func<String, TableDataRequest, ValueTask<TableData>> GetBrowserFn(Database db, Func<String, bool> allowTable, Action<DbTableDataOptions> options = null, String schema = null)
        {
            ArgumentNullException.ThrowIfNull(db);
            ArgumentNullException.ThrowIfNull(allowTable);
            var o = new DbTableDataOptions();
            options?.Invoke(o);
            var tables = new ConcurrentDictionary<String, DbDynTable>(StringComparer.Ordinal);
            return async (name, request) =>
            {
                if (String.IsNullOrEmpty(name) || !allowTable(name))
                    throw new UnauthorizedAccessException(String.Concat("The table \"", name, "\" may not be browsed"));
                if (!tables.TryGetValue(name, out var dyn))
                {
                    dyn = await db.DynTableAsync(name, schema) ?? throw new ArgumentException(String.Concat("The table \"", name, "\" doesn't exist"), nameof(name));
                    dyn = tables.GetOrAdd(name, dyn);
                }
                await using var s = await db.OpenAsync();
                var (page, cols) = await GetCoreAsync(s, dyn, request, o, SensitiveOf(db, dyn.Ref, null), default);
                return page.HandleCc((request ?? DefaultRequest).Cc, cols, page.Title);
            };
        }

        /// <summary>
        /// The columns a dynamic table is served with (from the catalog: name, TableData type name from DbColumnInfo.ClrType, sort / filter
        /// flags from the indices, the column comment as description). Exposed so callers can tweak titles / formats once and pass them in options.
        /// </summary>
        public static TableDataColumn[] GetColumns(DbDynTable table, DbTableDataOptions options = null)
        {
            ArgumentNullException.ThrowIfNull(table);
            var (cols, _) = Columns(table, options ?? new DbTableDataOptions(), SensitiveOf(table.Db, table.Ref, null));
            return cols;
        }

        #region Implementation

        static readonly TableDataRequest DefaultRequest = new TableDataRequest();

        /// <summary>
        /// The most words a search text may have (each word is one condition)
        /// </summary>
        internal const int MaxSearchWords = 8;

        static async ValueTask<(DbDynTable, DbTableDataOptions)> TypedAsync<T>(DbTable<T> table, Action<DbTableDataOptions> options, CancellationToken ct)
        {
            var dyn = await table.Db.DynTableAsync(table.Name, table.Schema, ct) ?? throw new ArgumentException(String.Concat("The table ", table.Ref.Quoted, " doesn't exist"), nameof(table));
            var o = new DbTableDataOptions { Title = typeof(T).Name };
            options?.Invoke(o);
            if (o.Columns == null)
            {
                var names = new List<String>();
                foreach (var m in table.Map.Members)
                    names.Add(m.Column);
                o.Columns = names;
            }
            return (dyn, o);
        }

        /// <summary>
        /// Column names that are never served: DbParams.SensitiveColumns and the [DbSensitive] members of the row types bound to the table
        /// </summary>
        static HashSet<String> SensitiveOf(Database db, DbTableRef r, DbTable typed)
        {
            var set = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            var p = db.Params?.SensitiveColumns;
            if (p != null)
                foreach (var n in p)
                    if (!String.IsNullOrEmpty(n))
                        set.Add(n);
            void Add(DbTable t)
            {
                foreach (var c in t.Def.Columns)
                    if (c.Member?.Info != null && SensitiveMembers.GetOrAdd(c.Member.Info, static m => Attribute.IsDefined(m, typeof(DbSensitiveAttribute), true)))
                        set.Add(c.Name);
            }
            if (typed != null)
                Add(typed);
            foreach (var t in db.BoundTables)
                if (String.Equals(t.Name, r.Name, StringComparison.OrdinalIgnoreCase) && String.Equals(t.Schema, r.Schema, StringComparison.OrdinalIgnoreCase))
                    Add(t);
            return set;
        }

        static readonly System.Collections.Concurrent.ConcurrentDictionary<System.Reflection.MemberInfo, bool> SensitiveMembers = new();

        static bool IsBig(DbColumnInfo c) => c.Type.Kind == DbTypeKind.Text || c.Type.Kind == DbTypeKind.Blob || c.Type.Kind == DbTypeKind.Json;

        /// <summary>
        /// A column that can be compared as text (LIKE): read as a String and not a text cast of a custom type
        /// </summary>
        static bool IsText(DbColumnInfo c) => c.ClrType == typeof(String) && c.Type.Kind != DbTypeKind.Custom;

        /// <summary>
        /// The indices that can seek (the primary key and plain indices: not full text, not partial)
        /// </summary>
        static List<IReadOnlyList<String>> SeekIndices(DbDynTable table) => TheSeekIndices.GetValue(table.Info, static i => SeekIndices(i));

        /// <summary>
        /// Per table description (immutable): its indices that can seek (read only lists)
        /// </summary>
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbTableInfo, List<IReadOnlyList<String>>> TheSeekIndices = new();

        static List<IReadOnlyList<String>> SeekIndices(DbTableInfo info)
        {
            var res = new List<IReadOnlyList<String>>();
            if (info.PrimaryKey != null && info.PrimaryKey.Count > 0)
                res.Add(info.PrimaryKey);
            if (info.Indices != null)
                foreach (var ix in info.Indices)
                {
                    if (ix.FullText || ix.Where != null || ix.Columns == null || ix.Columns.Count == 0)
                        continue;
                    var names = new String[ix.Columns.Count];
                    for (var i = 0; i < names.Length; ++i)
                        names[i] = ix.Columns[i].Column;
                    res.Add(names);
                }
            return res;
        }

        /// <summary>
        /// True if a condition (or the order) on the column can seek: the column leads an index, or follows index columns that all have an
        /// equality condition (equal: the columns with Equals / AnyOf / IS NULL conditions, null = none)
        /// </summary>
        static bool Seekable(List<IReadOnlyList<String>> indices, String column, HashSet<String> equal)
        {
            foreach (var cols in indices)
                for (var k = 0; k < cols.Count; ++k)
                {
                    if (String.Equals(cols[k], column, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (equal == null || !equal.Contains(cols[k]))
                        break;
                }
            return false;
        }

        /// <summary>
        /// The served columns and their ordinals in the dynamic table
        /// </summary>
        static (TableDataColumn[], int[]) Columns(DbDynTable table, DbTableDataOptions o, HashSet<String> sensitive)
        {
            var all = table.Columns;
            var ords = new List<int>(all.Count);
            if (o.Columns != null)
            {
                foreach (var n in o.Columns)
                {
                    var i = table.IndexOf(n);
                    if (i >= 0 && !sensitive.Contains(all[i].Name) && !ords.Contains(i))
                        ords.Add(i);
                }
            }
            else
                for (var i = 0; i < all.Count; ++i)
                    if (!sensitive.Contains(all[i].Name) && !IsBig(all[i]))
                        ords.Add(i);
            const TableDataColumnProps granted = TableDataColumnProps.CanSort | TableDataColumnProps.AnyFilters;
            var indices = SeekIndices(table);
            var cols = new TableDataColumn[ords.Count];
            for (var k = 0; k < cols.Length; ++k)
            {
                var c = all[ords[k]];
                var props = (TableDataColumnProps)0;
                if (o.AllowUnindexed || Seekable(indices, c.Name, null))
                {
                    props |= TableDataColumnProps.CanSort | TableDataColumnProps.Filter | TableDataColumnProps.OrderFilter;
                    if (IsText(c))
                        props |= TableDataColumnProps.TextFilter;
                }
                if (c.PrimaryKey)
                    props |= TableDataColumnProps.IsKey;
                var col = new TableDataColumn
                {
                    Name = c.Name,
                    Type = ServedType(c.ClrType).FullName,
                    Desc = c.Comment,
                    Title = c.Name,
                    Props = props,
                };
                if (o.ColumnOverrides != null && o.ColumnOverrides.TryGetValue(c.Name, out var ov) && ov != null)
                {
                    col.Title = ov.Title ?? col.Title;
                    col.Format = ov.Format ?? col.Format;
                    col.Desc = ov.Desc ?? col.Desc;
                    col.Props = ov.Props == 0 ? col.Props : (col.Props & (granted | TableDataColumnProps.IsKey)) | (ov.Props & ~granted);
                }
                cols[k] = col;
            }
            return (cols, ords.ToArray());
        }

        /// <summary>
        /// The type a value is served as (binary as hex text, DateOnly as DateTime)
        /// </summary>
        static Type ServedType(Type t)
        {
            if (t == typeof(byte[]))
                return typeof(String);
            if (t == typeof(DateOnly))
                return typeof(DateTime);
            return t ?? typeof(String);
        }

        static Object Served(Object v, int maxCell)
        {
            switch (v)
            {
                case null:
                    return null;
                case String s:
                    return s.Length > maxCell ? String.Concat(s.AsSpan(0, maxCell), "...") : s;
                case byte[] b:
                    return b.Length > maxCell / 2 ? String.Concat(Convert.ToHexString(b, 0, maxCell / 2), "...") : Convert.ToHexString(b);
                case DateOnly d:
                    return d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            }
            return v;
        }

        static Object ConvertTo(Object v, Type t)
        {
            if (v == null || t.IsInstanceOfType(v))
                return v;
            if (t == typeof(Guid))
                return v is String gs ? (gs.Length == 32 && !gs.Contains('-') ? new Guid(Convert.FromHexString(gs), true) : Guid.Parse(gs)) : v;
            if (t.IsEnum)
                return v is String es ? Enum.Parse(t, es, true) : Enum.ToObject(t, v);
            if (t == typeof(byte[]) && v is String hs)
                return Convert.FromHexString(hs);
            return Convert.ChangeType(v, t, CultureInfo.InvariantCulture);
        }

        static DbTableDataRefusedException Refuse(DbTableDataRefusal reason, String message, long value = 0, long limit = 0) => new DbTableDataRefusedException(message, reason, value, limit, null);

        /// <summary>
        /// A request filter value converted to the column's CLR type (no implicit casts on the server that would disable an index)
        /// </summary>
        static Object Parse(String s, Type t, String column)
        {
            try
            {
                if (t == typeof(String))
                    return s;
                var v = s.Trim();
                if (t == typeof(bool))
                {
                    if (v == "1" || String.Equals(v, "true", StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (v == "0" || String.Equals(v, "false", StringComparison.OrdinalIgnoreCase))
                        return false;
                    throw new FormatException("Not a boolean");
                }
                if (t == typeof(DateTime))
                    return DateTime.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                if (t == typeof(DateOnly))
                    return DateOnly.Parse(v, CultureInfo.InvariantCulture);
                if (t == typeof(TimeSpan))
                    return TimeSpan.Parse(v, CultureInfo.InvariantCulture);
                if (t == typeof(Guid))
                    return Guid.Parse(v);
                if (t == typeof(byte[]))
                    return Convert.FromHexString(v);
                return Convert.ChangeType(v, t, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException || ex is ArgumentException)
            {
                throw new DbTableDataRefusedException(String.Concat("The filter value \"", s, "\" is not a valid ", t.Name, " for the column \"", column, "\""), DbTableDataRefusal.BadValue, 0, 0, ex);
            }
        }

        static readonly ConcurrentDictionary<Type, Action<IDbDynSelect, String, DbOp, Object>> Wheres = new();

        static void WhereOf<T>(IDbDynSelect q, String column, DbOp op, Object value) => q.Where(column, op, (T)value);

        /// <summary>
        /// A typed condition through the builder (the value's own type: no boxed parameter)
        /// </summary>
        static void Where(IDbDynSelect q, String column, DbOp op, Object value)
        {
            var f = Wheres.GetOrAdd(value.GetType(), static t => (Action<IDbDynSelect, String, DbOp, Object>)typeof(DbTableData).GetMethod(nameof(WhereOf), BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(t).CreateDelegate(typeof(Action<IDbDynSelect, String, DbOp, Object>)));
            f(q, column, op, value);
        }

        /// <summary>
        /// The comma separated entries of a multi value filter (trimmed, empty entries dropped)
        /// </summary>
        static String[] Values(String s) => (s ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        static Array ParseAll(String s, Type t, String column)
        {
            var vs = Values(s);
            var a = Array.CreateInstance(t, vs.Length);
            for (var i = 0; i < vs.Length; ++i)
                a.SetValue(Parse(vs[i], t, column), i);
            return a;
        }

        /// <summary>
        /// The rendered form of one filter condition
        /// </summary>
        internal enum Shape : byte
        {
            Eq,
            Ne,
            Lt,
            Le,
            Gt,
            Ge,
            Like,
            NotLike,
            In,
            NotIn,
            /// <summary>
            /// c &gt;= a AND c &lt; b (InRange)
            /// </summary>
            HalfOpen,
            /// <summary>
            /// c &lt; a OR c &gt;= b (inverted InRange)
            /// </summary>
            NotHalfOpen,
            /// <summary>
            /// c &lt; a OR c &gt; b (OutsideRange)
            /// </summary>
            Outside,
            /// <summary>
            /// c &gt;= a AND c &lt;= b (inverted OutsideRange)
            /// </summary>
            Closed,
            IsNull,
            IsNotNull,
            /// <summary>
            /// Matches nothing (AnyOf without values)
            /// </summary>
            False,
        }

        /// <summary>
        /// One filter condition: column, shape and the parsed values (boxed values of the column's type)
        /// </summary>
        internal sealed class Cond
        {
            public String Column;
            public String Quoted;
            public Shape Shape;
            public Object A;
            public Object B;
            public Array List;
            /// <summary>
            /// "OR column IS NULL" (the complement of a condition on a nullable column, NotEqual / NoneOf)
            /// </summary>
            public bool OrNull;
            /// <summary>
            /// The shape can use an index range on its column
            /// </summary>
            public bool Seeks;
            /// <summary>
            /// The shape fixes the column to values (the next column of an index can seek)
            /// </summary>
            public bool Equality;

            public void Apply(IDbDynSelect q)
            {
                if (!OrNull)
                    switch (Shape)
                    {
                        case Shape.Eq:
                            Where(q, Column, DbOp.Eq, A);
                            return;
                        case Shape.Lt:
                            Where(q, Column, DbOp.Lt, A);
                            return;
                        case Shape.Le:
                            Where(q, Column, DbOp.Le, A);
                            return;
                        case Shape.Gt:
                            Where(q, Column, DbOp.Gt, A);
                            return;
                        case Shape.Ge:
                            Where(q, Column, DbOp.Ge, A);
                            return;
                        case Shape.Like:
                            q.Where(Column, DbOp.Like, (String)A);
                            return;
                        case Shape.In:
                            Where(q, Column, DbOp.In, List);
                            return;
                        case Shape.IsNull:
                            q.Where(Column, DbOp.IsNull);
                            return;
                        case Shape.IsNotNull:
                            q.Where(Column, DbOp.IsNotNull);
                            return;
                        case Shape.False:
                            q.Where($"{new DbRaw("1 = 0")}");
                            return;
                    }
                var t = List != null ? List.GetType().GetElementType() : A?.GetType() ?? typeof(String);
                Renderers.GetOrAdd(t, static x => (Action<IDbDynSelect, Cond>)typeof(Cond).GetMethod(nameof(RenderOf), BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(x).CreateDelegate(typeof(Action<IDbDynSelect, Cond>)))(q, this);
            }

            static readonly ConcurrentDictionary<Type, Action<IDbDynSelect, Cond>> Renderers = new();

            static String OpText(Shape s) => s switch
            {
                Shape.Eq => " = ",
                Shape.Ne => " <> ",
                Shape.Lt => " < ",
                Shape.Le => " <= ",
                Shape.Gt => " > ",
                Shape.Ge => " >= ",
                Shape.Like => " LIKE ",
                Shape.NotLike => " NOT LIKE ",
                _ => throw new ArgumentOutOfRangeException(nameof(s)),
            };

            static void Cmp<T>(ref DbSqlHandler h, String col, String op, Object v)
            {
                h.AppendLiteral(col);
                h.AppendLiteral(op);
                h.AppendFormatted((T)v);
            }

            /// <summary>
            /// The condition as a raw piece (parenthesized by the builder), values typed as T (the column's type: no implicit casts)
            /// </summary>
            static void RenderOf<T>(IDbDynSelect q, Cond c)
            {
                var col = c.Quoted;
                var h = new DbSqlHandler(48, 2, q);
                switch (c.Shape)
                {
                    case Shape.Eq:
                    case Shape.Ne:
                    case Shape.Lt:
                    case Shape.Le:
                    case Shape.Gt:
                    case Shape.Ge:
                    case Shape.Like:
                    case Shape.NotLike:
                        Cmp<T>(ref h, col, OpText(c.Shape), c.A);
                        break;
                    case Shape.In:
                    case Shape.NotIn:
                        h.AppendLiteral(col);
                        h.AppendLiteral(c.Shape == Shape.In ? " IN " : " NOT IN ");
                        h.AppendFormatted((T[])c.List);
                        break;
                    case Shape.HalfOpen:
                        Cmp<T>(ref h, col, " >= ", c.A);
                        h.AppendLiteral(" AND ");
                        Cmp<T>(ref h, col, " < ", c.B);
                        break;
                    case Shape.NotHalfOpen:
                        Cmp<T>(ref h, col, " < ", c.A);
                        h.AppendLiteral(" OR ");
                        Cmp<T>(ref h, col, " >= ", c.B);
                        break;
                    case Shape.Outside:
                        Cmp<T>(ref h, col, " < ", c.A);
                        h.AppendLiteral(" OR ");
                        Cmp<T>(ref h, col, " > ", c.B);
                        break;
                    case Shape.Closed:
                        Cmp<T>(ref h, col, " >= ", c.A);
                        h.AppendLiteral(" AND ");
                        Cmp<T>(ref h, col, " <= ", c.B);
                        break;
                    case Shape.IsNull:
                        h.AppendLiteral(col);
                        h.AppendLiteral(" IS NULL");
                        break;
                    case Shape.IsNotNull:
                        h.AppendLiteral(col);
                        h.AppendLiteral(" IS NOT NULL");
                        break;
                    case Shape.False:
                        h.AppendLiteral("1 = 0");
                        break;
                }
                if (c.OrNull)
                {
                    h.AppendLiteral(" OR ");
                    h.AppendLiteral(col);
                    h.AppendLiteral(" IS NULL");
                }
                q.Where(h);
            }

#if DEBUG
            /// <summary>
            /// Debug only: the column and the shape
            /// </summary>
            public override String ToString() => String.Concat(Column, " ", Shape.ToString(), OrNull ? " or null" : "", Seeks ? " (seeks)" : "");
#endif//DEBUG
        }

        static Shape Complement(Shape s) => s switch
        {
            Shape.Lt => Shape.Ge,
            Shape.Le => Shape.Gt,
            Shape.Gt => Shape.Le,
            Shape.Ge => Shape.Lt,
            _ => throw new ArgumentOutOfRangeException(nameof(s)),
        };

        static bool IsBlank(String s) => String.IsNullOrWhiteSpace(s);

        /// <summary>
        /// The conditions of the request filters (parsed, validated: every refusal happens here, before any statement)
        /// </summary>
        static List<Cond> Conditions(DbDynTable table, TableDataFilter[] filters, HashSet<String> served)
        {
            var res = new List<Cond>();
            if (filters == null)
                return res;
            var d = table.Dialect;
            foreach (var f in filters)
            {
                if (f == null || String.IsNullOrEmpty(f.ColName) || f.Value == null)
                    continue;
                var i = table.IndexOf(f.ColName);
                if (i < 0 || !served.Contains(table.Columns[i].Name))
                    throw Refuse(DbTableDataRefusal.NotServed, String.Concat("The column \"", f.ColName, "\" can't be filtered (not served)"));
                var c = table.Columns[i];
                var name = c.Name;
                var t = c.ClrType ?? typeof(String);
                var text = IsText(c);
                var nullable = c.Nullable;
                var inv = f.Invert;
                var cond = new Cond { Column = name, Quoted = table.Col(name).Quoted };
                switch (f.Op)
                {
                    case TableDataFilterOps.Equals:
                    case TableDataFilterOps.NotEqual:
                        {
                            var neg = (f.Op == TableDataFilterOps.NotEqual) ^ inv;
                            if (!text && IsBlank(f.Value))
                                cond.Shape = neg ? Shape.IsNotNull : Shape.IsNull;
                            else
                            {
                                cond.A = Parse(f.Value, t, name);
                                cond.Shape = neg ? Shape.Ne : Shape.Eq;
                                cond.OrNull = neg && nullable;
                            }
                        }
                        break;
                    case TableDataFilterOps.LessThan:
                    case TableDataFilterOps.LessEqual:
                    case TableDataFilterOps.GreaterThan:
                    case TableDataFilterOps.GreaterEqual:
                        {
                            if (!text && IsBlank(f.Value))
                                throw Refuse(DbTableDataRefusal.BadValue, String.Concat("The filter ", f.Op.ToString(), " on \"", name, "\" needs a value"));
                            cond.A = Parse(f.Value, t, name);
                            var s = f.Op switch
                            {
                                TableDataFilterOps.LessThan => Shape.Lt,
                                TableDataFilterOps.LessEqual => Shape.Le,
                                TableDataFilterOps.GreaterThan => Shape.Gt,
                                _ => Shape.Ge,
                            };
                            cond.Shape = inv ? Complement(s) : s;
                            cond.OrNull = inv && nullable;
                        }
                        break;
                    case TableDataFilterOps.StartsWith:
                    case TableDataFilterOps.EndsWith:
                    case TableDataFilterOps.Contains:
                        {
                            if (!text)
                                throw Refuse(DbTableDataRefusal.BadValue, String.Concat("The filter ", f.Op.ToString(), " needs a text column (\"", name, "\" is ", t.Name, ")"));
                            var e = d.EscapeLike(f.Value);
                            cond.A = f.Op == TableDataFilterOps.StartsWith ? String.Concat(e, "%") : f.Op == TableDataFilterOps.EndsWith ? String.Concat("%", e) : String.Concat("%", e, "%");
                            cond.Shape = inv ? Shape.NotLike : Shape.Like;
                            cond.OrNull = inv && nullable;
                        }
                        break;
                    case TableDataFilterOps.AnyOf:
                    case TableDataFilterOps.NoneOf:
                        {
                            var neg = (f.Op == TableDataFilterOps.NoneOf) ^ inv;
                            var list = ParseAll(f.Value, t, name);
                            if (list.Length == 0)
                            {
                                // AnyOf nothing matches no row, NoneOf nothing matches every row (no condition)
                                if (neg)
                                    continue;
                                cond.Shape = Shape.False;
                            }
                            else
                            {
                                cond.List = list;
                                cond.Shape = neg ? Shape.NotIn : Shape.In;
                                cond.OrNull = neg && nullable;
                            }
                        }
                        break;
                    case TableDataFilterOps.InRange:
                    case TableDataFilterOps.OutsideRange:
                        {
                            var vs = Values(f.Value);
                            if (vs.Length != 2)
                                throw Refuse(DbTableDataRefusal.BadValue, String.Concat(f.Op.ToString(), " needs two values \"min,max\" (column \"", name, "\")"));
                            cond.A = Parse(vs[0], t, name);
                            cond.B = Parse(vs[1], t, name);
                            if (f.Op == TableDataFilterOps.InRange)
                                cond.Shape = inv ? Shape.NotHalfOpen : Shape.HalfOpen;
                            else
                                cond.Shape = inv ? Shape.Closed : Shape.Outside;
                            cond.OrNull = inv && nullable;
                        }
                        break;
                    default:
                        throw Refuse(DbTableDataRefusal.BadValue, String.Concat("The filter ", f.Op.ToString(), " is not supported (column \"", name, "\")"));
                }
                cond.Seeks = cond.Shape switch
                {
                    Shape.Ne or Shape.NotIn or Shape.NotLike or Shape.IsNotNull => false,
                    Shape.Like => f.Op == TableDataFilterOps.StartsWith,
                    _ => true,
                };
                cond.Equality = cond.Shape is Shape.Eq or Shape.In or Shape.IsNull;
                res.Add(cond);
            }
            return res;
        }

        /// <summary>
        /// The words of a search text (runs of letters and digits)
        /// </summary>
        internal static List<String> Words(String text)
        {
            var res = new List<String>();
            var start = -1;
            for (var i = 0; i <= text.Length; ++i)
            {
                var w = i < text.Length && Char.IsLetterOrDigit(text[i]);
                if (w && start < 0)
                    start = i;
                else if (!w && start >= 0)
                {
                    var word = text.Substring(start, i - start);
                    if (!res.Contains(word))
                        res.Add(word);
                    start = -1;
                }
            }
            return res;
        }

        /// <summary>
        /// The full text index to search (null = none): the named one (request, else options), else the one named "FullText", else the first.
        /// An index that covers a sensitive column is never used; a named index that doesn't exist (or covers a sensitive column) is refused.
        /// </summary>
        static DbIndexInfo FullTextIndex(DbDynTable table, String name, HashSet<String> sensitive)
        {
            DbIndexInfo first = null;
            var named = !String.IsNullOrEmpty(name);
            if (table.Info.Indices != null)
                foreach (var ix in table.Info.Indices)
                {
                    if (!ix.FullText || ix.Columns == null || ix.Columns.Count == 0)
                        continue;
                    if (named && !String.Equals(ix.Name, name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var ok = true;
                    foreach (var c in ix.Columns)
                        if (c.Column == null || sensitive.Contains(c.Column) || table.IndexOf(c.Column) < 0)
                            ok = false;
                    if (!ok)
                        continue;
                    if (named || String.Equals(ix.Name, "FullText", StringComparison.OrdinalIgnoreCase))
                        return ix;
                    first ??= ix;
                }
            if (named)
                throw Refuse(DbTableDataRefusal.NoSearch, String.Concat("The full text index \"", name, "\" doesn't exist on ", table.Ref.Quoted, " (or covers a column that is never served)"));
            return first;
        }

        /// <summary>
        /// The condition of a search text (null = no search): MATCH over a full text index, else LIKE over the text columns
        /// </summary>
        static Action<IDbDynSelect> Search(DbDynTable table, TableDataRequest request, DbTableDataOptions o, TableDataColumn[] cols, HashSet<String> sensitive, bool planned)
        {
            var text = request.SearchText?.Trim();
            if (String.IsNullOrEmpty(text))
                return null;
            var words = Words(text);
            if (words.Count == 0)
                return null;
            if (words.Count > MaxSearchWords)
                throw Refuse(DbTableDataRefusal.BadValue, String.Concat("The search text has ", words.Count.ToString(), " words, at most ", MaxSearchWords.ToString(), " are allowed"), words.Count, MaxSearchWords);
            var d = table.Dialect;
            var ft = d.Caps.FullText ? FullTextIndex(table, request.SearchIndex ?? o.SearchIndex, sensitive) : null;
            if (ft != null)
            {
                // MATCH(...) AGAINST (q IN BOOLEAN MODE) / to_tsvector(...) @@ to_tsquery(q): rendered by the dialect, the query is a parameter
                var args = new DbExprNode[ft.Columns.Count + 1];
                args[0] = new DbRawNode { Sql = "\u0001" };
                for (var i = 0; i < ft.Columns.Count; ++i)
                    args[i + 1] = new DbRawNode { Sql = table.Col(ft.Columns[i].Column).Quoted, FullTextTable = table.Ref, FullTextIndex = ft.Name };
                var node = new DbFunctionNode { Function = request.SearchNatural ? DbSqlFunction.MatchPrefixes : DbSqlFunction.Match, Args = args, IsPredicate = true, Type = new DbColumnType(DbTypeKind.Bool) };
                var w = new DbSqlWriter(d, 128);
                String sql;
                try
                {
                    d.WritePredicate(ref w, node);
                    sql = w.ToText();
                }
                finally
                {
                    w.Dispose();
                }
                var at = sql.IndexOf('\u0001');
                var before = sql.Substring(0, at);
                var after = sql.Substring(at + 1);
                String query;
                if (request.SearchNatural)
                    query = d.PrefixSearchQuery(words);
                else
                    query = d.FullTextRewrite(null)?.Invoke(text) ?? text;
                return q => q.Where($"{new DbRaw(before)}{query}{new DbRaw(after)}");
            }
            // LIKE: a prefix match on the served text columns that lead an index (seeks), every word on any of them; AllowUnindexed: contains
            // on every served text column. Without a plan check only ONE column is searched (an OR over several columns can't be bounded).
            var indices = SeekIndices(table);
            var quoted = new List<String>();
            foreach (var col in cols)
            {
                var c = table.Columns[table.IndexOf(col.Name)];
                if (!IsText(c))
                    continue;
                if (!o.AllowUnindexed && !Seekable(indices, c.Name, null))
                    continue;
                quoted.Add(table.Col(c.Name).Quoted);
                if (!planned && !o.AllowUnindexed)
                    break;
            }
            if (quoted.Count == 0)
                throw Refuse(DbTableDataRefusal.NoSearch, String.Concat("The table ", table.Ref.Quoted, " has no searchable column (no full text index, no indexed text column)"));
            var patterns = new String[words.Count];
            for (var i = 0; i < patterns.Length; ++i)
            {
                var e = d.EscapeLike(words[i]);
                patterns[i] = o.AllowUnindexed ? String.Concat("%", e, "%") : String.Concat(e, "%");
            }
            var qs = quoted.ToArray();
            return q =>
            {
                foreach (var p in patterns)
                {
                    var h = new DbSqlHandler(32 * qs.Length, qs.Length, q);
                    for (var i = 0; i < qs.Length; ++i)
                    {
                        if (i > 0)
                            h.AppendLiteral(" OR ");
                        h.AppendLiteral(qs[i]);
                        h.AppendLiteral(" LIKE ");
                        h.AppendFormatted(p);
                    }
                    q.Where(h);
                }
            };
        }

        /// <summary>
        /// The columns of the partition key (the catalog's partition expression matched against the column names)
        /// </summary>
        static HashSet<String> PartitionKeys(DbDynTable table)
        {
            var res = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            var e = table.Info.Partitioning?.Expression;
            if (String.IsNullOrEmpty(e))
                return res;
            var start = -1;
            for (var i = 0; i <= e.Length; ++i)
            {
                var w = i < e.Length && (Char.IsLetterOrDigit(e[i]) || e[i] == '_' || e[i] == '$');
                if (w && start < 0)
                    start = i;
                else if (!w && start >= 0)
                {
                    var n = e.Substring(start, i - start);
                    var ci = table.IndexOf(n);
                    if (ci >= 0)
                        res.Add(table.Columns[ci].Name);
                    start = -1;
                }
            }
            return res;
        }

        /// <summary>
        /// The text a dialect hook writes (null = the hook wrote nothing)
        /// </summary>
        static String HookText(DbDialect d, int ms, int kind)
        {
            var w = new DbSqlWriter(d, 64);
            try
            {
                var any = kind switch
                {
                    0 => d.ExplainJson(ref w),
                    1 => d.SelectTimeLimit(ref w, ms),
                    _ => d.LocalTimeLimit(ref w, ms),
                };
                return any ? w.ToText() : null;
            }
            finally
            {
                w.Dispose();
            }
        }

        /// <summary>
        /// EXPLAIN the page statement (the dialect's JSON plan, never run), null when the server returned nothing
        /// </summary>
        static async ValueTask<DbTableDataPlan> ExplainAsync(DbSession s, DbDynTable table, Action<IDbDynSelect> query, String prefix, CancellationToken ct)
        {
            var b = new DbDynSelect(table);
            DbSql sql;
            try
            {
                query(b);
                b.Prefix = prefix;
                sql = b.Build(false);
            }
            finally
            {
                b.Release();
            }
            String json = null;
            using (sql)
            {
                // an empty prefix: the dialect's plan mode (SQL Server SHOWPLAN_XML), the statement's XML plan with the values inlined
                if (prefix.Length == 0)
                    return DbTableDataPlan.Parse(await s.PlanTextAsync(sql.Statement, sql.Values.ToArray(), ct));
                await using var r = await s.ReaderAsync(sql, ct);
                if (await r.ReadAsync(ct))
                {
                    var v = r.Inner.IsDBNull(0) ? null : r.Inner.GetValue(0);
                    json = v as String ?? (v is byte[] bytes ? System.Text.Encoding.UTF8.GetString(bytes) : v == null ? null : Convert.ToString(v, CultureInfo.InvariantCulture));
                }
            }
            return DbTableDataPlan.Parse(json);
        }

        static async ValueTask<(TableData, TableDataColumn[])> GetCoreAsync(DbSession s, DbDynTable table, TableDataRequest request, DbTableDataOptions o, HashSet<String> sensitive, CancellationToken ct)
        {
            request ??= DefaultRequest;
            var (cols, _) = Columns(table, o, sensitive);
            var served = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            var names = new String[cols.Length];
            for (var i = 0; i < cols.Length; ++i)
            {
                names[i] = cols[i].Name;
                served.Add(cols[i].Name);
            }
            var title = o.Title ?? table.Name;
            var res = new TableData
            {
                Title = title,
                Cols = cols,
                RefreshRate = o.RefreshRate,
                Rows = Array.Empty<TableDataRow>(),
            };
            if (cols.Length == 0)
                return (res, cols);
            var skip = Math.Max(0, request.Row);
            if (skip > o.MaxSkip)
                throw Refuse(DbTableDataRefusal.TooDeep, String.Concat("Row ", skip.ToString(), " is deeper than MaxSkip (", o.MaxSkip.ToString(), "): use a filter instead of a deep page"), skip, o.MaxSkip);
            var cap = o.MaxAllowedRows > 0 ? o.MaxAllowedRows : int.MaxValue;
            var max = request.MaxRowCount <= 0 ? cap : Math.Min(request.MaxRowCount, cap);
            var look = Math.Max(0, request.LookAheadCount);
            var limit = (int)Math.Min(int.MaxValue, Math.Max(max, Math.Min(max + look, cap)));

            // conditions (all refusals before any statement)
            var conds = Conditions(table, request.Filters, served);
            var equal = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in conds)
                if (c.Equality)
                    equal.Add(c.Column);
            var indices = SeekIndices(table);
            if (!o.AllowUnindexed)
                foreach (var c in conds)
                    if (!c.Seeks || !Seekable(indices, c.Column, equal))
                        throw Refuse(DbTableDataRefusal.NotIndexed, String.Concat("The filter on \"", c.Column, "\" can't use an index (allowed: Equals / AnyOf / ranges / StartsWith and their seekable inverses, on a column that leads an index or follows equality filtered index columns)"));
            var d = table.Dialect;
            // the plan: a JSON prefix (MySql, PostgreSql), or "" for the dialect's plan mode (SQL Server SHOWPLAN_XML)
            var explain = o.MaxEstimatedRows > 0 || o.MaxPartitionsScanned > 0 ? HookText(d, 0, 0) ?? (d.PlanMode != null ? "" : null) : null;
            var planned = explain != null && o.MaxEstimatedRows > 0;
            var search = Search(table, request, o, cols, sensitive, planned);
            // order: only seekable columns unless AllowUnindexed
            var order = new List<(String Name, bool Desc)>();
            var sortScan = false;
            if (request.Order != null)
                foreach (var e in request.Order)
                {
                    if (String.IsNullOrEmpty(e))
                        continue;
                    var desc = e[0] == '-';
                    var n = desc ? e.Substring(1) : e;
                    var i = table.IndexOf(n);
                    if (i < 0 || !served.Contains(table.Columns[i].Name))
                        throw Refuse(DbTableDataRefusal.NotServed, String.Concat("The column \"", n, "\" can't be sorted (not served)"));
                    if (!Seekable(indices, table.Columns[i].Name, equal))
                    {
                        if (!o.AllowUnindexed)
                            throw Refuse(DbTableDataRefusal.NotIndexed, String.Concat("The column \"", n, "\" can't be sorted (not indexed)"));
                        sortScan = true;
                    }
                    order.Add((table.Columns[i].Name, desc));
                }

            // server side time limit
            var ms = o.TimeoutSeconds > 0 && d.Caps.ServerStatementTimeout ? (int)Math.Min(int.MaxValue, o.TimeoutSeconds * 1000L) : 0;
            var hint = ms > 0 ? HookText(d, ms, 1) : null;
            var local = ms > 0 && hint == null ? HookText(d, ms, 2) : null;
            void Filter(IDbDynSelect q, bool limited)
            {
                o.Where?.Invoke(q);
                foreach (var c in conds)
                    c.Apply(q);
                search?.Invoke(q);
                if (o.TimeoutSeconds > 0)
                    q.TimeoutSeconds(o.TimeoutSeconds);
                if (limited && hint != null && q is DbDynSelect b)
                    b.SelectHint = hint;
            }
            void Page(IDbDynSelect q, bool limited)
            {
                q.Columns(names);
                Filter(q, limited);
                foreach (var (n, desc) in order)
                    if (desc)
                        q.OrderByDesc(n);
                    else
                        q.OrderBy(n);
                if (skip > 0)
                    q.Skip(skip);
                q.Limit(limit);
            }

            var filtered = conds.Count > 0 || search != null;
            var partitions = table.Info.Partitioning?.Partitions?.Count ?? 0;
            var checkRows = o.MaxEstimatedRows > 0 && (filtered || sortScan);
            var checkPartitions = o.MaxPartitionsScanned > 0 && partitions > o.MaxPartitionsScanned;
            DbTx tx = null;
            try
            {
                if (local != null)
                {
                    // PostgreSql: SET LOCAL semantics need a transaction (a savepoint inside the caller's), rolled back at the end: the
                    // setting never outlives this request, the reads have nothing to commit
                    tx = await s.BeginAsync(DbTxMode.Default, ct);
                    await using var r = await s.ReaderAsync($"{new DbRaw(local)}", ct);
                }
                DbTableDataPlan plan = null;
                long planRows = -1;
                if (explain != null && (checkRows || checkPartitions))
                {
                    plan = await ExplainAsync(s, table, q => Page(q, false), explain, ct);
                    if (plan != null && plan.Rows >= 0)
                        planRows = await plan.ExaminedAsync(s, table, checkRows ? o.MaxEstimatedRows : 0, ct);
                }
                if (checkRows && planRows > o.MaxEstimatedRows)
                    throw Refuse(DbTableDataRefusal.TooManyRows, String.Concat("The request would read about ", planRows.ToString(), " rows of ", table.Ref.Quoted, ", more than MaxEstimatedRows (", o.MaxEstimatedRows.ToString(), "): add a filter on an indexed column"), planRows, o.MaxEstimatedRows);
                if (checkPartitions)
                {
                    var scanned = plan != null && plan.Partitions >= 0 ? plan.Partitions : -1;
                    if (scanned < 0)
                    {
                        // the plan doesn't list partitions (MySql 8.3+ JSON format 2): the catalog rule, a condition on the partition key that
                        // can prune, else every partition is read
                        var keys = PartitionKeys(table);
                        var pruned = false;
                        foreach (var c in conds)
                            if (c.Seeks && keys.Contains(c.Column))
                                pruned = true;
                        scanned = pruned ? 0 : partitions;
                    }
                    if (scanned > o.MaxPartitionsScanned)
                        throw Refuse(DbTableDataRefusal.TooManyPartitions, String.Concat("The request would read ", scanned.ToString(), " partitions of ", table.Ref.Quoted, ", more than MaxPartitionsScanned (", o.MaxPartitionsScanned.ToString(), "): add a filter on the partition key"), scanned, o.MaxPartitionsScanned);
                }

                // the page
                using var rows = await s.SelectAsync(table, q => Page(q, true), ct);
                var count = (int)Math.Min(rows.Count, max);
                var list = count == 0 ? Array.Empty<TableDataRow>() : new TableDataRow[count];
                var made = 0;
                long bytes = 0;
                var maxCell = Math.Max(16, o.MaxCellBytes);
                var budgetHit = false;
                for (var r = 0; r < count; ++r)
                {
                    var values = new Object[cols.Length];
                    rows.CopyTo(r, values);
                    for (var i = 0; i < values.Length; ++i)
                    {
                        var v = Served(values[i], maxCell);
                        values[i] = v;
                        bytes += v is String sv ? sv.Length * 2 + 16 : 16;
                    }
                    list[made++] = new TableDataRow { Values = values };
                    if (o.MaxBytes > 0 && bytes > o.MaxBytes)
                    {
                        budgetHit = true;
                        break;
                    }
                }
                if (made < list.Length)
                    Array.Resize(ref list, made);
                res.Rows = list;
                var seen = skip + rows.Count;
                if (budgetHit)
                    seen = Math.Max(seen, skip + made + 1);
                switch (o.RowCount)
                {
                    case DbRowCountMode.Exact:
                        {
                            var exact = true;
                            if (o.MaxEstimatedRows > 0)
                            {
                                // the estimate of the rows COUNT(*) reads: the plan of the filtered page, else the whole table (catalog)
                                var estimate = filtered || o.Where != null ? planRows : -1;
                                if (estimate < 0 && !filtered)
                                {
                                    var info = await table.Db.Catalog.GetTableAsync(table.Name, table.Ref.Schema, true, ct);
                                    estimate = info?.Stats?.ApproxRows ?? -1;
                                }
                                exact = estimate >= 0 && estimate <= o.MaxEstimatedRows || estimate < 0 && explain == null;
                            }
                            res.RowCount = exact ? await s.CountAsync(table, q => Filter(q, true), ct) : seen;
                        }
                        break;
                    case DbRowCountMode.Estimate:
                        if (!filtered && o.Where == null)
                        {
                            var info = await table.Db.Catalog.GetTableAsync(table.Name, table.Ref.Schema, true, ct);
                            res.RowCount = Math.Max(seen, info?.Stats?.ApproxRows ?? 0);
                        }
                        else
                            res.RowCount = seen;
                        break;
                    default:
                        res.RowCount = seen;
                        break;
                }
            }
            finally
            {
                if (tx != null)
                    await tx.DisposeAsync();
            }
            return (res, cols);
        }

        #endregion//Implementation
    }


    /// <summary>
    /// The options of a TableData handler (<see cref="DbTableData"/>): what is served and the limits that keep a request cheap on big tables.
    /// </summary>
    public sealed class DbTableDataOptions
    {
        /// <summary>
        /// The table title (default: the row type's name for typed tables, the table name for dynamic tables)
        /// </summary>
        public String Title { get; set; }

        /// <summary>
        /// Hard cap on rows per request, look ahead included (client requests can't exceed it; 0 or less = no cap, trusted callers only)
        /// </summary>
        public long MaxAllowedRows { get; set; } = 100_000;

        /// <summary>
        /// The refresh rate the client is told (ms)
        /// </summary>
        public long RefreshRate { get; set; } = 30_000;

        /// <summary>
        /// Allow filters / sorting / search that can't use an index. Default false: a filter / sort is accepted only when it can SEEK:
        /// Equals / AnyOf / ranges (LessThan .. GreaterEqual, InRange, OutsideRange) / StartsWith and their inverses that are still ranges, on
        /// the LEADING column of an index (or the next column after equality conditions on the previous ones), never Contains / EndsWith /
        /// NotEqual / NoneOf or their inverses, values converted to the column type (no implicit casts that disable the index). Full text and
        /// partial indices never count. The plan check (<see cref="MaxEstimatedRows"/>) still applies with AllowUnindexed.
        /// </summary>
        public bool AllowUnindexed { get; set; }

        /// <summary>
        /// Refuse a request that reads more partitions than this (0 = no check). Checked only on tables that have more partitions: from the
        /// plan's partition list (MySql JSON format 1 / MariaDB, PostgreSql: the partitions in the plan), else (MySql 8.3+ JSON format 2 lists
        /// none) a request without a pruning condition (a seekable filter on a partition key column) reads every partition and is refused.
        /// </summary>
        public int MaxPartitionsScanned { get; set; } = 64;

        /// <summary>
        /// Time limit per statement in seconds (0 = none): the client command timeout, and enforced by the server where it can be (DbCapabilities.
        /// ServerStatementTimeout): MySql /*+ MAX_EXECUTION_TIME(ms) */ in the select, PostgreSql SET LOCAL statement_timeout (set_config in a
        /// transaction / savepoint of the request, rolled back afterwards). MariaDB: the client timeout only. The CancellationToken of GetAsync
        /// cancels the statement on the server (the handlers of GetFnAsync / GetBrowserFn have no token).
        /// </summary>
        public int TimeoutSeconds { get; set; } = 10;

        /// <summary>
        /// Deepest OFFSET allowed (OFFSET reads and discards every skipped row). Deeper pages need a filter (keyset style) instead.
        /// </summary>
        public long MaxSkip { get; set; } = 100_000;

        /// <summary>
        /// Approximate byte budget per response (rows stop when reached, RowCount says more exist). Text / blob / JSON columns are excluded
        /// unless listed in Columns, and are cut to MaxCellBytes.
        /// </summary>
        public long MaxBytes { get; set; } = 8 << 20;

        /// <summary>
        /// The longest text / binary cell served (longer values are cut and end with "...")
        /// </summary>
        public int MaxCellBytes { get; set; } = 4096;

        /// <summary>
        /// Before running a filtered or searched request (or one sorted without an index), EXPLAIN it (the dialect's JSON plan, never ANALYZE:
        /// nothing runs) and refuse it when the plan reads more rows than this (0 = no check). The estimate is the rows the plan's table
        /// accesses read (MySql rows_examined_per_scan / estimated_rows, PostgreSql the scans' rows, a sequential scan counts the whole
        /// table / partition from the catalog). An unfiltered page is not checked: its LIMIT bounds the read (the earlier "refuse plans that
        /// scan a whole table" would have refused every first page of a big table). Estimates can be far off: this is a guard, not a quota.
        /// Also decides RowCount Exact (COUNT(*) only below this estimate).
        /// </summary>
        public long MaxEstimatedRows { get; set; } = 5_000_000;

        /// <summary>
        /// How RowCount is computed
        /// </summary>
        public DbRowCountMode RowCount { get; set; } = DbRowCountMode.LookAhead;

        /// <summary>
        /// Only these columns (null = all, or for typed tables: all members of T)
        /// </summary>
        public IReadOnlyList<String> Columns { get; set; }

        /// <summary>
        /// Column overrides (title, format, description, hide) by column name
        /// </summary>
        public IReadOnlyDictionary<String, TableDataColumn> ColumnOverrides { get; set; }

        /// <summary>
        /// The full text index used for TableDataRequest.SearchText (MySql FULLTEXT / PostgreSql tsvector) when the request names none
        /// (TableDataRequest.SearchIndex wins). null = the index named "FullText", else the first full text index of the table. An index that
        /// covers a sensitive column is never used. Without a full text index the search is a LIKE prefix match per word over the served text
        /// columns that lead an index (with AllowUnindexed: contains, over every served text column; without a plan check: the first such column
        /// only). A table with neither refuses search requests. The words of the text must all match (SearchNatural, the default: "+word*"
        /// per word in MySql boolean mode); SearchNatural = false passes the text as the server's query syntax (MySql boolean mode, PostgreSql
        /// to_tsquery): the portable grammar of Sql.Match. The server's full text rules apply (MySql innodb_ft_min_token_size, stop words).
        /// </summary>
        public String SearchIndex { get; set; }

        /// <summary>
        /// Extra fixed filter applied to every request (ex: only the current user's rows): o.Where = x => x.Where("UserId", DbOp.Eq, uid).
        /// Code's own condition: not checked for seekability (it is part of the EXPLAIN and of the counts).
        /// </summary>
        public Action<IDbDynSelect> Where { get; set; }

#if DEBUG
        /// <summary>
        /// Debug only: the main limits
        /// </summary>
        public override String ToString() => String.Concat(Title ?? "(no title)", ", max ", MaxAllowedRows.ToString(), " rows, ", AllowUnindexed ? "unindexed allowed" : "seek only", ", max estimate ", MaxEstimatedRows.ToString());
#endif//DEBUG
    }

    /// <summary>
    /// How <see cref="DbTableData"/> computes RowCount
    /// </summary>
    public enum DbRowCountMode
    {
        /// <summary>
        /// Read LookAheadCount extra rows: "at least N rows" (cheap)
        /// </summary>
        LookAhead,
        /// <summary>
        /// Catalog ESTIMATE when there's no filter (shown as "~N", InnoDB TABLE_ROWS can be far off), look ahead when filtered
        /// </summary>
        Estimate,
        /// <summary>
        /// COUNT(*) with the filters. Degrades to LookAhead (silently: TableData has no note field) when the estimate of the rows it reads is
        /// above MaxEstimatedRows (the plan of the filtered page, the catalog estimate when unfiltered) or can't be known
        /// </summary>
        Exact,
    }

    /// <summary>
    /// Why <see cref="DbTableData"/> refused a request
    /// </summary>
    public enum DbTableDataRefusal
    {
        /// <summary>
        /// A filter / sort on a column that is not served (unknown, sensitive or not listed)
        /// </summary>
        NotServed,
        /// <summary>
        /// A filter / sort that can't use an index (see DbTableDataOptions.AllowUnindexed)
        /// </summary>
        NotIndexed,
        /// <summary>
        /// A filter value that doesn't parse as the column's type, a missing range value, a text filter on a non text column, too many search words
        /// </summary>
        BadValue,
        /// <summary>
        /// The requested row is deeper than MaxSkip
        /// </summary>
        TooDeep,
        /// <summary>
        /// A search on a table without a searchable column, or a named full text index that can't be used
        /// </summary>
        NoSearch,
        /// <summary>
        /// The plan reads more rows than MaxEstimatedRows
        /// </summary>
        TooManyRows,
        /// <summary>
        /// The request reads more partitions than MaxPartitionsScanned
        /// </summary>
        TooManyPartitions,
    }

    /// <summary>
    /// A request <see cref="DbTableData"/> refuses (an ArgumentException: the request is the argument). Nothing was read (at most the EXPLAIN ran).
    /// </summary>
    public sealed class DbTableDataRefusedException : ArgumentException
    {
        /// <summary>
        /// A refusal
        /// </summary>
        /// <param name="message">What was refused and what to do instead</param>
        /// <param name="reason">The rule that refused it</param>
        /// <param name="value">The measured value (rows, partitions, row index, words), 0 when not applicable</param>
        /// <param name="limit">The limit it exceeded, 0 when not applicable</param>
        /// <param name="inner">The parse error of a BadValue, else null</param>
        public DbTableDataRefusedException(String message, DbTableDataRefusal reason, long value, long limit, Exception inner) : base(message, inner)
        {
            Reason = reason;
            Value = value;
            Limit = limit;
        }

        /// <summary>
        /// The rule that refused the request
        /// </summary>
        public DbTableDataRefusal Reason { get; }

        /// <summary>
        /// The measured value (estimated rows, partitions, row index, words), 0 when not applicable
        /// </summary>
        public long Value { get; }

        /// <summary>
        /// The limit that was exceeded, 0 when not applicable
        /// </summary>
        public long Limit { get; }
    }
}
