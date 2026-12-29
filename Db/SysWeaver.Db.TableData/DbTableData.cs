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
    /// - only conditions that can SEEK are accepted (filters / sorting on other columns are refused), except on members of the row type marked
    ///   [DbAllowSort] / [DbAllowFilter] (or a type marked with them): a property of the type, never of a request, dynamic tables are always seek
    ///   only; the served column props are exactly what is accepted (SeekFiltersOnly on seek only columns);
    /// - a filtered / searched request is EXPLAINed first (plan only, never run) and refused when the plan reads more than MaxEstimatedRows
    ///   rows or more than MaxPartitionsScanned partitions (<see cref="DbTableDataRefusedException"/>);
    /// - the statements have a server side time limit (MySql MAX_EXECUTION_TIME, PostgreSql statement_timeout) next to the client timeout;
    /// - the row count is a look ahead ("at least N") or the catalog estimate, COUNT(*) only on request and only below MaxEstimatedRows;
    /// - OFFSET is capped (MaxSkip), the response has a byte budget (MaxBytes / MaxCellBytes).
    /// Every refusal happens before the page is read: a refused request costs at most the EXPLAIN.
    /// WARNING: text filters (Contains / StartsWith / EndsWith / Equals) follow the COLUMN COLLATION, TableDataFilter.CaseSensitive is
    /// ignored. On binary collated columns (utf8mb4_bin, utf8mb4_0900_bin: tables created by the old DbSimpleStack and new MySql tables
    /// without [DbText(DbTextOptions.CaseInsensitive)]) "al" does NOT find "Alpha" (the old GetAsTableData compared UPPER() on both sides). Use a case
    /// insensitive collation on the members users filter on.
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
    /// rollback), + 1 COUNT(*) for RowCount Exact. All on the one session of the request.
    /// The structure of a typed table (columns, indices) is read by the first request and kept for a minute, or until this Database changes a table
    /// (ensure, index tool, partition maintenance): an index made or dropped by another process or with raw SQL is noticed within a minute.
    /// Thread safety: the static methods and the returned handlers are thread safe (one session per call of a handler).
    /// </remarks>
    public static class DbTableData
    {
        /// <summary>
        /// A typed table served through its physical table (the columns of T only, [DbSensitive] members are never served)
        /// </summary>
        public static async ValueTask<TableData> GetAsync<T>(DbSession s, DbTable<T> table, TableDataRequest request, Action<DbTableDataOptions<T>> options = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(table);
            var (dyn, o, layout, attr) = await TypedAsync(s, table, options, ct);
            var (page, cols) = await TypedCoreAsync(s, table, dyn, request, o, ct);
            MemberTypes(table, page, cols, attr);
            if (layout != null || o.Extras != null)
                cols = WithComputed(table, page, cols, layout, o.Extras);
            Edit(table, cols, o.Edits);
            return page.HandleCc((request ?? DefaultRequest).Cc, cols, page.Title);
        }

        /// <summary>
        /// A typed table page on a session of its own (opened from the table's database and closed again): the common case of an admin
        /// page handler. Ex: <c>return await DbTableData.GetAsync(Db.Table&lt;DbItem&gt;(), r, o => o.RefreshRate = 2000);</c>
        /// </summary>
        public static async ValueTask<TableData> GetAsync<T>(DbTable<T> table, TableDataRequest request, Action<DbTableDataOptions<T>> options = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(table);
            await using var s = await table.Db.OpenAsync(ct);
            return await GetAsync(s, table, request, options, ct);
        }

        /// <summary>
        /// A typed result (rows are T instances) on a session of its own, see <see cref="GetAsync{T}(DbTable{T}, TableDataRequest, Action{DbTableDataOptions{T}}, CancellationToken)"/>
        /// </summary>
        public static async ValueTask<TypedTableData<T>> GetTypedAsync<T>(DbTable<T> table, TableDataRequest request, Action<DbTableDataOptions<T>> options = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(table);
            await using var s = await table.Db.OpenAsync(ct);
            return await GetTypedAsync(s, table, request, options, ct);
        }

        /// <summary>
        /// A dynamic table page on a session of its own (opened from the table's database and closed again)
        /// </summary>
        public static async ValueTask<TableData> GetAsync(DbDynTable table, TableDataRequest request, Action<DbTableDataOptions> options = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(table);
            await using var s = await table.Db.OpenAsync(ct);
            return await GetAsync(s, table, request, options, ct);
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
        public static async ValueTask<TypedTableData<T>> GetTypedAsync<T>(DbSession s, DbTable<T> table, TableDataRequest request, Action<DbTableDataOptions<T>> options = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(table);
            var (dyn, o, _, attr) = await TypedAsync(s, table, options, ct);
            var (page, cols) = await TypedCoreAsync(s, table, dyn, request, o, ct);
            MemberTypes(table, page, cols, attr);
            Edit(table, cols, o.Edits);
            var members = MembersOf(table, cols);
            var rows = new T[page.Rows.Length];
            for (var r = 0; r < rows.Length; ++r)
                rows[r] = Materialize(table, members, page.Rows[r].Values, false);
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

        /// <summary>
        /// The table, the options and (when the page gets computed columns: the default column list, ServeComputed and T has computed members
        /// TableDataTools serves) the TableDataTools columns of T
        /// </summary>
        static async ValueTask<(DbDynTable, DbTableDataOptions<T>, TableDataColumn[], TableDataColumn[])> TypedAsync<T>(DbSession s, DbTable<T> table, Action<DbTableDataOptions<T>> options, CancellationToken ct)
        {
            var dyn = await table.Db.KeptDynTableAsync(s, table.Name, table.Schema, ct) ?? throw new ArgumentException(String.Concat("The table ", table.Ref.Quoted, " doesn't exist"), nameof(table));
            var o = new DbTableDataOptions<T> { Title = typeof(T).Name };
            options?.Invoke(o);
            var attr = AttributeColumns<T>();
            TableDataColumn[] layout = null;
            if (o.Columns == null)
            {
                if (o.ServeComputed && attr != null && HasComputed(table, attr))
                    layout = attr;
                // the columns TableDataTools serves for T, in its order (the old GetAsTableData<T>: callers address columns by index; members
                // TableDataTools doesn't serve, [TableDataIgnore] or a type it can't show, are not served either). A type TableDataTools can't
                // describe: every mapped member in mapping order.
                var members = new List<DbMember>(table.Map.Members);
                if (attr != null)
                {
                    var rank = new Dictionary<String, int>(StringComparer.Ordinal);
                    for (var i = 0; i < attr.Length; ++i)
                        if (attr[i]?.Name != null)
                            rank.TryAdd(attr[i].Name, i);
                    members.RemoveAll(m => !rank.ContainsKey(m.Name));
                    members.Sort((a, b) => rank[a.Name].CompareTo(rank[b.Name]));
                }
                var names = new List<String>(members.Count);
                foreach (var m in members)
                    names.Add(m.Column);
                o.Columns = names;
            }
            if (o.Removed != null)
            {
                // removed members: never selected (and not computed)
                var gone = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in table.Map.Members)
                    if (o.Removed.Contains(m.Name))
                        gone.Add(m.Column);
                var kept = new List<String>(o.Columns.Count);
                foreach (var n in o.Columns)
                    if (!gone.Contains(n) && !o.Removed.Contains(n))
                        kept.Add(n);
                o.Columns = kept;
                if (layout != null)
                    layout = Array.FindAll(layout, c => c?.Name == null || !o.Removed.Contains(c.Name));
            }
            o.ColumnOverrides = WithAttributeOverrides(table, attr, o.ColumnOverrides);
            Unindexed(table, o);
            return (dyn, o, layout, attr);
        }

        /// <summary>
        /// The page of a typed table. When a statement fails the structure is read again by the next request: another process may have changed
        /// the table since it was read
        /// </summary>
        static async ValueTask<(TableData, TableDataColumn[])> TypedCoreAsync<T>(DbSession s, DbTable<T> table, DbDynTable dyn, TableDataRequest request, DbTableDataOptions<T> o, CancellationToken ct)
        {
            try
            {
                return await GetCoreAsync(s, dyn, request, o, SensitiveOf(table.Db, dyn.Ref, table), ct);
            }
            catch (DbStatementException)
            {
                table.Db.ForgetStructure(table.Name, table.Schema);
                throw;
            }
        }

        /// <summary>
        /// The columns of T that may be sorted / filtered without an index: [DbAllowSort] / [DbAllowFilter] on the member or on T (every member)
        /// </summary>
        static void Unindexed<T>(DbTable<T> table, DbTableDataOptions o)
        {
            var t = typeof(T);
            var sortAll = Attribute.IsDefined(t, typeof(DbAllowSortAttribute), true);
            var filterAll = Attribute.IsDefined(t, typeof(DbAllowFilterAttribute), true);
            HashSet<String> sort = null, filter = null;
            foreach (var m in table.Map.Members)
            {
                // a stored form the page can't compare with a typed in value (bytes with a header, compressed, encrypted): never sorted or filtered,
                // also when indexed or on a [DbAllowSort, DbAllowFilter] type
                // [TableDataProtect]: served masked, never sorted, filtered or searched (see the protect checks)
                if (m.Info != null && Attribute.IsDefined(m.Info, typeof(TableDataProtectAttribute), true))
                {
                    var mt = (m.Info as System.Reflection.PropertyInfo)?.PropertyType ?? (m.Info as System.Reflection.FieldInfo)?.FieldType;
                    if (mt != typeof(String))
                        throw new InvalidOperationException(String.Concat("The member \"", m.Name, "\" of ", t.FullName, " has a [TableDataProtect] but is a ", mt?.FullName, ", only String members can be protected"));
                    (o.ProtectColumns ??= new HashSet<String>(StringComparer.OrdinalIgnoreCase)).Add(m.Column);
                }
                if (m.IsOpaque || m.IsEqualityOnly || m.HasBinaryHeader || m.IsProtected)
                {
                    (o.CodecColumns ??= new HashSet<String>(StringComparer.OrdinalIgnoreCase)).Add(m.Column);
                    continue;
                }
                if (sortAll || (m.Info != null && Attribute.IsDefined(m.Info, typeof(DbAllowSortAttribute), true)))
                    (sort ??= new HashSet<String>(StringComparer.OrdinalIgnoreCase)).Add(m.Column);
                if (filterAll || (m.Info != null && Attribute.IsDefined(m.Info, typeof(DbAllowFilterAttribute), true)))
                    (filter ??= new HashSet<String>(StringComparer.OrdinalIgnoreCase)).Add(m.Column);
            }
            o.SortColumns = sort;
            o.FilterColumns = filter;
            o.FilterAll = filterAll;
        }

        /// <summary>
        /// True if TableDataTools serves a member of T that isn't mapped to a column (a computed [DbIgnore] getter)
        /// </summary>
        static bool HasComputed<T>(DbTable<T> table, TableDataColumn[] attr)
        {
            var mapped = MappedNames(table);
            foreach (var c in attr)
                if (c?.Name != null && !mapped.Contains(c.Name))
                    return true;
            return false;
        }

        static HashSet<String> MappedNames<T>(DbTable<T> table)
        {
            var mapped = new HashSet<String>(StringComparer.Ordinal);
            foreach (var m in table.Map.Members)
                mapped.Add(m.Name);
            return mapped;
        }

        /// <summary>
        /// The member of each served column (null for a column that isn't a member of the map)
        /// </summary>
        static DbMember[] MembersOf<T>(DbTable<T> table, TableDataColumn[] cols)
        {
            var members = new DbMember[cols.Length];
            foreach (var m in table.Map.Members)
                for (var i = 0; i < cols.Length; ++i)
                    if (String.Equals(cols[i].Name, m.Column, StringComparison.OrdinalIgnoreCase))
                        members[i] = m;
            return members;
        }

        /// <summary>
        /// A row of T from the served values (tolerant: a value that can't be converted back, ex: a cut text, leaves the member at its
        /// default when tolerant is true)
        /// </summary>
        static T Materialize<T>(DbTable<T> table, DbMember[] members, Object[] values, bool tolerant)
        {
            Object row = table.Map.Create();
            for (var i = 0; i < members.Length; ++i)
            {
                var m = members[i];
                var v = values[i];
                if (m == null || v == null)
                    continue;
                if (!tolerant)
                {
                    m.SetBoxed(row, ConvertTo(v, Nullable.GetUnderlyingType(m.Type) ?? m.Type));
                    continue;
                }
                try
                {
                    m.SetBoxed(row, ConvertTo(v, Nullable.GetUnderlyingType(m.Type) ?? m.Type));
                }
                catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException || ex is ArgumentException)
                {
                }
            }
            return (T)row;
        }

        /// <summary>
        /// Adds the computed members of T (layout: the TableDataTools columns of T, null for none) and the extra columns of the options:
        /// with a layout the page gets the TableDataTools order of T (stored columns at their positions, computed values from a row of T
        /// materialized from the stored values, then the served columns TableDataTools doesn't know); extra columns follow their "after"
        /// member, else the end. Computed and extra columns can't be sorted or filtered (they are not in the table).
        /// </summary>
        static TableDataColumn[] WithComputed<T>(DbTable<T> table, TableData page, TableDataColumn[] cols, TableDataColumn[] layout, List<DbTableDataExtraColumn<T>> extras)
        {
            var mapped = new Dictionary<String, DbMember>(StringComparer.Ordinal);
            foreach (var m in table.Map.Members)
                mapped.TryAdd(m.Name, m);
            var servedIndex = new Dictionary<String, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < cols.Length; ++i)
                servedIndex.TryAdd(cols[i].Name, i);
            // a slot: (Kind 0 = served column index, 1 = computed member (layout index), 2 = extra column index, the member name)
            var slots = new List<(int Kind, int Index, String Member)>(cols.Length + (layout?.Length ?? 0) + (extras?.Count ?? 0));
            var used = new bool[cols.Length];
            if (layout != null)
                for (var i = 0; i < layout.Length; ++i)
                {
                    var name = layout[i]?.Name;
                    if (name == null)
                        continue;
                    if (mapped.TryGetValue(name, out var m))
                    {
                        // a stored member: where it is served (not at all when sensitive)
                        if (servedIndex.TryGetValue(m.Column, out var si) && !used[si])
                        {
                            used[si] = true;
                            slots.Add((0, si, name));
                        }
                        continue;
                    }
                    slots.Add((1, i, name));
                }
            var members = MembersOf(table, cols);
            for (var i = 0; i < cols.Length; ++i)
                if (!used[i])
                    slots.Add((0, i, members[i]?.Name ?? cols[i].Name));
            if (extras != null)
                for (var x = 0; x < extras.Count; ++x)
                {
                    var after = extras[x].After;
                    var at = slots.Count;
                    if (after != null)
                        for (var k = slots.Count - 1; k >= 0; --k)
                            if (String.Equals(slots[k].Member, after, StringComparison.Ordinal))
                            {
                                at = k + 1;
                                // after the extras already placed after this member
                                while (at < slots.Count && slots[at].Kind == 2 && String.Equals(extras[slots[at].Index].After, after, StringComparison.Ordinal))
                                    ++at;
                                break;
                            }
                    slots.Insert(at, (2, x, extras[x].Column.Name));
                }
            const TableDataColumnProps notInTheTable = TableDataColumnProps.CanSort | TableDataColumnProps.AnyFilters | TableDataColumnProps.AnyKey;
            var n = slots.Count;
            var nc = new TableDataColumn[n];
            for (var k = 0; k < n; ++k)
            {
                var (kind, j, _) = slots[k];
                if (kind == 0)
                {
                    nc[k] = cols[j];
                    continue;
                }
                var c = (kind == 1 ? layout[j] : extras[j].Column).Clone();
                // a computed member: like the old GetAsTableData (IsComputed, the Hide of its attributes, CanChart below); an added column
                // keeps what the caller set, but is never sortable / filterable / a key
                c.Props = kind == 1 ? TableDataColumnProps.IsComputed | (c.Props & TableDataColumnProps.Hide) : (c.Props & ~notInTheTable) | TableDataColumnProps.IsComputed;
                nc[k] = c;
            }
            if (layout != null)
            {
                var hasKey = false;
                foreach (var c in nc)
                    if ((c.Props & TableDataColumnProps.AnyPrimaryKey) != 0)
                        hasKey = true;
                if (hasKey)
                {
                    var charts = TableDataTools.ChartTypes;
                    for (var k = 0; k < n; ++k)
                        if (slots[k].Kind == 1 && charts.Contains(nc[k].Type))
                            nc[k].Props |= TableDataColumnProps.CanChart;
                }
            }
            var rows = page.Rows;
            if (rows != null && rows.Length > 0)
            {
                foreach (var row in rows)
                {
                    var v = row.Values;
                    if (v == null || v.Length != cols.Length)
                        continue;
                    T obj = default;
                    var made = false;
                    Object[] all = null;
                    var nv = new Object[n];
                    for (var k = 0; k < n; ++k)
                    {
                        var (kind, j, _) = slots[k];
                        if (kind == 0)
                        {
                            nv[k] = v[j];
                            continue;
                        }
                        if (!made)
                        {
                            made = true;
                            obj = Materialize(table, members, v, true);
                            if (layout != null)
                                all = Try(() => TableDataTools.GetValues(obj));
                        }
                        // a computed getter / extra value that throws on this row (it may need a member that isn't served): the cell is null
                        nv[k] = kind == 1 ? all?[j] : Try(() => extras[j].Value(obj));
                    }
                    row.Values = nv;
                }
            }
            page.Cols = nc;
            return nc;
        }

        static TResult Try<TResult>(Func<TResult> f)
        {
            try
            {
                return f();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return default;
            }
        }

        /// <summary>
        /// Applies the column edits of typed options (by member name, column name or extra column name) to the served columns
        /// </summary>
        static void Edit<T>(DbTable<T> table, TableDataColumn[] cols, List<(String Member, Action<TableDataColumn> Edit)> edits)
        {
            if (edits == null || cols == null)
                return;
            foreach (var (name, edit) in edits)
            {
                var column = name;
                foreach (var m in table.Map.Members)
                    if (String.Equals(m.Name, name, StringComparison.Ordinal))
                    {
                        column = m.Column;
                        break;
                    }
                foreach (var c in cols)
                    if (String.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase) || String.Equals(c.Name, name, StringComparison.Ordinal))
                    {
                        // the sort / filter rights are the server's: an edit can narrow them, never widen them (the request checks
                        // don't read the served props, a widened column would offer what is refused)
                        var served = c.Props;
                        edit(c);
                        c.Props = Narrowed(served, c.Props);
                        break;
                    }
            }
        }

        /// <summary>
        /// The columns TableDataTools serves for T (null when it can't describe the type)
        /// </summary>
        static TableDataColumn[] AttributeColumns<T>()
        {
            try
            {
                var c = TableDataTools.GetCols<T>();
                return c == null || c.Length == 0 ? null : c;
            }
            catch
            {
                // a row type TableDataTools can't describe (no public members it serves): only the catalog metadata
                return null;
            }
        }

        /// <summary>
        /// The [TableData*] attributes of the row type (title, format, description, hide / chart / sort direction flags: TableDataTools.GetCols)
        /// as column overrides by column name, under the caller's own overrides (a caller override of a column wins). The column metadata of
        /// a typed table is then the one TableDataTools serves for T (the old DbData.GetAsTableData&lt;T&gt;); sorting / filtering permissions
        /// still come from the indices.
        /// </summary>
        static IReadOnlyDictionary<String, TableDataColumn> WithAttributeOverrides<T>(DbTable<T> table, TableDataColumn[] attr, IReadOnlyDictionary<String, TableDataColumn> callers)
        {
            if (attr == null)
                return callers;
            var byMember = new Dictionary<String, TableDataColumn>(StringComparer.Ordinal);
            foreach (var c in attr)
                if (c?.Name != null)
                    byMember.TryAdd(c.Name, c);
            var d = new Dictionary<String, TableDataColumn>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in table.Map.Members)
                if (byMember.TryGetValue(m.Name, out var c))
                    d[m.Column] = new TableDataColumn { Title = c.Title, Format = c.Format, Desc = c.Desc, Props = c.Props };
            if (callers != null)
                foreach (var kv in callers)
                    d[kv.Key] = kv.Value;
            return d.Count == 0 ? callers : d;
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
                    if (c.Member?.Info != null && SensitiveMembers.GetOrAdd(c.Member.Info, static m => Attribute.IsDefined(m, typeof(DbSensitiveAttribute), true) || Attribute.GetCustomAttribute(m, typeof(DbProtectAttribute), true) is DbProtectAttribute { Hidden: true }))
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
        /// The column props the server decides (from the indices and the unindexed allowances): attribute / caller overrides and column edits
        /// never add to them
        /// </summary>
        const TableDataColumnProps Granted = TableDataColumnProps.CanSort | TableDataColumnProps.AnyFilters | TableDataColumnProps.SeekFiltersOnly;

        /// <summary>
        /// The props of a column after an edit: an edit may remove rights (sorting, filter flags) but never add one or lift the
        /// SeekFiltersOnly restriction (it may add it)
        /// </summary>
        static TableDataColumnProps Narrowed(TableDataColumnProps served, TableDataColumnProps edited)
        {
            const TableDataColumnProps rights = TableDataColumnProps.CanSort | TableDataColumnProps.AnyFilters;
            var r = served & edited & rights;
            var restrict = r == 0 ? (TableDataColumnProps)0 : (served | edited) & TableDataColumnProps.SeekFiltersOnly;
            return (edited & ~Granted) | r | restrict;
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
            var indices = SeekIndices(table);
            var cols = new TableDataColumn[ords.Count];
            for (var k = 0; k < cols.Length; ++k)
            {
                var c = all[ords[k]];
                // the rights are exactly what a request on this column alone is accepted with: a column that leads an index sorts and takes
                // the conditions that seek (SeekFiltersOnly, see Conditions: Seeks); [DbAllowSort] adds sorting, [DbAllowFilter] every operation
                var props = (TableDataColumnProps)0;
                // a protected column (served masked) has no rights at all, like a codec column
                var codec = o.IsCodecColumn(c.Name) || o.IsProtectColumn(c.Name);
                var seeks = !codec && Seekable(indices, c.Name, null);
                var filter = !codec && o.CanFilterUnindexed(c.Name);
                if (seeks || (!codec && o.CanSortUnindexed(c.Name)))
                    props |= TableDataColumnProps.CanSort;
                if (seeks || filter)
                {
                    props |= TableDataColumnProps.Filter | TableDataColumnProps.OrderFilter;
                    if (IsText(c))
                        props |= TableDataColumnProps.TextFilter;
                    if (!filter)
                        props |= TableDataColumnProps.SeekFiltersOnly;
                }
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
                    // the rights stay the served ones; IsKey / CanChart are set below (the [TableData*] primary key numbers are kept)
                    col.Props = (col.Props & Granted) | (ov.Props & ~(Granted | TableDataColumnProps.IsKey | TableDataColumnProps.CanChart));
                }
                cols[k] = col;
            }
            KeyFlags(table, cols, indices);
            return (cols, ords.ToArray());
        }

        /// <summary>
        /// The key flags of the old GetAsTableData (DbDataType: chart keys): the [TableData*] primary keys keep their numbers, the primary key
        /// columns of the table that have none are numbered after them in column order (IsPrimaryKey1..7), other columns that lead an index are
        /// IsKey, and when there is a primary key the columns of a chart type that aren't one can be charted (CanChart). More than 7
        /// primary keys: none is flagged.
        /// </summary>
        static void KeyFlags(DbDynTable table, TableDataColumn[] cols, List<IReadOnlyList<String>> indices)
        {
            var all = table.Columns;
            var keys = 0;
            foreach (var col in cols)
                if ((col.Props & TableDataColumnProps.AnyPrimaryKey) != 0)
                    ++keys;
            foreach (var col in cols)
            {
                var i = table.IndexOf(col.Name);
                if (i < 0)
                    continue;
                var c = all[i];
                if (c.PrimaryKey)
                {
                    if ((col.Props & TableDataColumnProps.AnyPrimaryKey) == 0 && ++keys <= 7)
                        col.Props |= (TableDataColumnProps)(keys * (int)TableDataColumnProps.IsPrimaryKey1);
                }
                else if (Seekable(indices, c.Name, null))
                    col.Props |= TableDataColumnProps.IsKey;
            }
            if (keys > 7)
            {
                foreach (var col in cols)
                    col.Props &= ~TableDataColumnProps.AnyPrimaryKey;
                return;
            }
            if (keys > 0)
                ChartFlags(cols);
        }

        /// <summary>
        /// CanChart on the columns of a chart type that aren't a primary key (the table has one)
        /// </summary>
        static void ChartFlags(TableDataColumn[] cols)
        {
            var charts = TableDataTools.ChartTypes;
            foreach (var col in cols)
                if ((col.Props & TableDataColumnProps.AnyPrimaryKey) == 0 && charts.Contains(col.Type))
                    col.Props |= TableDataColumnProps.CanChart;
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
            if (t == typeof(DateOnly) && v is DateTime dt)
                return DateOnly.FromDateTime(dt);
            return Convert.ChangeType(v, t, CultureInfo.InvariantCulture);
        }

        static DbTableDataRefusedException Refuse(DbTableDataRefusal reason, String message, long value = 0, long limit = 0) => new DbTableDataRefusedException(message, reason, value, limit, null);

        /// <summary>
        /// A request filter value converted to the column's CLR type (no implicit casts on the server that would disable an index)
        /// </summary>
        static bool IsInteger(Type t) => t == typeof(sbyte) || t == typeof(byte) || t == typeof(short) || t == typeof(ushort) || t == typeof(int)
            || t == typeof(uint) || t == typeof(long) || t == typeof(ulong);

        /// <summary>
        /// The column types (and values) of a typed page as the old GetAsTableData&lt;T&gt; served them, from the member instead of the physical
        /// column: a bool member on a TINYINT column is a Boolean (true / false, not an SByte 0 / 1), a numeric member on another numeric column
        /// type gets its own type, an enum member keeps its TableDataTools type name (the value stays the number). The chart flag follows the
        /// new type.
        /// </summary>
        static void MemberTypes<T>(DbTable<T> table, TableData page, TableDataColumn[] cols, TableDataColumn[] attr)
        {
            if (cols == null || cols.Length == 0)
                return;
            var members = MembersOf(table, cols);
            Dictionary<String, String> attrTypes = null;
            if (attr != null)
            {
                attrTypes = new Dictionary<String, String>(StringComparer.Ordinal);
                foreach (var a in attr)
                    if (a?.Name != null && a.Type != null)
                        attrTypes.TryAdd(a.Name, a.Type);
            }
            var charts = TableDataTools.ChartTypes;
            var hasKey = false;
            foreach (var c in cols)
                if ((c.Props & TableDataColumnProps.AnyPrimaryKey) != 0)
                    hasKey = true;
            var convert = new Type[cols.Length];
            var any = false;
            for (var i = 0; i < cols.Length; ++i)
            {
                var m = members[i];
                if (m == null)
                    continue;
                var target = Nullable.GetUnderlyingType(m.Type) ?? m.Type;
                String type = null;
                if (target.IsEnum)
                    type = attrTypes != null && attrTypes.TryGetValue(m.Name, out var at) ? at : null;
                else if ((target == typeof(bool) || target.IsPrimitive || target == typeof(decimal)) && target != typeof(char) && target.FullName != cols[i].Type)
                {
                    type = target.FullName;
                    convert[i] = target;
                    any = true;
                }
                // a nullable member keeps the TableDataTools type name (System.Nullable`1[..], not a chart type), as the old pages
                if (target != m.Type && attrTypes != null && attrTypes.TryGetValue(m.Name, out var nt))
                    type = nt;
                if (type == null || type == cols[i].Type)
                    continue;
                var c = cols[i];
                c.Type = type;
                var chart = hasKey && (c.Props & TableDataColumnProps.AnyPrimaryKey) == 0 && charts.Contains(type);
                c.Props = chart ? c.Props | TableDataColumnProps.CanChart : c.Props & ~TableDataColumnProps.CanChart;
            }
            // a String / byte[] member in a binary stored form (a header, compressed, encrypted [DbProtect]): the page shows the member's value
            // (decompressed, decrypted: a debugging view; [DbProtect(Hidden = true)] members are never served). A cell that can't be decoded
            // (cut to MaxCellBytes, another secret) is null.
            for (var i = 0; i < cols.Length; ++i)
            {
                var m = members[i];
                if (m?.Converter is not IDbBoxedDecode d)
                    continue;
                var target = Nullable.GetUnderlyingType(m.Type) ?? m.Type;
                if (target != typeof(String) && target != typeof(byte[]))
                    continue;
                if (target == typeof(String))
                    cols[i].Type = typeof(String).FullName;
                if (page.Rows == null)
                    continue;
                foreach (var row in page.Rows)
                {
                    var v = row.Values;
                    if (v == null || v.Length != cols.Length || v[i] == null)
                        continue;
                    // the served cell: the stored bytes, or their hex (cut with "..." when longer than MaxCellBytes: can't be decoded)
                    var b = v[i] as byte[];
                    if (b == null && v[i] is String hex && !hex.EndsWith("...", StringComparison.Ordinal))
                    {
                        try
                        {
                            b = Convert.FromHexString(hex);
                        }
                        catch (FormatException)
                        {
                        }
                    }
                    try
                    {
                        var value = b == null ? null : d.DecodeBoxed(b);
                        v[i] = value is byte[] bytes ? Convert.ToHexString(bytes) : value;
                    }
                    catch (DbException)
                    {
                        v[i] = null;
                    }
                }
            }
            if (!any || page.Rows == null)
                return;
            foreach (var row in page.Rows)
            {
                var v = row.Values;
                if (v == null || v.Length != cols.Length)
                    continue;
                for (var i = 0; i < v.Length; ++i)
                {
                    var t = convert[i];
                    if (t == null || v[i] == null || v[i].GetType() == t)
                        continue;
                    try
                    {
                        v[i] = t == typeof(bool) ? Convert.ToInt64(v[i], CultureInfo.InvariantCulture) != 0 : Convert.ChangeType(v[i], t, CultureInfo.InvariantCulture);
                    }
                    catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException)
                    {
                        // a stored value the member can't hold: served as stored
                    }
                }
            }
        }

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
                // a bool member on an integer column (an old TINYINT table): served as a Boolean, filtered as 1 / 0
                if (IsInteger(t))
                {
                    if (String.Equals(v, "true", StringComparison.OrdinalIgnoreCase))
                        return Convert.ChangeType(1, t, CultureInfo.InvariantCulture);
                    if (String.Equals(v, "false", StringComparison.OrdinalIgnoreCase))
                        return Convert.ChangeType(0, t, CultureInfo.InvariantCulture);
                }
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
            // LIKE: a prefix match on the served text columns that lead an index (seeks), every word on any of them; a [DbAllowFilter] column:
            // contains on it, also when it isn't indexed. Without a plan check only ONE column is searched (an OR over several columns can't
            // be bounded), unless the row type has [DbAllowFilter] (every member).
            var indices = SeekIndices(table);
            var quoted = new List<String>();
            var contains = new List<bool>();
            foreach (var col in cols)
            {
                var c = table.Columns[table.IndexOf(col.Name)];
                if (!IsText(c) || o.IsProtectColumn(c.Name))
                    continue;
                var unindexed = o.CanFilterUnindexed(c.Name);
                if (!unindexed && !Seekable(indices, c.Name, null))
                    continue;
                quoted.Add(table.Col(c.Name).Quoted);
                contains.Add(unindexed);
                if (!planned && !o.FilterAll)
                    break;
            }
            if (quoted.Count == 0)
                throw Refuse(DbTableDataRefusal.NoSearch, String.Concat("The table ", table.Ref.Quoted, " has no searchable column (no full text index, no indexed text column)"));
            // per word: the prefix pattern and the contains pattern
            var prefixes = new String[words.Count];
            var infixes = new String[words.Count];
            for (var i = 0; i < prefixes.Length; ++i)
            {
                var e = d.EscapeLike(words[i]);
                prefixes[i] = String.Concat(e, "%");
                infixes[i] = String.Concat("%", e, "%");
            }
            var qs = quoted.ToArray();
            var cs = contains.ToArray();
            return q =>
            {
                for (var w = 0; w < prefixes.Length; ++w)
                {
                    var h = new DbSqlHandler(32 * qs.Length, qs.Length, q);
                    for (var i = 0; i < qs.Length; ++i)
                    {
                        if (i > 0)
                            h.AppendLiteral(" OR ");
                        h.AppendLiteral(qs[i]);
                        h.AppendLiteral(" LIKE ");
                        h.AppendFormatted(cs[i] ? infixes[w] : prefixes[w]);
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
            bool[] protect = null;
            Func<Object, Object>[] masks = null;
            for (var i = 0; i < cols.Length; ++i)
            {
                names[i] = cols[i].Name;
                served.Add(cols[i].Name);
                if (o.IsProtectColumn(cols[i].Name))
                {
                    var pc = table.Columns[table.IndexOf(cols[i].Name)];
                    Func<Object, Object> mask = null;
                    if (o.ProtectMasks?.TryGetValue(cols[i].Name, out mask) == true)
                        (masks ??= new Func<Object, Object>[cols.Length])[i] = mask;
                    if (!IsText(pc) && !(mask != null && pc.ClrType == typeof(byte[])))
                        throw new InvalidOperationException(String.Concat("The column \"", cols[i].Name, "\" of ", table.Ref.Quoted, " is protected but isn't a text column"));
                    (protect ??= new bool[cols.Length])[i] = true;
                }
            }
            // the search never reads a protected column (nor a full text index that covers one)
            if (o.ProtectColumns != null)
            {
                sensitive = new HashSet<String>(sensitive, StringComparer.OrdinalIgnoreCase);
                sensitive.UnionWith(o.ProtectColumns);
            }
            var title = o.Title ?? (o.TitleSet ? null : table.Name);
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
            foreach (var c in conds)
                if (o.IsCodecColumn(c.Column))
                    throw Refuse(DbTableDataRefusal.NotIndexed, String.Concat("The column \"", c.Column, "\" can't be filtered (stored as binary / compressed / encrypted)"));
            foreach (var c in conds)
                if (o.IsProtectColumn(c.Column))
                    throw Refuse(DbTableDataRefusal.NotIndexed, String.Concat("The column \"", c.Column, "\" can't be filtered (protected, served masked)"));
            foreach (var c in conds)
                if (!o.CanFilterUnindexed(c.Column))
                    if (!c.Seeks || !Seekable(indices, c.Column, equal))
                        throw Refuse(DbTableDataRefusal.NotIndexed, String.Concat("The filter on \"", c.Column, "\" can't use an index (allowed: Equals / AnyOf / ranges / StartsWith and their seekable inverses, on a column that leads an index or follows equality filtered index columns)"));
            var d = table.Dialect;
            // the plan: a JSON prefix (MySql, PostgreSql), or "" for the dialect's plan mode (SQL Server SHOWPLAN_XML)
            var explain = o.MaxEstimatedRows > 0 || o.MaxPartitionsScanned > 0 ? HookText(d, 0, 0) ?? (d.PlanMode != null ? "" : null) : null;
            var planned = explain != null && o.MaxEstimatedRows > 0;
            var search = Search(table, request, o, cols, sensitive, planned);
            // order: only seekable columns, or [DbAllowSort] ones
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
                    if (o.IsCodecColumn(table.Columns[i].Name))
                        throw Refuse(DbTableDataRefusal.NotIndexed, String.Concat("The column \"", n, "\" can't be sorted (stored as binary / compressed / encrypted)"));
                    if (o.IsProtectColumn(table.Columns[i].Name))
                        throw Refuse(DbTableDataRefusal.NotIndexed, String.Concat("The column \"", n, "\" can't be sorted (protected, served masked)"));
                    if (!Seekable(indices, table.Columns[i].Name, equal))
                    {
                        if (!o.CanSortUnindexed(table.Columns[i].Name))
                            throw Refuse(DbTableDataRefusal.NotIndexed, String.Concat("The column \"", n, "\" can't be sorted (not indexed, no [DbAllowSort])"));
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
                        var v = values[i];
                        if (masks?[i] != null)
                            v = masks[i](v);
                        else if (protect != null && protect[i] && v is String pv)
                            v = StringTools.Protect(pv);
                        v = Served(v, maxCell);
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
                                    var info = await table.Db.Catalog.ReadTableAsync(s, table.Name, table.Ref.Schema, true, ct);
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
                            var info = await table.Db.Catalog.ReadTableAsync(s, table.Name, table.Ref.Schema, true, ct);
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
    public class DbTableDataOptions
    {
        /// <summary>
        /// The table title (default: the row type's name for typed tables, the table name for dynamic tables; set to null: no title)
        /// </summary>
        public String Title
        {
            get => TheTitle;
            set
            {
                TheTitle = value;
                TitleSet = true;
            }
        }

        String TheTitle;

        /// <summary>
        /// Title was assigned (an explicit null = no title, like the old GetAsTableData with a null table name)
        /// </summary>
        internal bool TitleSet;

        /// <summary>
        /// Hard cap on rows per request, look ahead included (client requests can't exceed it; 0 or less = no cap, trusted callers only)
        /// </summary>
        public long MaxAllowedRows { get; set; } = 100_000;

        /// <summary>
        /// The refresh rate the client is told (ms)
        /// </summary>
        public long RefreshRate { get; set; } = 30_000;

        /// <summary>
        /// Typed tables (GetAsync&lt;T&gt;) with the default column list: also serve the members of T that TableDataTools serves but that
        /// are not columns (computed [DbIgnore] getters, ex: an icon or a link built from stored members), like the old GetAsTableData&lt;T&gt;.
        /// The page then has the columns of TableDataTools.GetCols&lt;T&gt;() in that order (TableDataTools.GetColumnIndex&lt;T&gt; indices
        /// stay valid, except after a [DbSensitive] member, which is never served). Their values come from a row of T materialized from the
        /// stored values of the page row; they can't be sorted or filtered. Default true.
        /// </summary>
        public bool ServeComputed { get; set; } = true;

        /// <summary>
        /// The columns of a typed table whose member (or type) has [DbAllowSort]: sorted even when no index leads with them. Set from the row
        /// type by DbTableData (never per request: unindexed sorting is a property of the type, see DbAllowSortAttribute). null = none.
        /// </summary>
        internal HashSet<String> SortColumns;

        /// <summary>
        /// The columns of a typed table whose member (or type) has [DbAllowFilter]: every filter operation and a contains search, also
        /// without an index. Set from the row type by DbTableData (see DbAllowFilterAttribute). null = none.
        /// </summary>
        internal HashSet<String> FilterColumns;

        /// <summary>
        /// The row type has [DbAllowFilter] (every member): a search without a plan check may OR over several unindexed columns
        /// </summary>
        internal bool FilterAll;

        /// <summary>
        /// The columns of a typed table stored in a form a typed in value can't be compared with (binary with a header, compressed, encrypted):
        /// no sort or filter at all, also when indexed. null = none.
        /// </summary>
        internal HashSet<String> CodecColumns;

        internal bool IsCodecColumn(String column) => column != null && CodecColumns?.Contains(column) == true;

        /// <summary>
        /// The text columns served masked (StringTools.Protect): the [TableDataProtect] members of a typed table and the columns given to
        /// <see cref="Protect(String[])"/>. null = none.
        /// </summary>
        internal HashSet<String> ProtectColumns;

        internal bool IsProtectColumn(String column) => column != null && ProtectColumns?.Contains(column) == true;

        /// <summary>
        /// Serve these text columns masked with StringTools.Protect (e-mail addresses, IP addresses, host names, phone numbers, keys and
        /// free text get a mask that can be recognized but not guessed), like a [TableDataProtect] member of a typed table. A protected
        /// column is never sorted, filtered or searched (a request that sorts or filters on it is refused, the search skips it and a full
        /// text index that covers it). Column names (not member names), case insensitive; a column that isn't served is ignored, a served
        /// one that isn't text makes every request fail. Ex: o.Protect("Email", "Phone")
        /// </summary>
        public DbTableDataOptions Protect(params String[] columns)
        {
            ArgumentNullException.ThrowIfNull(columns);
            foreach (var c in columns)
                if (!String.IsNullOrEmpty(c))
                    (ProtectColumns ??= new HashSet<String>(StringComparer.OrdinalIgnoreCase)).Add(c);
            return this;
        }

        /// <summary>
        /// The own masks of protected columns, see <see cref="Protect(Func{Object, Object}, String[])"/>. null = none.
        /// </summary>
        internal Dictionary<String, Func<Object, Object>> ProtectMasks;

        /// <summary>
        /// Serve these columns with an own mask, ex: to hide only some of the values. Like <see cref="Protect(String[])"/> the columns are never
        /// sorted, filtered or searched. Text and binary columns.
        /// </summary>
        /// <param name="mask">Gets the stored value (String, Byte[] or null), returns what is served: text or null. Called for every row, thread safe</param>
        /// <param name="columns">Column names (not member names), case insensitive, a column that isn't served is ignored</param>
        /// <returns>The options</returns>
        public DbTableDataOptions Protect(Func<Object, Object> mask, params String[] columns)
        {
            ArgumentNullException.ThrowIfNull(mask);
            Protect(columns);
            foreach (var c in columns)
                if (!String.IsNullOrEmpty(c))
                    (ProtectMasks ??= new Dictionary<String, Func<Object, Object>>(StringComparer.OrdinalIgnoreCase))[c] = mask;
            return this;
        }

        /// <summary>
        /// True if the column may be sorted without an index ([DbAllowSort] on its member or type)
        /// </summary>
        internal bool CanSortUnindexed(String column) => column != null && SortColumns?.Contains(column) == true;

        /// <summary>
        /// True if every filter operation is allowed on the column without an index ([DbAllowFilter] on its member or type)
        /// </summary>
        internal bool CanFilterUnindexed(String column) => column != null && FilterColumns?.Contains(column) == true;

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
        /// columns that lead an index (on [DbAllowFilter] members: contains, also unindexed ones; without a plan check: the first such column
        /// only, unless the row type has [DbAllowFilter]). A table with neither refuses search requests. The words of the text must all match (SearchNatural, the default: "+word*"
        /// per word in MySql boolean mode); SearchNatural = false passes the text as the server's query syntax (MySql boolean mode, PostgreSql
        /// to_tsquery): the portable grammar of Sql.Match. The server's full text rules apply (MySql innodb_ft_min_token_size, stop words).
        /// </summary>
        public String SearchIndex { get; set; }

        /// <summary>
        /// Extra fixed filter applied to every request (ex: only the current user's rows): o.Where = x => x.Where("UserId", DbOp.Eq, uid).
        /// Code's own condition: not checked for seekability (it is part of the EXPLAIN and of the counts).
        /// </summary>
        public Action<IDbDynSelect> Where { get; set; }

        /// <summary>
        /// The limits of the old DbData.GetAsTableData (SysWeaver.DbSimpleStack), for pages ported one to one: no time limit of its own
        /// (the session command timeout), no plan / partition checks, no skip cap, whole rows and cells, and no title. Sorts and filters that
        /// can't use an index stay refused: mark the members (or the row type) [DbAllowSort] / [DbAllowFilter] where the table is small enough.
        /// Ex: <c>o => o.Legacy()</c>, <c>o => { o.Legacy(); o.RefreshRate = 2000; }</c>.
        /// </summary>
        /// <returns>This instance</returns>
        public DbTableDataOptions Legacy()
        {
            TimeoutSeconds = 0;
            MaxEstimatedRows = 0;
            MaxPartitionsScanned = 0;
            MaxSkip = long.MaxValue;
            MaxBytes = 0;
            MaxCellBytes = int.MaxValue;
            Title = null;
            return this;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the main limits
        /// </summary>
        public override String ToString() => String.Concat(Title ?? "(no title)", ", max ", MaxAllowedRows.ToString(), " rows, ", SortColumns?.Count > 0 || FilterColumns?.Count > 0 ? String.Concat("unindexed sort on ", SortColumns?.Count.ToString() ?? "0", ", filter on ", FilterColumns?.Count.ToString() ?? "0", " column(s)") : "seek only", ", max estimate ", MaxEstimatedRows.ToString());
#endif//DEBUG
    }

    /// <summary>
    /// The options of a typed table (DbTableData.GetAsync&lt;T&gt; / GetTypedAsync&lt;T&gt;): the plain options plus column edits by member
    /// (a lambda, no column indices) and extra columns computed from the row.
    /// Edits run on the served columns before HandleCc: no ModifyColumns / Cols == null handling, no column indices.
    /// Ex: <c>o => o.Hide(x => x.ClientId, r.Param != null).Format(x => x.Id, link).Add("Code", x => Encode(x.Id))</c>
    /// </summary>
    /// <typeparam name="T">The row type</typeparam>
    public sealed class DbTableDataOptions<T> : DbTableDataOptions
    {
        internal List<(String Member, Action<TableDataColumn> Edit)> Edits;
        internal List<DbTableDataExtraColumn<T>> Extras;
        internal HashSet<String> Removed;

        /// <summary>
        /// Don't serve the columns of these members (never selected, ex: a fingerprint or a big blob). Computed columns are computed from
        /// the served members only: a removed member is default there. Ex: o.Remove(x => x.Fingerprint)
        /// </summary>
        public DbTableDataOptions<T> Remove(params System.Linq.Expressions.Expression<Func<T, Object>>[] members)
        {
            ArgumentNullException.ThrowIfNull(members);
            foreach (var m in members)
                (Removed ??= new(StringComparer.Ordinal)).Add(DbTableDataMembers.NameOf(m));
            return this;
        }

        /// <summary>
        /// Edit the served column of a member (title, format, description, props). A member that isn't served (sensitive, not in
        /// <see cref="DbTableDataOptions.Columns"/>) is ignored. The sort / filter props can be removed, never added (they are the server's,
        /// see DbAllowSortAttribute / DbAllowFilterAttribute). Ex: o.Column(x => x.Id, c => c.Desc = "The id")
        /// </summary>
        public DbTableDataOptions<T> Column(System.Linq.Expressions.Expression<Func<T, Object>> member, Action<TableDataColumn> edit)
            => Column(DbTableDataMembers.NameOf(member), edit);

        /// <summary>
        /// Edit the served column with this name (a member name, a column name or the name of an extra column), ignored when not served
        /// </summary>
        public DbTableDataOptions<T> Column(String name, Action<TableDataColumn> edit)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            ArgumentNullException.ThrowIfNull(edit);
            (Edits ??= new()).Add((name, edit));
            return this;
        }

        /// <summary>
        /// Hide (or show) the column of a member (the TableDataColumnProps.Hide flag). Ex: o.Hide(x => x.ClientId, r.Param != null)
        /// </summary>
        public DbTableDataOptions<T> Hide(System.Linq.Expressions.Expression<Func<T, Object>> member, bool hide = true)
            => Column(member, c => c.Props = hide ? c.Props | TableDataColumnProps.Hide : c.Props & ~TableDataColumnProps.Hide);

        /// <summary>
        /// Set the display format of the column of a member (ex: new TableDataUrlAttribute("{0}", link).Value)
        /// </summary>
        public DbTableDataOptions<T> Format(System.Linq.Expressions.Expression<Func<T, Object>> member, String format)
            => Column(member, c => c.Format = format);

        /// <summary>
        /// Add a column computed from the row: a T materialized from the stored values of the page row (members that are not served stay
        /// default). Placed after the served columns in the order added, or right after the column of a member (after). It can't be
        /// sorted or filtered. Ex: o.Add("Code", x => CodeGen.Encode(x.Id), c => c.Format = link, after: x => x.Id)
        /// </summary>
        /// <typeparam name="TValue">The value type (the column's type)</typeparam>
        /// <param name="name">The column name (unique on the page)</param>
        /// <param name="value">The value of a row</param>
        /// <param name="edit">Optional: title, format, description, props of the new column (the title defaults to the name)</param>
        /// <param name="after">Optional: the member whose column the new column follows (default: at the end)</param>
        public DbTableDataOptions<T> Add<TValue>(String name, Func<T, TValue> value, Action<TableDataColumn> edit = null, System.Linq.Expressions.Expression<Func<T, Object>> after = null)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            ArgumentNullException.ThrowIfNull(value);
            var c = new TableDataColumn { Name = name, Title = name, Type = (Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue)).FullName };
            edit?.Invoke(c);
            (Extras ??= new()).Add(new DbTableDataExtraColumn<T>(c, x => value(x), after == null ? null : DbTableDataMembers.NameOf(after)));
            return this;
        }
    }

    /// <summary>
    /// An extra column of a typed table page (DbTableDataOptions&lt;T&gt;.Add)
    /// </summary>
    internal sealed record DbTableDataExtraColumn<T>(TableDataColumn Column, Func<T, Object> Value, String After);

    /// <summary>
    /// Member names from member lambdas
    /// </summary>
    internal static class DbTableDataMembers
    {
        /// <summary>
        /// The member name of x => x.Member (boxing conversions allowed)
        /// </summary>
        public static String NameOf(System.Linq.Expressions.LambdaExpression e)
        {
            ArgumentNullException.ThrowIfNull(e);
            var b = e.Body;
            while (b is System.Linq.Expressions.UnaryExpression u && (u.NodeType == System.Linq.Expressions.ExpressionType.Convert || u.NodeType == System.Linq.Expressions.ExpressionType.ConvertChecked))
                b = u.Operand;
            if (b is System.Linq.Expressions.MemberExpression m && m.Expression is System.Linq.Expressions.ParameterExpression)
                return m.Member.Name;
            throw new ArgumentException(String.Concat("Expected a member of the row (x => x.Member), got ", e.Body.ToString()), nameof(e));
        }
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
        /// A filter / sort that can't use an index (see DbAllowSortAttribute / DbAllowFilterAttribute)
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
