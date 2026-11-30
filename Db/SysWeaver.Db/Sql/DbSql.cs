using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace SysWeaver.Db
{
    /// <summary>
    /// A ready to execute statement: SQL text + parameter values.
    ///
    /// Statements generated from code are split in two parts:
    /// - <see cref="DbStatement"/>: the cached, immutable part (SQL text, parameter names and types, column layout for reading).
    ///   Created once per distinct statement shape, never per execution.
    /// - <see cref="DbSql"/>: a statement + the values for this execution (pooled parameter value storage).
    ///
    /// Debugging: <see cref="ToDebugString"/> returns the SQL with values inlined as literals (copy / paste into a SQL client works; values are
    /// shown as ? unless DbParams.LogValues, sensitive ones always masked). In debug builds ToString() returns the same.
    /// </summary>
    /// <remarks>
    /// Lifetime: short. It holds POOLED parameter storage, so dispose it (<c>using var sql = table.ToSelectSql(...)</c>) or read
    /// <see cref="Text"/> / <see cref="ToDebugString"/> right away; using it after Dispose is a bug (diagnostics hand out snapshots instead:
    /// <see cref="DbSqlSnapshot"/>). The statement part is shared and immutable, the values are yours.
    /// Thread safety: the cached <see cref="DbStatement"/> is thread safe, the value storage belongs to one execution (not shared).
    /// Relation: produced by <c>DbTable.To*Sql</c>, compiled queries and raw SQL (<see cref="DbSqlHandler"/>); executed by the session
    /// (<c>ExecuteAsync(DbSql)</c>, <c>ReaderAsync(DbSql)</c>); never built by concatenating SQL text.
    /// </remarks>
    [DebuggerDisplay("{ToDebugString(),nq}")]
    public sealed class DbSql : IDisposable
    {
        /// <summary>
        /// The cached statement (text, parameter infos, id)
        /// </summary>
        public DbStatement Statement { get; private set; }

        /// <summary>
        /// The parameter values for this execution
        /// </summary>
        public DbParamValues Values { get; private set; }

        /// <summary>
        /// Command timeout override in seconds (null = session / db default).
        /// Some admin statements need very long timeouts (hours).
        /// </summary>
        public int? TimeoutSeconds { get; set; }

        /// <summary>
        /// The text exactly as sent to the server (with placeholders)
        /// </summary>
        public String Text => Statement.Text;

        /// <summary>
        /// The statement was rendered from DECLARED types (the table was not adopted yet): parameter types can differ after adoption
        /// </summary>
        internal bool Declared;

        /// <summary>
        /// Show the values in debug text (DbParams.LogValues of the Database that built it)
        /// </summary>
        internal bool LogValues;

        /// <summary>
        /// SQL text with all parameter values inlined as provider literals (strings escaped, binary as hex, dates in ISO etc); every value is
        /// shown as ? unless DbParams.LogValues, sensitive ones are always masked.
        /// Long values are truncated in the middle ("...[12345 bytes]...") unless full is true.
        /// Never use the result for execution.
        /// </summary>
        public String ToDebugString(bool full = false)
        {
            var text = DbDebugText.Inline(Statement, Values, LogValues, full);
            return Declared ? String.Concat(text, " -- declared types, not adopted") : text;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToDebugString()
        /// </summary>
        public override String ToString() => ToDebugString();
#endif//DEBUG

        /// <summary>
        /// Returns the parameter values to the pool
        /// </summary>
        public void Dispose()
        {
            var v = Values;
            if (v == null)
                return;
            Values = null;
            DbParamValues.Return(v);
        }

        internal DbSql(DbStatement statement, DbParamValues values)
        {
            Statement = statement;
            Values = values;
        }

        /// <summary>
        /// The per thread DbSql of observer events (DbStatementEvent.Sql is valid only during the callback): one object per thread instead of
        /// one per event (48 B per statement with an observer)
        /// </summary>
        [ThreadStatic]
        static DbSql EventSql;

        /// <summary>
        /// The DbSql of an observer event (the per thread one when free: an observer that runs statements gets a new one for those)
        /// </summary>
        internal static DbSql RentEvent(DbStatement st, DbParamValues v, bool logValues)
        {
            var s = EventSql;
            if (s == null)
                s = new DbSql(st, v);
            else
            {
                EventSql = null;
                s.Statement = st;
                s.Values = v;
                s.TimeoutSeconds = null;
                s.Declared = false;
            }
            s.LogValues = logValues;
            return s;
        }

        /// <summary>
        /// The callbacks of the event are done: the values are not referenced any more (the caller owns them), the object is kept for the thread
        /// </summary>
        internal static void ReturnEvent(DbSql s)
        {
            if (s == null)
                return;
            s.Values = null;
            EventSql = s;
        }
    }


    /// <summary>
    /// The immutable, cached part of a statement.
    /// One instance per statement cache key (dialect id, DbTableKey, adoption version of the DbTableRef, statement kind, shape hash of the
    /// model; raw SQL: literal parts + hole kinds + IN bucket sizes), never per value or timeout, stored in a bounded cache (LRU, default
    /// 4096 entries, stats exposed). A version mismatch rebuilds the entry. Statements built from DECLARED types (ToSelectSql before
    /// adoption) never enter the execution cache. Compiled row materializers are cached on the statement.
    /// </summary>
    public sealed class DbStatement
    {
        /// <summary>
        /// SQL as sent to the server, ex: "SELECT `Id`,`Name` FROM `Chat`.`Room_Lobby` WHERE `Id` &lt; @p0 ORDER BY `Id` DESC LIMIT 50"
        /// </summary>
        public String Text { get; }

        /// <summary>
        /// What the statement does (for stats, read only checks and the fake provider's matcher)
        /// </summary>
        public DbStatementKind Kind { get; }

        /// <summary>
        /// Parameter names and types (values live in <see cref="DbParamValues"/>)
        /// </summary>
        public IReadOnlyList<DbParamInfo> Params { get; }

        /// <summary>
        /// The main table of the statement (for logging / stats), may be null for raw SQL
        /// </summary>
        public DbTableRef Table { get; }

        /// <summary>
        /// A short stable id for stats and logs, ex: "Select:Chat.Room_*:3F2A" (table name families collapse to "*" when tables are created from a DbTableSet)
        /// </summary>
        public String Id { get; }

        /// <summary>
        /// The int slot of this statement, unique per Database (assigned when the statement enters the cache): every pooled connection keeps its
        /// prepared commands in an array indexed by it (no dictionary lookup per execution). 0 = not cached (rendered for ToSelectSql and friends).
        /// </summary>
        public int SlotId { get; internal set; }

        /// <summary>
        /// The holes of the statement in parameter order (raw SQL: collection holes with their bucket sizes, typed queries: the compiled value
        /// extractors). Taken from the cached statement on a cache hit: the translator / handler analysis runs on a miss only, so hole indices and
        /// IN buckets are never recomputed per call. The compiled row materializer lives in the same cached slot.
        /// </summary>
        internal IReadOnlyList<DbHole> Holes { get; }

        /// <summary>
        /// Per statement statistics (count, total / max time, rows), aggregated by <see cref="Id"/>.
        /// </summary>
        public DbStatementStats Stats { get; internal set; }

        /// <summary>
        /// The stats were registered with the Database's diagnostics (by statement id, on the first execution)
        /// </summary>
        internal bool StatsRegistered;

        /// <summary>
        /// The dialect that rendered the text (literals for debug output)
        /// </summary>
        internal DbDialect Dialect;

        /// <summary>
        /// Per parameter: the value must be masked in debug text ([DbSensitive], DbParams.SensitiveColumns), null = none is sensitive
        /// </summary>
        internal bool[] Sensitive;

        /// <summary>
        /// The cached row materializer of this statement (a DbRowReader of the result row type, set by the execution pipeline on first use)
        /// </summary>
        internal Object Materializer;

        /// <summary>
        /// The text was rendered from a statement model (an explicit column list): the result's column names are fixed by the text, so a cached
        /// materializer is checked by field count only (MySqlConnector decodes a new name string per GetName call and result). Raw SQL (SELECT *
        /// can change with the table) and the fake's scripted results are checked by name.
        /// </summary>
        internal bool FixedColumns;

        /// <summary>
        /// Server side prepare: 0 = not decided yet (counting <see cref="Uses"/>), 1 = prepared on every connection that executes it, -1 = never
        /// </summary>
        internal int PrepareState;

        /// <summary>
        /// Executions through a cached command while <see cref="PrepareState"/> is 0 (not exact under concurrency, it only picks hot statements)
        /// </summary>
        internal int Uses;

        /// <summary>
        /// Free slot for execution data the pipeline attaches to the statement (ex: the identity member to write back, the merge plan)
        /// </summary>
        internal Object Extra;

        /// <summary>
        /// The statement reads named partitions (DbTable.Partition): a missing relation is a missing partition (PostgreSql child tables)
        /// </summary>
        internal bool SelectsPartitions;

        /// <summary>
        /// The adoption version of the table the statement was built for (DbTable.Version), -1 = declared types
        /// </summary>
        internal int Version;

        /// <summary>
        /// The statement only contains parameters for the rows of a write (multi row inserts), number of rows rendered (0 = not a row write)
        /// </summary>
        internal int Rows;

        /// <summary>
        /// The text commands of this statement get (DbProvider.CommandText of Text, computed on first use), null = not computed yet
        /// </summary>
        String TheSendText;

        /// <summary>
        /// The text a command of this statement is created with: the provider's form of <see cref="Text"/> (MySql: positional placeholders)
        /// </summary>
        internal String SendText(DbProvider p) => TheSendText ??= Params.Count == 0 ? Text : p.CommandText(Text, Params) ?? Text;

        /// <summary>
        /// A typed statement rendered with DbTagMode.Caller: executed through a variant per call site (<see cref="ForCaller"/>)
        /// </summary>
        internal bool Taggable;

        /// <summary>
        /// This statement is the variant of a call site (its text has the tag)
        /// </summary>
        internal bool CallerVariant;

        /// <summary>
        /// The variants per call site (created on first use)
        /// </summary>
        System.Collections.Concurrent.ConcurrentDictionary<(String File, int Line), DbStatement> TheCallers;

        /// <summary>
        /// At most this many call sites per statement get a cached variant (a variant beyond is created per execution, without a command slot)
        /// </summary>
        const int MaxCallers = 256;

        /// <summary>
        /// DbTagMode.Caller: the statement as executed from a call site, "/* Select:s.Users:3F2A9C01 UserService.cs:120 */ SELECT ...".
        /// One variant per (statement, call site): a finite set, cached here; each variant has its own command slot (and so is its own prepared
        /// statement on the server) and shares the statistics, holes, parameters and plan of this statement. This statement when it isn't
        /// taggable or the call site is unknown.
        /// </summary>
        internal DbStatement ForCaller(Database db, String file, int line)
        {
            if (!Taggable || file == null)
                return this;
            var map = TheCallers;
            if (map == null)
            {
                System.Threading.Interlocked.CompareExchange(ref TheCallers, new System.Collections.Concurrent.ConcurrentDictionary<(String, int), DbStatement>(), null);
                map = TheCallers;
            }
            var key = (file, line);
            if (map.TryGetValue(key, out var v))
                return v;
            var cached = map.Count < MaxCallers;
            v = new DbStatement(String.Concat("/* ", Id, " ", DbCallers.Text(file, line), " */ ", Text), Kind, Params, Table, Id, cached && SlotId > 0 ? db.AllocSlot() : 0, Holes)
            {
                Dialect = Dialect,
                Sensitive = Sensitive,
                FixedColumns = FixedColumns,
                PrepareState = PrepareState < 0 ? -1 : 0,
                Extra = Extra,
                SelectsPartitions = SelectsPartitions,
                Version = Version,
                Rows = Rows,
                Stats = Stats,
                StatsRegistered = StatsRegistered,
                CallerVariant = true,
            };
            return cached ? map.GetOrAdd(key, v) : v;
        }

        internal DbStatement(String text, DbStatementKind kind, IReadOnlyList<DbParamInfo> ps, DbTableRef table, String id, int slotId, IReadOnlyList<DbHole> holes)
        {
            Text = text;
            Kind = kind;
            Params = ps ?? Array.Empty<DbParamInfo>();
            Table = table;
            Id = id;
            SlotId = slotId;
            Holes = holes ?? Array.Empty<DbHole>();
            Stats = new DbStatementStats { Id = id, Table = table, Sql = text };
        }

        /// <summary>
        /// The stable statement id: kind, table and a hash of the text, ex: "Select:s.Products:3F2A9C01"
        /// </summary>
        internal static String MakeId(DbStatementKind kind, DbTableRef table, ReadOnlySpan<char> text)
        {
            var h = DbHash.Text(text);
            var hex = ((uint)(h ^ (h >> 32))).ToString("X8");
            if (table == null)
                return String.Concat(kind.ToString(), ":", hex);
            return String.Concat(kind.ToString(), ":", table.Schema == null ? table.Name : String.Concat(table.Schema, ".", table.Name), ":", hex);
        }

#if DEBUG
        /// <summary>
        /// Debug only: id, kind, table, slot, parameter count and the text
        /// </summary>
        public override String ToString() => String.Concat("[", Id, " slot ", SlotId.ToString(), ", ", Params.Count.ToString(), " params, v", Version.ToString(), "] ", Text);
#endif//DEBUG
    }

    /// <summary>
    /// The kind of a statement (part of the statement cache key)
    /// </summary>
    public enum DbStatementKind : byte
    {
        /// <summary>
        /// A select (rows, projections, counts, exists)
        /// </summary>
        Select,
        /// <summary>
        /// An insert
        /// </summary>
        Insert,
        /// <summary>
        /// An insert that skips rows whose key exists (MySql INSERT IGNORE after client side validation, PostgreSql ON CONFLICT DO NOTHING)
        /// </summary>
        InsertIgnore,
        /// <summary>
        /// An upsert (insert or merge)
        /// </summary>
        Upsert,
        /// <summary>
        /// An update
        /// </summary>
        Update,
        /// <summary>
        /// A delete
        /// </summary>
        Delete,
        /// <summary>
        /// Schema changes (ensure, partition maintenance, index tool)
        /// </summary>
        Ddl,
        /// <summary>
        /// Raw SQL (interpolated or DbSql.Create)
        /// </summary>
        Raw,
    }

    /// <summary>
    /// A parameter of a statement: placeholder name, CLR type of the value, the column type it binds as (adopted when it targets a column)
    /// </summary>
    public readonly record struct DbParamInfo(String Name, Type ClrType, DbColumnType DbType);


    /// <summary>
    /// Parameter values for one execution, pooled.
    /// Values are stored typed (one small typed slot per parameter) and handed to the provider via <see cref="DbProvider.AddParameter{T}"/>,
    /// so no boxing happens in the core (MySqlConnector boxes internally, Npgsql doesn't).
    /// </summary>
    /// <remarks>
    /// Slots: unmanaged values up to 16 bytes are stored inline (no boxing), references (String, byte[], arrays) as the reference; only a
    /// larger or reference containing struct (rare, ex: decimal?) is boxed. Visiting is typed (<see cref="Visit{TVisitor}"/>).
    /// Not thread safe: one instance belongs to one execution.
    /// </remarks>
    public sealed class DbParamValues
    {
        /// <summary>
        /// Behind the per thread cache (a bounded pool that allocates nothing per return; full = the instance is dropped). As big as a pipelined
        /// window has statements (DbSession.PipelineStatements): a bulk write of one statement per row (identities on MySql) holds a set per row
        /// until its window is sent, so the next window / write reuses them. Stack mode: bursts of rents / returns cost O(1) each.
        /// </summary>
        static readonly DbFreeList<DbParamValues> Pool = new(DbSession.PipelineStatements, true);

        [ThreadStatic]
        static DbParamValues Cache0;

        [ThreadStatic]
        static DbParamValues Cache1;

        DbParamSlot[] Slots = new DbParamSlot[8];
        int Used;

        /// <summary>
        /// The array parameters of chunk statements, kept between executions (index = parameter index; null = not kept, see KeepArrays)
        /// </summary>
        Array[] Arrays;
        int[] ArraySizes;

        /// <summary>
        /// The bytes of the kept arrays
        /// </summary>
        internal int ArrayBytesKept { get; private set; }

        /// <summary>
        /// The largest array kept for reuse, bytes (a chunk of 1000 rows of 16 byte values is 16 KB)
        /// </summary>
        const int MaxKeptArray = 256 * 1024;

        /// <summary>
        /// Keep the arrays of <see cref="RentArray{T}"/> for the next execution (the session's chunk value sets only: nobody else sees the arrays)
        /// </summary>
        /// <summary>
        /// The length of the kept arrays (0 = none)
        /// </summary>
        internal int ArrayRows;

        internal void KeepArrays()
        {
            if (Arrays != null)
                return;
            Arrays = new Array[8];
            ArraySizes = new int[8];
        }

        /// <summary>
        /// Forget the kept arrays (the instance goes back to the shared pool)
        /// </summary>
        internal void DropArrays()
        {
            Arrays = null;
            ArraySizes = null;
            ArrayBytesKept = 0;
            ArrayRows = 0;
        }

        /// <summary>
        /// An array of n values for parameter index: the one of the previous execution when it has exactly n (every element is written by the
        /// caller), else a new one
        /// </summary>
        internal T[] RentArray<T>(int index, int n)
        {
            var a = Arrays;
            if (a == null)
                return new T[n];
            if (index >= a.Length)
            {
                Array.Resize(ref a, Math.Max(index + 1, a.Length * 2));
                Arrays = a;
                Array.Resize(ref ArraySizes, a.Length);
            }
            if (a[index] is T[] t && t.GetType() == typeof(T[]) && t.Length == n)
                return t;
            var r = new T[n];
            var size = (long)n * Unsafe.SizeOf<T>();
            if (size > MaxKeptArray)
                size = 0;
            a[index] = size == 0 ? null : r;
            ArrayRows = n;
            ArrayBytesKept += (int)size - ArraySizes[index];
            ArraySizes[index] = (int)size;
            return r;
        }

        bool IsKept(Object o)
        {
            if (o is not Array x || Arrays is not Array[] a)
                return false;
            foreach (var k in a)
                if (ReferenceEquals(k, x))
                    return true;
            return false;
        }
        bool Rented;

        /// <summary>
        /// Rent an empty instance from the pool
        /// </summary>
        internal static DbParamValues Rent()
        {
            // a per thread cache of two instances in front of the pool (a call rents the staging and the bound values), no shared state touched
            var c = Cache0;
            if (c != null)
            {
                Cache0 = null;
                c.Rented = true;
                return c;
            }
            c = Cache1;
            if (c != null)
            {
                Cache1 = null;
                c.Rented = true;
                return c;
            }
            var v = Pool.Rent() ?? new DbParamValues();
            v.Rented = true;
            return v;
        }

        /// <summary>
        /// Reset and return an instance to the pool (idempotent per rent)
        /// </summary>
        internal static void Return(DbParamValues v)
        {
            if (v == null || !v.Rented)
                return;
            v.Rented = false;
            v.Reset();
            if (Cache0 == null)
            {
                Cache0 = v;
                return;
            }
            if (Cache1 == null)
            {
                Cache1 = v;
                return;
            }
            Pool.Return(v);
        }

        /// <summary>
        /// Number of parameter slots in use (the highest index set + 1)
        /// </summary>
        public int Count => Used;

        /// <summary>
        /// Set the value of parameter index (typed slot, no boxing). Indices come from the statement (DbParameterNode.Index, the fragment hooks'
        /// parameter indices), so values can be bound in any order; a slot is retyped when T differs from the previous execution.
        /// Every index 0..n-1 of the statement is set before execution (checked: a missing slot throws <see cref="DbUsageException"/>
        /// (<see cref="DbUsageRule.ParameterNotSet"/>), never sends a stale value).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set<T>(int index, in T value)
        {
            var s = Slots;
            if ((uint)index >= (uint)s.Length)
                s = Grow(index);
            ref var slot = ref s[index];
            DbSlotType<T>.Store(ref slot, value);
            if (index >= Used)
                Used = index + 1;
        }

        DbParamSlot[] Grow(int index)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            var n = new DbParamSlot[Math.Max(index + 1, Slots.Length * 2)];
            Slots.AsSpan(0, Used).CopyTo(n);
            Slots = n;
            return n;
        }

        /// <summary>
        /// The number of slots the instance holds without growing
        /// </summary>
        internal int Capacity => Slots.Length;

        /// <summary>
        /// Make room for n slots in one step (a bulk chunk statement of thousands of parameters: one array of the size, not a doubling chain)
        /// </summary>
        internal void EnsureCapacity(int n)
        {
            if (n > Slots.Length)
                Grow(n - 1);
        }

        /// <summary>
        /// True if the slot of parameter index was set since the last <see cref="Reset"/>
        /// </summary>
        internal bool IsSet(int index) => (uint)index < (uint)Used && Slots[index].Type != null;

        /// <summary>
        /// The CLR type of the value in a slot (null = not set)
        /// </summary>
        internal Type TypeOf(int index) => (uint)index < (uint)Used ? Slots[index].Type?.ClrType : null;

        /// <summary>
        /// The typed operations of a slot (one instance per value type: comparing them compares the CLR types without a virtual call), null =
        /// not set
        /// </summary>
        internal DbSlotType SlotTypeOf(int index) => (uint)index < (uint)Used ? Slots[index].Type : null;

        /// <summary>
        /// Throw <see cref="DbUsageException"/> (<see cref="DbUsageRule.ParameterNotSet"/>) unless every slot 0..count-1 is set
        /// </summary>
        internal void CheckComplete(int count, String statementId)
        {
            var s = Slots;
            if (count > Used)
                ThrowNotSet(Used, statementId);
            for (var i = 0; i < count; ++i)
                if (s[i].Type == null)
                    ThrowNotSet(i, statementId);
        }

        static void ThrowNotSet(int index, String statementId)
            => throw new DbUsageException(String.Concat("Parameter ", index.ToString(), " of statement ", statementId, " is not set"), DbUsageRule.ParameterNotSet);

        /// <summary>
        /// The value of parameter index, BOXED (for tests and diagnostics only: the execution path never boxes). An IN list bucket is one
        /// value per slot (padding included), a PostgreSql array parameter is the array, a byte[] hole is the byte[]. Throws
        /// ArgumentOutOfRangeException for an index outside 0 .. Count - 1; a slot that is not set returns null.
        /// </summary>
        public Object Get(int index)
        {
            if ((uint)index >= (uint)Used)
                throw new ArgumentOutOfRangeException(nameof(index), index, "Parameter index outside 0 .. Count - 1");
            ref var slot = ref Slots[index];
            var v = slot.Type?.Box(ref slot);
            // a kept array is overwritten by the next execution: the caller gets a copy
            return IsKept(v) ? ((Array)v).Clone() : v;
        }

        /// <summary>
        /// All values in parameter order, boxed (a new array, for tests and diagnostics: Get(0) .. Get(Count - 1)). Not masked: the
        /// DbParams.LogValues / [DbSensitive] masking applies to debug text (DbSqlSnapshot, logs), not to this.
        /// </summary>
        public Object[] ToArray()
        {
            var c = Used;
            var r = new Object[c];
            for (var i = 0; i < c; ++i)
                r[i] = Get(i);
            return r;
        }

        /// <summary>
        /// Clear all slots for the next execution (the storage is kept: pooled, no allocation per execution)
        /// </summary>
        public void Reset()
        {
            var c = Used;
            if (c == 0)
                return;
            Slots.AsSpan(0, c).Clear();
            Used = 0;
        }

        /// <summary>
        /// Visit all values typed (used to bind parameters and to render debug literals)
        /// </summary>
        public void Visit<TVisitor>(ref TVisitor visitor) where TVisitor : struct, IDbParamVisitor
        {
            var c = Used;
            var s = Slots;
            for (var i = 0; i < c; ++i)
            {
                ref var slot = ref s[i];
                slot.Type?.Visit(ref visitor, i, ref slot);
            }
        }

        /// <summary>
        /// Set the values of a cached command's parameters (parameter i = slot i, slots not set are skipped), typed: the same as Visit with a
        /// visitor that calls p.SetParameter(c[i], value), one plain virtual call per value instead of a generic virtual one
        /// </summary>
        internal void SetParameters(DbProvider p, DbParameterCollection c)
        {
            var n = Used;
            var s = Slots;
            for (var i = 0; i < n; ++i)
            {
                ref var slot = ref s[i];
                slot.Type?.SetParameter(p, c[i], ref slot);
            }
        }

        /// <summary>
        /// Visit one value typed (nothing for a slot that is not set)
        /// </summary>
        internal void VisitOne<TVisitor>(int index, ref TVisitor visitor) where TVisitor : struct, IDbParamVisitor
        {
            if ((uint)index >= (uint)Used)
                return;
            ref var slot = ref Slots[index];
            slot.Type?.Visit(ref visitor, index, ref slot);
        }

        /// <summary>
        /// Copy every set value to target, at index + offset (typed, no boxing): merges the values of raw SQL fragments into a statement
        /// </summary>
        internal void CopyTo(DbParamValues target, int offset)
        {
            var c = Used;
            var s = Slots;
            for (var i = 0; i < c; ++i)
            {
                ref var slot = ref s[i];
                slot.Type?.CopyTo(ref slot, target, i + offset);
            }
        }

        /// <summary>
        /// Copy one slot to a slot of another instance (typed, no boxing)
        /// </summary>
        internal void CopySlot(int from, DbParamValues target, int to)
        {
            if ((uint)from >= (uint)Used)
                return;
            ref var slot = ref Slots[from];
            slot.Type?.CopyTo(ref slot, target, to);
        }

        /// <summary>
        /// The typed value of a slot (default when not set; converted through a box when the slot holds another type)
        /// </summary>
        internal T GetTyped<T>(int index)
        {
            if ((uint)index >= (uint)Used)
                return default;
            ref var slot = ref Slots[index];
            if (slot.Type is DbSlotType<T>)
                return DbSlotType<T>.Load(ref slot);
            var b = slot.Type?.Box(ref slot);
            return b is T t ? t : default;
        }

        /// <summary>
        /// Copy the value of slot from into slot to (typed, IN list padding repeats the last value)
        /// </summary>
        internal void Repeat(int from, int to)
        {
            ref var slot = ref Slots[from];
            slot.Type?.CopyTo(ref slot, this, to);
        }

        /// <summary>
        /// A rough upper estimate of the bytes the values take on the wire as SQL text (MySqlConnector writes text protocol values into the
        /// statement): bounds the size of a pipelined round trip. Strings count 2 bytes per char (UTF-8 and escaping head room), byte[] 2 per
        /// byte, arrays per element, every other value 24.
        /// </summary>
        internal long EstimateBytes()
        {
            var c = Used;
            var s = Slots;
            long n = 0;
            for (var i = 0; i < c; ++i)
            {
                n += s[i].Ref switch
                {
                    null => 24,
                    String t => 2L * t.Length + 4,
                    byte[] b => 2L * b.Length + 10,
                    String[] a => ArrayBytes(a),
                    Array a => 16L * a.Length + 16,
                    _ => 32,
                };
            }
            return n;
        }

        static long ArrayBytes(String[] a)
        {
            long n = 16;
            foreach (var t in a)
                n += t == null ? 4 : 2L * t.Length + 4;
            return n;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the values (boxed) with their types
        /// </summary>
        public override String ToString()
        {
            var sb = new StringBuilder();
            sb.Append(Used).Append(" values");
            for (var i = 0; i < Used; ++i)
            {
                sb.Append(i == 0 ? ": " : ", ").Append('[').Append(i).Append("] ");
                var v = Get(i);
                sb.Append(v == null ? "null" : v.ToString());
            }
            return sb.ToString();
        }
#endif//DEBUG
    }

    /// <summary>
    /// One typed parameter slot: 16 inline bytes for unmanaged values, a reference otherwise
    /// </summary>
    internal struct DbParamSlot
    {
        public DbSlotType Type;
        public Object Ref;
        public DbInline16 Data;
    }

    /// <summary>
    /// 16 bytes of inline storage
    /// </summary>
    internal struct DbInline16
    {
        public UInt64 A;
        public UInt64 B;
    }

    /// <summary>
    /// The typed operations of a slot (one singleton per value type, no type switch per value)
    /// </summary>
    internal abstract class DbSlotType
    {
        public abstract Type ClrType { get; }
        public abstract void Visit<TVisitor>(ref TVisitor visitor, int index, ref DbParamSlot slot) where TVisitor : struct, IDbParamVisitor;
        public abstract Object Box(ref DbParamSlot slot);
        public abstract void CopyTo(ref DbParamSlot slot, DbParamValues target, int index);

        /// <summary>
        /// The new value of a cached command's parameter (DbProvider.SetParameter&lt;T&gt;): a plain virtual call per value, Visit with a visitor
        /// is a generic virtual method (a dispatch lookup per value)
        /// </summary>
        public abstract void SetParameter(DbProvider p, DbParameter target, ref DbParamSlot slot);
    }

    /// <summary>
    /// A provider's typed setter of reused parameters of T (<see cref="DbProvider.ParamSetter{T}"/>)
    /// </summary>
    internal abstract class DbParamSetter<T>
    {
        public abstract void Set(DbParameter target, T value);
    }

    internal sealed class DbSlotType<T> : DbSlotType
    {
        public static readonly DbSlotType<T> Instance = new DbSlotType<T>();

        static readonly bool Inline = !RuntimeHelpers.IsReferenceOrContainsReferences<T>() && Unsafe.SizeOf<T>() <= 16;
        static readonly bool IsRef = !typeof(T).IsValueType;

        /// <summary>
        /// A Nullable of a 16 byte value (Guid?, decimal?: 20 / 24 bytes, too big for Data): the value goes into Data and Ref is
        /// <see cref="DbSlotNullable.HasValue"/> (null = no value), instead of a box per value (~30 KB per 1000 mixed rows)
        /// </summary>
        static readonly DbSlotNullable<T> Nullable16 = DbSlotNullable.For<T>();

        public override Type ClrType => typeof(T);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(ref DbParamSlot slot, in T value)
        {
            slot.Type = Instance;
            if (Inline)
            {
                Unsafe.As<DbInline16, T>(ref slot.Data) = value;
                slot.Ref = null;
                return;
            }
            if (IsRef)
            {
                slot.Ref = Unsafe.As<T, Object>(ref Unsafe.AsRef(in value));
                return;
            }
            if (Nullable16 != null)
            {
                Nullable16.Store(ref slot, in value);
                return;
            }
            slot.Ref = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Load(ref DbParamSlot slot)
        {
            if (Inline)
                return Unsafe.As<DbInline16, T>(ref slot.Data);
            if (IsRef)
                return Unsafe.As<Object, T>(ref slot.Ref);
            if (Nullable16 != null)
                return Nullable16.Load(ref slot);
            return slot.Ref == null ? default : (T)slot.Ref;
        }

        public override void Visit<TVisitor>(ref TVisitor visitor, int index, ref DbParamSlot slot) => visitor.Visit(index, Load(ref slot));

        public override Object Box(ref DbParamSlot slot) => Load(ref slot);

        public override void CopyTo(ref DbParamSlot slot, DbParamValues target, int index) => target.Set(index, Load(ref slot));

        public override void SetParameter(DbProvider p, DbParameter target, ref DbParamSlot slot)
        {
            // the provider type's typed setter, cached here (one provider type per process in practice: a Database of another provider type
            // replaces it, a few allocations per switch)
            var b = Setter;
            if (b == null || b.Provider != p.GetType())
                Setter = b = new SetterOf(p.GetType(), p.ParamSetter<T>());
            if (b.Set != null)
                b.Set.Set(target, Load(ref slot));
            else
                p.SetParameter(target, Load(ref slot));
        }

        sealed class SetterOf(Type provider, DbParamSetter<T> set)
        {
            public readonly Type Provider = provider;
            public readonly DbParamSetter<T> Set = set;
        }

        /// <summary>
        /// The typed setter of the provider type that set a parameter of T last (null = none yet)
        /// </summary>
        SetterOf Setter;
    }

    /// <summary>
    /// The slot storage of a Nullable whose value fits DbInline16 but the Nullable doesn't (Guid?, decimal?): value in Data, Ref = HasValue
    /// </summary>
    internal abstract class DbSlotNullable<T>
    {
        public abstract void Store(ref DbParamSlot slot, in T value);
        public abstract T Load(ref DbParamSlot slot);
    }

    internal static class DbSlotNullable
    {
        /// <summary>
        /// The Ref of a slot that holds a value in Data (a shared marker, never read as a value)
        /// </summary>
        public static readonly Object HasValue = new();

        /// <summary>
        /// The storage for T = U? with an unmanaged U of up to 16 bytes and a Nullable of more than 16, else null
        /// </summary>
        public static DbSlotNullable<T> For<T>()
        {
            var u = Nullable.GetUnderlyingType(typeof(T));
            if (u == null || Unsafe.SizeOf<T>() <= 16)
                return null;
            var size = (int)typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf)).MakeGenericMethod(u).Invoke(null, null);
            var refs = (bool)typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences)).MakeGenericMethod(u).Invoke(null, null);
            if (size > 16 || refs)
                return null;
            return (DbSlotNullable<T>)Activator.CreateInstance(typeof(Of<>).MakeGenericType(u));
        }

        sealed class Of<U> : DbSlotNullable<U?> where U : struct
        {
            public override void Store(ref DbParamSlot slot, in U? value)
            {
                if (value.HasValue)
                {
                    Unsafe.As<DbInline16, U>(ref slot.Data) = value.GetValueOrDefault();
                    slot.Ref = HasValue;
                }
                else
                    slot.Ref = null;
            }

            public override U? Load(ref DbParamSlot slot) => slot.Ref != null ? Unsafe.As<DbInline16, U>(ref slot.Data) : null;
        }
    }

    /// <summary>
    /// A typed visitor over parameter values (no boxing)
    /// </summary>
    public interface IDbParamVisitor
    {
        /// <summary>
        /// Called once per parameter with its index and typed value
        /// </summary>
        void Visit<T>(int index, T value);
    }

    /// <summary>
    /// A reference to a table as used in SQL: (schema, name) plus the quoted text, computed once.
    /// </summary>
    public sealed class DbTableRef
    {
        /// <summary>
        /// Database / catalog part (SQL Server three part names, PostgreSql database), null = the connection's
        /// </summary>
        public String Catalog { get; init; }
        /// <summary>
        /// A session scoped temporary table (bulk staging): named by the dialect (#stg_x on SQL Server, a TEMPORARY table elsewhere), exempt from
        /// identifier validation, never in the catalog / ensure
        /// </summary>
        public bool Temporary { get; init; }
        /// <summary>
        /// Schema part (the name as bound, compared with the server's identifier comparer)
        /// </summary>
        public String Schema { get; }
        /// <summary>
        /// Table name (as bound)
        /// </summary>
        public String Name { get; }
        /// <summary>
        /// Quoted, qualified name, ex: `Chat`.`Room_Lobby` / "chat"."room_lobby"
        /// </summary>
        public String Quoted { get; }
#if DEBUG
        /// <summary>
        /// Debug only: the quoted name
        /// </summary>
        public override String ToString() => Quoted;
#endif//DEBUG
        internal DbTableRef(String schema, String name, String quoted)
        {
            Schema = schema;
            Name = name;
            Quoted = quoted;
        }

        /// <summary>
        /// A table reference quoted by a dialect
        /// </summary>
        internal static DbTableRef Create(DbDialect dialect, String schema, String name, bool temporary = false)
        {
            var w = new DbSqlWriter(dialect, 64);
            try
            {
                if (!temporary && !String.IsNullOrEmpty(schema))
                {
                    dialect.QuoteIdentifier(ref w, schema.AsSpan());
                    w.Append('.');
                }
                dialect.QuoteIdentifier(ref w, name.AsSpan());
                return new DbTableRef(temporary ? null : schema, name, w.ToText()) { Temporary = temporary };
            }
            finally
            {
                w.Dispose();
            }
        }
    }

    /// <summary>
    /// A raw SQL fragment, only created explicitly (never from user input).
    /// Used to put unparameterized text into interpolated SQL, ex: $"... ORDER BY {DbSql.Raw(dir)}" (avoid if possible)
    /// </summary>
    public readonly struct DbRaw
    {
        /// <summary>
        /// The raw text, inserted as is
        /// </summary>
        public readonly String Text;
        /// <summary>
        /// Wrap trusted raw text
        /// </summary>
        public DbRaw(String text) => Text = text;
#if DEBUG
        /// <summary>
        /// Debug only: the raw text
        /// </summary>
        public override String ToString() => Text;
#endif//DEBUG
    }

    /// <summary>
    /// Any identifier (schema, table, column, index name) for raw SQL: validated and quoted by the dialect, ex: $"DROP DATABASE {new DbIdentifier(name)}"
    /// </summary>
    public readonly record struct DbIdentifier(String Name);

    /// <summary>
    /// A quoted identifier (column), produced by DbTable&lt;T&gt;.Col(x => x.Member) or DbTable&lt;T&gt;.Col("Member").
    /// </summary>
    public readonly struct DbColumnRef
    {
        /// <summary>
        /// The quoted column name
        /// </summary>
        public readonly String Quoted;
        /// <summary>
        /// The mapped member (null for a column known only by name)
        /// </summary>
        public readonly DbMember Member;
        /// <summary>
        /// A column reference
        /// </summary>
        public DbColumnRef(String quoted, DbMember member)
        {
            Quoted = quoted;
            Member = member;
        }
#if DEBUG
        /// <summary>
        /// Debug only: the quoted column
        /// </summary>
        public override String ToString() => Quoted;
#endif//DEBUG
    }

    /// <summary>
    /// Renders statements with their values inlined (debug output only)
    /// </summary>
    internal static class DbDebugText
    {
        const int MaxValueChars = 200;

        struct LiteralVisitor : IDbParamVisitor
        {
            public DbDialect Dialect;
            public String Result;

            public void Visit<T>(int index, T value)
            {
                var w = new DbSqlWriter(Dialect, 64);
                try
                {
                    if (value is String s)
                        Dialect.QuotedString(ref w, s, true);
                    else
                        Dialect.Literal(ref w, value);
                    Result = w.ToText();
                }
                catch (Exception)
                {
                    Result = value?.ToString() ?? "NULL";
                }
                finally
                {
                    w.Dispose();
                }
            }
        }

        /// <summary>
        /// The literal text of one value (null = not set)
        /// </summary>
        public static String Literal(DbDialect dialect, DbParamValues values, int index, bool full)
        {
            var v = new LiteralVisitor { Dialect = dialect };
            values.VisitOne(index, ref v);
            var r = v.Result;
            if (r == null || full || r.Length <= MaxValueChars)
                return r;
            return String.Concat(r.Substring(0, MaxValueChars / 2), "...[" + r.Length.ToString() + " chars]...", r.Substring(r.Length - MaxValueChars / 2));
        }

        /// <summary>
        /// The literal text of every parameter of a statement for debug output: '***' for sensitive values, ? unless logValues, else the literal
        /// </summary>
        public static String[] Literals(DbStatement statement, DbParamValues values, bool logValues)
        {
            var n = statement.Params.Count;
            if (n == 0)
                return Array.Empty<String>();
            var r = new String[n];
            var sens = statement.Sensitive;
            var d = statement.Dialect;
            for (var i = 0; i < n; ++i)
                r[i] = sens != null && i < sens.Length && sens[i] ? "'***'" : !logValues || values == null || d == null ? "?" : Literal(d, values, i, false) ?? "?";
            return r;
        }

        /// <summary>
        /// Replace the placeholders of a text with precomputed literals (index = parameter index)
        /// </summary>
        public static String InlineLiterals(String text, DbDialect d, String[] literals)
        {
            var n = literals?.Length ?? 0;
            if (d == null || n == 0)
                return text;
            var p0 = d.Placeholder(0);
            var digits = 0;
            while (digits < p0.Length && Char.IsDigit(p0[p0.Length - 1 - digits]))
                ++digits;
            var prefix = p0.Substring(0, p0.Length - digits);
            var oneBased = p0[^1] == '1';
            var sb = new StringBuilder(text.Length + n * 8);
            var span = text.AsSpan();
            var pos = 0;
            while (pos < span.Length)
            {
                var i = span.Slice(pos).IndexOf(prefix);
                if (i < 0)
                {
                    sb.Append(span.Slice(pos));
                    break;
                }
                sb.Append(span.Slice(pos, i));
                var start = pos + i + prefix.Length;
                var e = start;
                while (e < span.Length && Char.IsDigit(span[e]))
                    ++e;
                if (e == start || !int.TryParse(span.Slice(start, e - start), out var num))
                {
                    sb.Append(prefix);
                    pos = start;
                    continue;
                }
                var index = oneBased ? num - 1 : num;
                if (index < 0 || index >= n)
                    sb.Append(span.Slice(pos + i, e - (pos + i)));
                else
                    sb.Append(literals[index]);
                pos = e;
            }
            return sb.ToString();
        }

        /// <summary>
        /// Replace the placeholders of a statement text with literals (? unless logValues, sensitive values always '***')
        /// </summary>
        public static String Inline(DbStatement statement, DbParamValues values, bool logValues, bool full)
        {
            var text = statement.Text;
            if (statement.Dialect == null || statement.Params.Count == 0)
                return text;
            var sb = new StringBuilder(text.Length + statement.Params.Count * 8);
            AppendInline(sb, statement, values, logValues, full);
            return sb.ToString();
        }

        /// <summary>
        /// <see cref="Inline"/> appended to a builder (the statement log line is built in one reused builder, no intermediate strings)
        /// </summary>
        public static void AppendInline(StringBuilder sb, DbStatement statement, DbParamValues values, bool logValues, bool full)
        {
            var text = statement.Text;
            var d = statement.Dialect;
            var n = statement.Params.Count;
            if (d == null || n == 0)
            {
                sb.Append(text);
                return;
            }
            var p0 = d.Placeholder(0);
            var digits = 0;
            while (digits < p0.Length && Char.IsDigit(p0[p0.Length - 1 - digits]))
                ++digits;
            var prefix = p0.AsSpan(0, p0.Length - digits);
            var oneBased = p0[^1] == '1';
            var span = text.AsSpan();
            var pos = 0;
            while (pos < span.Length)
            {
                var i = span.Slice(pos).IndexOf(prefix);
                if (i < 0)
                {
                    sb.Append(span.Slice(pos));
                    break;
                }
                sb.Append(span.Slice(pos, i));
                var start = pos + i + prefix.Length;
                var e = start;
                while (e < span.Length && Char.IsDigit(span[e]))
                    ++e;
                if (e == start || !int.TryParse(span.Slice(start, e - start), out var num))
                {
                    sb.Append(prefix);
                    pos = start;
                    continue;
                }
                var index = oneBased ? num - 1 : num;
                if (index < 0 || index >= n)
                {
                    sb.Append(span.Slice(pos + i, e - (pos + i)));
                    pos = e;
                    continue;
                }
                var sens = statement.Sensitive;
                if (sens != null && index < sens.Length && sens[index])
                    sb.Append("'***'");
                else if (!logValues || values == null)
                    sb.Append('?');
                else
                    sb.Append(Literal(d, values, index, full) ?? "?");
                pos = e;
            }
        }
    }
}
