using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// A bound table: (row type, schema, name, definition).
    ///
    /// This is THE answer to "multiple tables of the same data type": a table is a value you hold, not something derived from the type.
    /// <code>
    /// var lobby = db.Table&lt;DbChatMessage&gt;("Room_Lobby");
    /// var games = db.Table&lt;DbChatMessage&gt;("Room_Games");
    /// var hour  = db.Table&lt;DbOutletBase&gt;("Base_BetTime_UtcHour_Outlet", o => o.Provider("MySql", "ROW_FORMAT", "COMPRESSED"));
    /// </code>
    /// Everything that varies per table (partitioning, row format, page compression, data directories, comment) is in the definition,
    /// not in the type, so 288 tables of 8 types can each have their own settings.
    ///
    /// Identity and caching (what statements are cached by):
    /// - A binding is a VALUE: <see cref="Key"/> = (row type, schema, name, partition selection, definition id). Definitions are interned:
    ///   equal options give the same definition and id, different options a different id (an id, never a hash, so no collisions). With(...) / Partition(...) / As&lt;T&gt;()
    ///   return new instances with their own key, equal keys share cached statements, so creating them per call is fine (no cache misses).
    /// - Mutable state lives in the Database, not on the instance: one DbTableState per DbTableRef (names folded with the server's identifier
    ///   comparer, one physical table = one actual shape) holds the adoption version, the column bindings, the ensure results keyed by
    ///   (DbTableRef, definition id, policy) and the failure back off: a With(...) variant with another role,
    ///   policy, AllowMissingColumns or indices is validated on its own and never changes what the base binding reported or created.
    ///   So an evicted From("name") binding, or a second instance of the same table, never loses or duplicates that state.
    /// - Ensure / adoption bumps <see cref="Version"/>. Statement cache entries carry the version they were built for and are rebuilt when
    ///   it changed. Statements built from declared types (ToSelectSql before adoption) never enter the execution cache. Compiled queries
    ///   check it before executing.
    /// </summary>
    /// <remarks>
    /// Lifetime: cheap and immutable, so hold it in a field for the life of the Database (<c>db.Table&lt;T&gt;(...)</c> returns the cached binding)
    /// or create it per call; both share cached statements. A table never owns a connection and is not disposable.
    /// Thread safety: fully thread safe (immutable value + state kept in the Database under its own locks).
    /// Relation: created by <see cref="Database"/> (<c>Table&lt;T&gt;</c>, <c>TableSet</c>); every <see cref="DbSession"/> operation takes one
    /// (or uses the default table of T); <see cref="DbTableDef"/> is what the code wants, <see cref="Info"/> what the server has, and
    /// <see cref="Bindings"/> how the two were matched (adoption). The non generic base exists for code that handles tables of any row type
    /// (catalog, ensure, maintenance, TruncateAsync).
    /// </remarks>
    public abstract class DbTable
    {
        /// <summary>
        /// The Database this table is bound to
        /// </summary>
        public Database Db { get; }

        /// <summary>
        /// Schema and name, plus the quoted text
        /// </summary>
        public DbTableRef Ref => State?.ActualRef ?? DeclaredRef;

        /// <summary>
        /// The bound schema and name (Ref is the actual table: the old name of a [DbRenamedFrom] table adopted under it)
        /// </summary>
        internal readonly DbTableRef DeclaredRef;

        /// <summary>
        /// The table name
        /// </summary>
        public String Name => Ref.Name;
        /// <summary>
        /// The schema
        /// </summary>
        public String Schema => Ref.Schema;

        /// <summary>
        /// Value identity of this binding (statement cache key part)
        /// </summary>
        public DbTableKey Key => new DbTableKey(RowType, Ref.Schema, Ref.Name, PartitionSelectionId, Def.Id);

        /// <summary>
        /// The explicit partition selection (null = none)
        /// </summary>
        internal String[] PartitionNames;

        /// <summary>
        /// The partition selection interned to an int per Database (0 = none)
        /// </summary>
        internal int PartitionSelectionId;

        /// <summary>
        /// The binding was made through Database.Table (cached) without options
        /// </summary>
        internal bool DefaultOptions;

        /// <summary>
        /// The per Database adoption state of the physical table
        /// </summary>
        internal DbTableState State;

        /// <summary>
        /// The bulk inserts into this table that go one statement per row without trying to prove multi row identities: set after a block that
        /// other sessions' inserts interleaved with (doubled per failed proof in a row), see DbSession.ProvenIds.cs
        /// </summary>
        internal int ProofSkip;
        int ProofBackoff;

        /// <summary>
        /// A block could not be proven
        /// </summary>
        internal void ProofMissed(int max)
        {
            var n = Math.Min(max, Math.Max(16, ProofBackoff * 2));
            ProofBackoff = n;
            System.Threading.Volatile.Write(ref ProofSkip, n);
        }

        /// <summary>
        /// Every block of a write was proven
        /// </summary>
        internal void ProofHeld() => ProofBackoff = 0;

        /// <summary>
        /// The adoption version of this table: read from the per Database DbTableState of <see cref="Ref"/> (not stored on the instance, so
        /// every binding of the same physical table, With(...) variants included, sees the same value). Incremented when the table is
        /// ensured / re-validated and its column bindings change; part of the statement cache key.
        /// </summary>
        public int Version => State?.Version ?? 0;

        /// <summary>
        /// The row type
        /// </summary>
        public abstract Type RowType { get; }

        /// <summary>
        /// The table definition (from attributes + options + provider refinements)
        /// </summary>
        public DbTableDef Def
        {
            get
            {
                var s = State;
                return s == null ? DeclaredDef : s.DefOf(DeclaredDef);
            }
        }

        /// <summary>
        /// The declared definition (Def is the ADOPTED one after the table was adopted: actual column names, types and nullability)
        /// </summary>
        internal readonly DbTableDef DeclaredDef;

        /// <summary>
        /// The role of the table binding
        /// </summary>
        public DbTableRole Role => Def.Role;

        /// <summary>
        /// The table as it actually exists (from the catalog), null until the table was ensured / validated in this process.
        /// </summary>
        public DbTableInfo Info => State?.Info;

        /// <summary>
        /// How each mapped member binds to its actual column after ensure ("adoption"): the declared type in code may differ from the column type
        /// of an existing table and still work, ex: Guid member on a CHAR(36) column instead of BINARY(16) (the default),
        /// bool on TINYINT(1) / BIT(1), enum on INT / VARCHAR / ENUM, DateTime on DATETIME / DATETIME(6) / TIMESTAMP, long on INT (Lossy: a warning, an ERROR on key columns).
        /// Statements are generated with the ACTUAL types (parameter types, conversions), so existing tables never have to change.
        /// A table is ALWAYS adopted (catalog read) before its first statement in a process, also with AutoEnsure off (which only stops the
        /// creation of missing tables): no statement ever runs with declared types against an existing table. A failed adoption is cached as a
        /// failure (statements throw <see cref="DbSchemaException"/> with the reason) and retried after a back off, never treated as "ensured".
        /// </summary>
        public IReadOnlyList<DbColumnBinding> Bindings => State?.Bindings ?? DeclaredBindings();

        IReadOnlyList<DbColumnBinding> TheDeclared;

        /// <summary>
        /// The bindings of the declared definition (Actual = Declared), before the table was adopted
        /// </summary>
        internal IReadOnlyList<DbColumnBinding> DeclaredBindings()
        {
            var b = TheDeclared;
            if (b != null)
                return b;
            var cs = DeclaredDef.Columns;
            var l = new DbColumnBinding[cs.Count];
            for (var i = 0; i < l.Length; ++i)
                l[i] = new DbColumnBinding { Member = cs[i].Member, Declared = cs[i].Type, Actual = cs[i].Type, Compat = DbCompat.Compatible, Exists = true, Column = cs[i].Name };
            return TheDeclared = l;
        }

        /// <summary>
        /// The DDL that creates this table from its definition, as a list of statements in execution order, without executing anything (unit
        /// tests, scripts for a DBA): MySql one CREATE TABLE (indices and partitioning inline); PostgreSql the CREATE TABLE, then one CREATE INDEX
        /// per index, the partition child tables (overflow DEFAULT partition <c>&lt;table&gt;_pmax</c> included) and COMMENT ON. Rendered with
        /// the Database's dialect (the declared default profile before Ready), always from the DECLARED definition (no catalog read).
        /// </summary>
        /// <param name="ifNotExists">Render CREATE ... IF NOT EXISTS (the form ensure uses as a race guard)</param>
        /// <param name="dialect">The dialect to render with, null = the Database's</param>
        public IReadOnlyList<String> ToCreateStatements(bool ifNotExists = true, DbDialect dialect = null) => DeclaredDef.ToCreateStatements(ifNotExists, dialect ?? Db?.Dialect);

        /// <summary>
        /// The dialect statements of this binding are rendered with (the Database's)
        /// </summary>
        internal DbDialect Dialect => Db.Dialect;

#if DEBUG
        /// <summary>
        /// Debug only: the quoted table name, row type, definition id, partition selection and adoption version (raw SQL uses the
        /// interpolation hole {table}, never ToString)
        /// </summary>
        public override String ToString() => String.Concat(Ref.Quoted, " <", RowType.Name, "> def#", Def.Id.ToString(), PartitionNames == null ? "" : " PARTITION(" + String.Join(", ", PartitionNames) + ")", " v", Version.ToString());
#endif//DEBUG

        /// <summary>
        /// For the library's own binding code (the constructor of <see cref="DbTable{T}"/>); user code gets tables from <see cref="Database"/>.
        /// </summary>
        protected DbTable(Database db, DbTableRef r, DbTableDef def)
        {
            Db = db;
            DeclaredRef = r;
            DeclaredDef = def.DeclaredDef ?? def;
        }
    }


    /// <summary>
    /// A bound table of a specific row type.
    /// Operations are on <see cref="DbSession"/> (s.SelectAsync(table, ...)), this class holds metadata and column helpers.
    /// </summary>
    /// <remarks>
    /// Lifetime and thread safety: see <see cref="DbTable"/> (immutable, thread safe, hold it as long as you like). <c>As</c>, <c>With</c> and
    /// <c>Partition</c> return NEW bindings of the same physical table (with their own key); the original is never changed.
    /// The <c>To*Sql</c> methods render statements without a connection: the way to unit test and debug what would run.
    /// </remarks>
    /// <typeparam name="T">The row type (a class, struct, record or - through <c>As</c> - an interface / base class)</typeparam>
    public sealed class DbTable<T> : DbTable, IDbViewSource
    {
        DbTable IDbViewSource.ViewSource => ViewOf;

        /// <inheritdoc/>
        public override Type RowType => typeof(T);

        /// <summary>
        /// The mapping of the row type (members, columns, key, identity): shared by every table of T.
        /// </summary>
        public DbTypeMap<T> Map => DbTypeMap<T>.Instance;

        /// <summary>
        /// Quoted column for raw SQL, ex: $"UPDATE {t} SET {t.Col(x => x.UseCount)} = {t.Col(x => x.UseCount)} + 1"
        /// Resolution is cached by member, the expression is only walked to find the member token.
        /// </summary>
        public DbColumnRef Col<TValue>(Expression<Func<T, TValue>> member) => ColOf(Map.Resolve(member), null);

        /// <summary>
        /// Quoted column by member name (nameof), no expression allocation, ex: t.Col(nameof(DbQuestion.UseCount))
        /// </summary>
        public DbColumnRef Col(String memberName)
        {
            ArgumentNullException.ThrowIfNull(memberName);
            var m = Map.Find(memberName) ?? throw new DbTranslationException(String.Concat("\"", memberName, "\" is not a mapped member of ", typeof(T).Name), null, memberName);
            return ColOf(m, null);
        }

        /// <summary>
        /// Qualified column for joins in raw SQL, ex: t.Col("q", x => x.Id) => q.`Id`
        /// </summary>
        public DbColumnRef Col<TValue>(String alias, Expression<Func<T, TValue>> member) => ColOf(Map.Resolve(member), alias);

        /// <summary>
        /// A binary member's value in the form its column stores it (header byte, compression, encryption), for raw SQL:
        /// a plain byte[] hole binds the bytes as they are, which a [DbBinary] / [DbBlob] / [DbProtect] column doesn't hold, ex:
        /// $"... WHERE {t.Col(x => x.Data)} = {t.Stored(x => x.Data, data)}" (null stays null).
        /// Only equality on uncompressed (or [DbProtect(Find = true)]) values matches: compressed and encrypted bytes differ between writes.
        /// </summary>
        public byte[] Stored<TValue>(Expression<Func<T, TValue>> member, TValue value)
        {
            var m = Map.Resolve(member);
            if (m.Converter is not DbValueConverter<TValue, byte[]> c)
                throw new ArgumentException(String.Concat(typeof(T).Name, ".", m.Name, " is not stored as binary data by the layer: bind its value as it is"), nameof(member));
            return value is null ? null : c.ToProvider(value);
        }

        DbColumnRef ColOf(DbMember m, String alias)
        {
            var c = Def.ByMember[m.Index];
            var q = c.Quoted ??= Dialect.Quote(c.Name);
            return new DbColumnRef(alias == null ? q : String.Concat(alias, ".", q), m);
        }

        /// <summary>
        /// "All columns" list for raw SQL (quoted, comma separated, optional alias prefix), ex: $"SELECT {t.ColumnList("a")}, ... FROM {t} a JOIN ..."
        /// </summary>
        public DbRaw ColumnList(String alias = null)
        {
            if (alias == null && TheColumnList != null && TheColumnListVersion == Version)
                return new DbRaw(TheColumnList);
            var d = Dialect;
            var w = new DbSqlWriter(d, 256);
            try
            {
                var cs = Def.Columns;
                for (var i = 0; i < cs.Count; ++i)
                {
                    if (i > 0)
                        w.Append(", ");
                    if (alias != null)
                    {
                        w.Append(alias);
                        w.Append('.');
                    }
                    d.QuoteIdentifier(ref w, cs[i].Name.AsSpan());
                }
                var s = w.ToText();
                if (alias == null)
                {
                    TheColumnListVersion = Version;
                    TheColumnList = s;
                }
                return new DbRaw(s);
            }
            finally
            {
                w.Dispose();
            }
        }

        String TheColumnList;
        int TheColumnListVersion;

        /// <summary>
        /// A view of this table through another type: an interface or base class of T, or another class with (a subset of) the same columns.
        ///
        /// Covers three patterns:
        /// - One code path for several row types using expressions over interfaces (ex: IDbTimeSlice, IDbTop):
        ///     table.As&lt;IDbTimeSlice&gt;() then s.DeleteAsync(view, x => x.TimeSlice &lt; del)
        /// - A second type over the same table, ex: DbUserAdminRow over the "Users" table (admin grid):
        ///     users.As&lt;DbUserAdminRow&gt;()
        /// - Generic code over base classes (ex: FileDatabase&lt;T&gt; where T : DbFileData).
        ///
        /// Rules: TView members map to table columns by column name, unknown members are an error at As() time (<see cref="DbDefinitionException"/>,
        /// not at query time).
        /// Selecting through an interface or abstract class view materializes the table's row type T (they can't be instantiated).
        /// A view never creates / alters the table (it is THE view mechanism: there is no separate view role), and the ensure of a view only
        /// checks that its mapped columns exist.
        /// </summary>
        public DbTable<TView> As<TView>()
        {
            // the views of this binding, made once (again after the table was adopted: the definition and the state are new)
            var views = Views;
            var def = Def;
            if (views != null)
                foreach (var v in views)
                    if (v.Table is DbTable<TView> t && ReferenceEquals(v.Def, def) && ReferenceEquals(t.State, State))
                        return t;
            var made = Db.BindView<T, TView>(this);
            if (!ReferenceEquals(made, this))
            {
                // at most a few types per table; a lost race only binds again
                var keep = views == null || views.Length >= MaxViews ? [] : Array.FindAll(views, x => ReferenceEquals(x.Def, def));
                Views = [.. keep, (made, def)];
            }
            return made;
        }

        (DbTable Table, DbTableDef Def)[] Views;

        const int MaxViews = 16;

        /// <summary>
        /// A second, uncached binding of the same table with different options (ex: without secondary indices for a bulk import).
        /// Bindings from Database.Table are cached by (T, schema, name): binding again with conflicting options throws
        /// <see cref="DbDefinitionException"/>, use With() for variants.
        /// </summary>
        public DbTable<T> With(Action<DbTableOptions> options) => Db.BindVariant(this, options);

        /// <summary>
        /// The same table with a different partition selection, ex: queries only touching the current month's partition.
        /// MySql: SELECT ... FROM t PARTITION (p202611), PostgreSql: SELECT ... FROM t_p202611 (partition names: 04_Partitioning.md).
        /// A name that doesn't exist fails the statement with <see cref="DbStatementException"/> (Kind PartitionMissing).
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no partitioning")]
        public DbTable<T> Partition(params String[] partitions)
        {
            ArgumentNullException.ThrowIfNull(partitions);
            var id = Db.InternPartitionSelection(partitions);
            if (id == PartitionSelectionId)
                return this;
            return new DbTable<T>(Db, DeclaredRef, DeclaredDef)
            {
                PartitionNames = id == 0 ? null : (String[])partitions.Clone(),
                PartitionSelectionId = id,
                State = State,
                ViewOf = ViewOf,
            };
        }

        /// <summary>
        /// The binding a view (As) was made from (null = not a view)
        /// </summary>
        internal DbTable ViewOf;

        /// <summary>
        /// Render a query without executing it (unit tests, debugging, building raw SQL from typed pieces).
        /// Before the table was adopted (ensure / first statement) the text uses the DECLARED types and the debug text says so
        /// ("-- declared types, not adopted"): parameter types can differ after adoption (ex: a Guid on a CHAR(36) column).
        /// Without a server (unit tests, before init) the provider's declared default capability profile renders it.
        /// The returned DbSql holds pooled parameter storage: dispose it (using var sql = ...), or read Text / ToDebugString() right away.
        /// It's on the table (not the session) because rendering needs no connection: unit tests can call it without a db.
        /// </summary>
        public DbSql ToSelectSql(Action<IDbSelect<T>> query) => DbShapeBuilder.ToSelectSql(this, query);

        // Sub queries: Sql.Exists(table, predicate) / Sql.Count(table, predicate) and the other correlated aggregates (Sql.cs). There is no
        // reusable uncorrelated sub query set.

        // The same for every write, so what WOULD run can always be shown (the names differ: the builder lambdas would be ambiguous)

        /// <summary>
        /// Render a set based update (<c>UpdateWhereAsync</c>) without executing it. Dispose the result (see <see cref="ToSelectSql"/>).
        /// </summary>
        public DbSql ToUpdateSql(Action<IDbUpdate<T>> update) => DbShapeBuilder.ToUpdateSql(this, update);
        /// <summary>
        /// Render the UPDATE of one row (<c>UpdateAsync(row, columns)</c>) without executing it.
        /// </summary>
        public DbSql ToUpdateSql<TCols>(T row, System.Linq.Expressions.Expression<Func<T, TCols>> columns) => DbShapeBuilder.ToUpdateRowSql(this, row, Map.ResolveSet(columns));
        /// <summary>
        /// Render a delete (<c>DeleteAsync(table, x => ...)</c>) without executing it.
        /// </summary>
        public DbSql ToDeleteSql(Action<IDbDelete<T>> delete) => DbShapeBuilder.ToDeleteSql(this, delete);
        /// <summary>
        /// Render the INSERT of one row without executing it.
        /// </summary>
        public DbSql ToInsertSql(T row) => DbShapeBuilder.ToRowWriteSql(this, row, DbWriteKind.Insert, null);
        /// <summary>
        /// Render the upsert of one row (provider specific conflict clause from [DbMerge] and the optional per call overrides) without executing it.
        /// </summary>
        public DbSql ToUpsertSql(T row, Action<IDbUpsert<T>> merge = null) => DbShapeBuilder.ToRowWriteSql(this, row, DbWriteKind.Upsert, merge);

        internal DbTable(Database db, DbTableRef r, DbTableDef def) : base(db, r, def)
        {
        }
    }


    /// <summary>
    /// A member bound to an actual column.
    /// </summary>
    public sealed class DbColumnBinding
    {
        /// <summary>
        /// The mapped member of the row type.
        /// </summary>
        public DbMember Member { get; init; }
        /// <summary>
        /// Declared in code (attributes + defaults)
        /// </summary>
        public DbColumnType Declared { get; init; }
        /// <summary>
        /// Actual column type (same as Declared before ensure, or for tables created by this process)
        /// </summary>
        public DbColumnType Actual { get; init; }
        /// <summary>
        /// Conversion between the member and the actual column (null = none needed)
        /// </summary>
        public IDbValueConverter Converter { get; init; }
        /// <summary>
        /// What the difference between declared and actual means for the code (Compatible / Lossy / Incompatible).
        /// </summary>
        public DbCompat Compat { get; init; }
        /// <summary>
        /// False if the column doesn't exist and the table allows missing columns: the member is skipped (reads keep the default, writes leave it out)
        /// </summary>
        public bool Exists { get; init; }

        /// <summary>
        /// The actual column name (a [DbRenamedFrom] member is bound to its old column), null when the column doesn't exist
        /// </summary>
        internal String Column { get; init; }

        /// <summary>
        /// The catalog column was NOT NULL when the table was adopted (false = nullable, not adopted, or no catalog). A hint for the compiled
        /// readers (no IsDBNull per value), never a guarantee: a column made nullable later is read through their NULL fallback.
        /// </summary>
        internal bool NotNull { get; init; }
    }


    /// <summary>
    /// What a table binding may do.
    /// </summary>
    public enum DbTableRole
    {
        /// <summary>
        /// Owned by code: created by EnsureAsync if missing, checked when it exists (altered only if the schema policy explicitly allows it)
        /// </summary>
        Table,
        /// <summary>
        /// Exists, is validated (missing columns are errors) but never created / altered (tables owned by another service).
        /// A second type over a table is not a role: use table.As&lt;TView&gt;().
        /// </summary>
        External,
        /// <summary>
        /// Read only table: writes throw <see cref="DbStatementException"/> (Kind ReadOnly) before anything is sent, never created / altered,
        /// and ensure throws <see cref="DbSchemaException"/> when the type
        /// doesn't match the table (missing column, Incompatible or Lossy type), the same rules as a read only Database (DbParams.ReadOnly)
        /// </summary>
        ReadOnly,
    }


    /// <summary>
    /// Per table options (override the attribute defaults of the row type).
    /// </summary>
    /// <remarks>
    /// Passed as the <c>options</c> lambda of <c>db.Table&lt;T&gt;(name, o => ...)</c> and <see cref="DbTable{T}.With"/>. Only valid inside that
    /// lambda (the result is folded into an interned definition; later changes to the instance have no effect). Not thread safe, not stored.
    /// </remarks>
    public sealed class DbTableOptions
    {
        /// <summary>
        /// What the binding may do (own the table, only validate it, or only read it). Default: <see cref="DbTableRole.Table"/>.
        /// </summary>
        public DbTableRole Role { get; set; } = DbTableRole.Table;

        /// <summary>
        /// Override the partitioning (null = from [DbPartition*] attribute, DbPartitioning.None = not partitioned)
        /// </summary>
        public DbPartitioning Partitioning { get; set; }

        /// <summary>
        /// Spread partitions over these folders (MySql DATA DIRECTORY) / tablespaces (PostgreSql), round robin.
        /// Per table, with a db level default (MySqlDbParams.Partitions / PostgreSqlDbParams.Tablespaces).
        /// </summary>
        public String[] PartitionLocations { get; set; }

        /// <summary>
        /// The table comment (applied when the table is created, reported when it differs on an existing table).
        /// </summary>
        public String Comment { get; set; }

        /// <summary>
        /// Members whose column doesn't exist in an existing table: false (default) = Incompatible error at ensure (DbSchemaException),
        /// true = those members are skipped for this table (reads leave them at default, writes leave them out), reported as Info.
        /// Lets one type map onto older / trimmed copies of a table without altering them.
        /// </summary>
        public bool AllowMissingColumns { get; set; }

        /// <summary>
        /// Schema policy override for this table (null = db policy)
        /// </summary>
        public DbSchemaPolicy Policy { get; set; }

        /// <summary>
        /// Add / override a provider specific table option, ex: Provider("MySql", "ROW_FORMAT", "COMPRESSED"), Provider("MySql", "COMPRESSION", "lz4").
        /// Declared, validated options (no imperative calls after create).
        /// Options for another provider than the active one are skipped and listed in the ensure report; with DbParams.RawSql = PerProviderOnly
        /// a table whose provider options don't cover the active provider is a startup error (decide explicitly: an empty Provider("PostgreSql")
        /// call states "nothing needed there").
        /// </summary>
        public DbTableOptions Provider(String provider, String option, String value)
        {
            ArgumentException.ThrowIfNullOrEmpty(provider);
            (ProviderOptions ??= new()).Add((provider, option, value));
            return this;
        }

        /// <summary>
        /// Add an index that only exists on this table (not on the type)
        /// </summary>
        public DbTableOptions Index(String name, bool unique, params String[] members)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            ArgumentNullException.ThrowIfNull(members);
            (Indices ??= new()).Add((name, unique, members));
            return this;
        }

        /// <summary>
        /// Remove a type level index from this table (ex: drop secondary indices on an archive table)
        /// </summary>
        public DbTableOptions NoIndex(String name)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            (NoIndices ??= new()).Add(name);
            return this;
        }

        internal List<(String Provider, String Option, String Value)> ProviderOptions;
        internal List<(String Name, bool Unique, String[] Members)> Indices;
        internal List<String> NoIndices;
    }


    /// <summary>
    /// A family of same-typed tables with computed names, created lazily.
    /// <code>
    /// var rooms = db.TableSet&lt;String, DbChatMessage&gt;(room => "Room_" + room);
    /// var t = await rooms.GetAsync("Lobby");                   // binds, ensures (once) and returns the table
    /// var all = await rooms.ListAsync();                       // existing tables from the catalog (pattern derived from the name function's literal prefix, or explicit)
    /// </code>
    /// The statement cache collapses statements of a set to one id ("Select:Chat.Room_*") so stats aggregate per family and the cache isn't flooded.
    /// </summary>
    /// <remarks>
    /// Lifetime: one per family for the life of the Database (it keeps the name function and the ensured tables). Thread safe: concurrent
    /// <c>GetAsync</c> calls for one key wait for the same ensure. Relation: the right tool when the table name is computed at runtime; a plain
    /// <c>db.Table&lt;T&gt;("name")</c> binding is never created implicitly, a set ensures the tables it hands out.
    /// </remarks>
    /// <typeparam name="TKey">The key the table name is computed from (a room name, a month ...)</typeparam>
    /// <typeparam name="T">The row type shared by every table of the set</typeparam>
    public sealed class DbTableSet<TKey, T>
    {
        /// <summary>
        /// Bind (no db access)
        /// </summary>
        public DbTable<T> this[TKey key] => Db.Table<T>(NameOf(key), Options, Schema);

        /// <summary>
        /// Bind and ensure (create / validate once per process, concurrent callers wait for the same task)
        /// </summary>
        public async ValueTask<DbTable<T>> GetAsync(TKey key, CancellationToken ct = default)
        {
            var name = NameOf(key);
            ArgumentException.ThrowIfNullOrEmpty(name, nameof(key));
            for (; ; )
            {
                var task = Ensured.GetOrAdd(name, static (n, s) => s.EnsureOneAsync(n), this);
                try
                {
                    return await task.WaitAsync(ct);
                }
                catch (Exception) when (task.IsFaulted || task.IsCanceled)
                {
                    // a failed ensure is not cached: the next call tries again
                    Ensured.TryRemove(new KeyValuePair<String, Task<DbTable<T>>>(name, task));
                    if (!task.IsCanceled)
                        throw;
                    ct.ThrowIfCancellationRequested();
                }
            }
        }

        /// <summary>
        /// Existing tables of this set (from the catalog)
        /// </summary>
        public async ValueTask<IReadOnlyList<DbTable<T>>> ListAsync(CancellationToken ct = default)
        {
            var prefix = Prefix();
            var all = await Db.CatalogImpl.ListTablesAsync(prefix: prefix, schema: Schema, ct: ct);
            var l = new List<DbTable<T>>(all.Count);
            foreach (var t in all)
                if (t.Kind == DbTableKind.Table || t.Kind == DbTableKind.PartitionedTable)
                    l.Add(Db.Table<T>(t.Name, Options, Schema));
            return l;
        }

        // Dropping a table of a set is not supported: DDL that destroys data stays an explicit raw statement.

#if DEBUG
        /// <summary>
        /// Debug only: the name prefix and the ensured tables
        /// </summary>
        public override String ToString() => String.Concat("Table set <", typeof(T).Name, "> ", Prefix(), "*, ", Ensured.Count.ToString(), " ensured");
#endif//DEBUG

        readonly Database Db;
        readonly Func<TKey, String> NameOf;
        readonly Action<DbTableOptions> Options;
        readonly String Schema;
        readonly ConcurrentDictionary<String, Task<DbTable<T>>> Ensured = new(StringComparer.Ordinal);

        internal DbTableSet(Database db, Func<TKey, String> nameOf, Action<DbTableOptions> options, String schema)
        {
            Db = db;
            NameOf = nameOf;
            Options = options;
            Schema = schema;
        }

        async Task<DbTable<T>> EnsureOneAsync(String name)
        {
            var t = Db.Table<T>(name, Options, Schema);
            await Db.EnsureAsync(t);
            return t;
        }

        /// <summary>
        /// The literal prefix of the name function: the common prefix of the name of the default key and the names handed out so far
        /// </summary>
        String Prefix()
        {
            String p = null;
            try
            {
                p = NameOf(default);
            }
            catch (Exception)
            {
            }
            foreach (var n in Ensured.Keys)
                p = p == null ? n : Common(p, n);
            return p ?? "";
        }

        static String Common(String a, String b)
        {
            var n = Math.Min(a.Length, b.Length);
            var i = 0;
            while (i < n && Char.ToLowerInvariant(a[i]) == Char.ToLowerInvariant(b[i]))
                ++i;
            return a.Substring(0, i);
        }
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// Value identity of a table binding
    /// </summary>
    public readonly record struct DbTableKey(System.Type RowType, String Schema, String Name, int PartitionSelection, int DefinitionId);
}

