using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace SysWeaver.Db
{
    // The binding part of the Database: start without execution, table bindings, definition interning, partition selections,
    // adoption states and the statement cache. The execution part (init, sessions, transactions) lives in the other parts of the class.
    public sealed partial class Database
    {
        internal DbProvider TheProvider;
        internal DbParams TheParams;
        DbDialect TheDialect;
        String TheSchema;
        String TheLogPrefix;
        internal IMessageHost Msg;

        /// <summary>
        /// The statement cache of this Database (typed statements, compiled queries and raw SQL)
        /// </summary>
        internal DbStatementCache Statements;

        readonly ConcurrentDictionary<String, DbTable> Bindings = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<Type, DbTable> Defaults = new();
        readonly ConcurrentDictionary<String, DbTableDef> Defs = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<String, DbTableState> States = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<String, String> Spellings = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<String, int> Selections = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<int, String[]> SelectionNames = new();
        int NextDefId;
        int NextSelectionId;
        int NextSlot;

        /// <summary>
        /// A new statement slot id (unique per Database, 1 based: 0 = not cached)
        /// </summary>
        internal int AllocSlot() => Interlocked.Increment(ref NextSlot);

        int RawSlots;

        /// <summary>
        /// The most raw SQL texts that get a statement slot (a cached command per session). Typed statements are keyed by their shape (a finite
        /// set), raw SQL by its text: code that embeds values in the text (literals, DbRaw) makes a new text per value, and every slot grows the
        /// command arrays of every pooled session for the Database's lifetime (slots are never reused, the statement cache evicts the statement
        /// but not its slot). Beyond this, a new raw text runs with slot 0: a command per execution, nothing kept.
        /// </summary>
        internal const int MaxRawSlots = 4096;

        /// <summary>
        /// A slot for a new raw SQL statement, 0 (not cached) once <see cref="MaxRawSlots"/> raw texts got one
        /// </summary>
        internal int AllocRawSlot()
        {
            var n = Interlocked.Increment(ref RawSlots);
            if (n <= MaxRawSlots)
                return AllocSlot();
            if (n == MaxRawSlots + 1)
                Msg?.AddMessage(String.Concat(TheLogPrefix, MaxRawSlots.ToString(), " distinct raw SQL texts: new ones are no longer cached per session (values embedded in the SQL text? use interpolation holes: they are parameters)"), MessageLevels.Info);
            return 0;
        }

        /// <summary>
        /// Number of statements chosen for server side prepare (capped by DbProvider.PrepareLimit for the Database's lifetime)
        /// </summary>
        internal int PreparedStatements;

        /// <summary>
        /// The statement tag mode (DbParams.TagStatements)
        /// </summary>
        internal DbTagMode TagMode => TheParams?.TagStatements ?? DbTagMode.None;

        /// <summary>
        /// Values are shown in debug text (DbParams.LogValues)
        /// </summary>
        internal bool LogValues => TheParams?.LogValues ?? false;

        static Database StartCore(DbProvider provider, DbParams p, IMessageHost msg)
        {
            ArgumentNullException.ThrowIfNull(provider);
            p ??= new DbParams { Provider = provider.Name };
            if (String.IsNullOrEmpty(p.Provider) && !p.IsFrozen)
                p.Provider = provider.Name;
            p = p.Freeze();
            var db = new Database();
            db.TheProvider = provider;
            db.TheParams = p;
            db.Msg = msg;
            db.TheSchema = String.IsNullOrEmpty(p.Schema) ? p.Database : p.Schema;
            db.TheDialect = provider.Dialect ?? provider.CreateDialect(provider.DefaultCapabilities, p);
            db.Statements = new DbStatementCache(4096);
            db.TheLogPrefix = String.Concat("[", provider.Name, "@", p.Server ?? "local", p.Port > 0 ? ":" + p.Port.ToString() : "", "/", db.TheSchema, "] ");
            db.StartExecution();
            RunningDbs.Add(db, null);
            return db;
        }

        /// <summary>
        /// Starts the execution side (init in the background); implemented by the execution part of the Database
        /// </summary>
        partial void StartExecution();

        DbNaming Naming => TheParams?.Naming ?? DbNaming.AsIs;

#if DEBUG
        /// <summary>
        /// Debug only: provider, server, schema, dialect, bound tables and the statement cache
        /// </summary>
        public override String ToString() => String.Concat(TheLogPrefix, Dialect?.GetType().Name, " #", Dialect?.Id.ToString(), ", ", Bindings.Count.ToString(), " tables, ", Statements?.ToString());
#endif//DEBUG

        String Fold(String s)
        {
            if (s == null)
                return "";
            var c = Dialect.IdentifierComparer;
            return ReferenceEquals(c, StringComparer.Ordinal) ? s : s.ToLowerInvariant();
        }

        String RefKey(String schema, String name) => String.Concat(Fold(schema), "\u0001", Fold(name));

        /// <summary>
        /// The adoption state of a physical table (one per folded (schema, name))
        /// </summary>
        internal DbTableState StateOf(DbTableRef r) => States.GetOrAdd(RefKey(r.Schema, r.Name), static (_, x) => new DbTableState(x), r);

        /// <summary>
        /// Intern a definition: equal definitions share one instance and id
        /// </summary>
        internal DbTableDef Intern(DbTableDef def)
        {
            if (Defs.TryGetValue(def.Key, out var e))
                return e;
            def.Id = Interlocked.Increment(ref NextDefId);
            def.Time = TheParams?.Time ?? TimeProvider.System;
            return Defs.GetOrAdd(def.Key, def);
        }

        /// <summary>
        /// Intern a partition selection (0 = none)
        /// </summary>
        internal int InternPartitionSelection(String[] names)
        {
            if (names == null || names.Length == 0)
                return 0;
            foreach (var n in names)
            {
                if (String.IsNullOrEmpty(n))
                    throw new DbDefinitionException("A partition name is empty", null);
                Dialect.ValidateIdentifier(n, "partition");
            }
            var key = String.Join("\u0001", names);
            if (Selections.TryGetValue(key, out var id))
                return id;
            id = Selections.GetOrAdd(key, _ => Interlocked.Increment(ref NextSelectionId));
            SelectionNames.TryAdd(id, (String[])names.Clone());
            return id;
        }

        /// <summary>
        /// The names of an interned partition selection (null = none)
        /// </summary>
        internal String[] PartitionNamesOf(int id) => id == 0 ? null : SelectionNames.TryGetValue(id, out var n) ? n : null;

        void CheckSpelling(String schema, String name)
        {
            var folded = String.Concat((schema ?? "").ToLowerInvariant(), "\u0001", name.ToLowerInvariant());
            var spelled = String.Concat(schema, "\u0001", name);
            var first = Spellings.GetOrAdd(folded, spelled);
            if (!String.Equals(first, spelled, StringComparison.Ordinal))
                throw new DbDefinitionException(String.Concat("Table ", schema, ".", name, " differs only by case from the bound table ", first.Replace('\u0001', '.'),
                    ": they are one table on a case insensitive server and two on another"), null);
        }

        DbTable<T> NewBinding<T>(String name, Action<DbTableOptions> options, String schema, out DbTableDef def)
        {
            var map = DbTypeMap<T>.Instance;
            map.ThrowIfInvalid();
            var d = Dialect;
            try
            {
                d.ValidateIdentifier(name, "table");
                if (!String.IsNullOrEmpty(schema))
                    d.ValidateIdentifier(schema, "schema");
            }
            catch (DbDefinitionException ex) when (ex.Type == null)
            {
                // name the row type the binding was made for
                throw new DbDefinitionException(ex.Message, typeof(T));
            }
            DbTableOptions o = null;
            if (options != null)
            {
                o = new DbTableOptions();
                options(o);
            }
            var r = DbTableRef.Create(d, schema, name);
            def = DbTableDefBuilder.Build(map, r, o, d, TheProvider.Name, Naming, TheParams?.SensitiveColumns, TheProvider.Family);
            def = Intern(def);
            var t = new DbTable<T>(this, def.Ref, def)
            {
                State = StateOf(def.Ref),
                DefaultOptions = options == null,
            };
            return t;
        }

        DbTable<T> BindTable<T>(String name, Action<DbTableOptions> options, String schema, bool isDefault)
        {
            if (String.IsNullOrEmpty(name))
                throw new DbDefinitionException(String.Concat("A table of ", typeof(T).Name, " needs a name (null / empty: use Table<", typeof(T).Name, ">() for the default table)"), typeof(T));
            schema ??= TheSchema;
            var key = String.Concat(typeof(T).TypeHandle.Value.ToString(), "\u0002", RefKey(schema, name));
            if (Bindings.TryGetValue(key, out var e))
            {
                if (options == null && e.DefaultOptions)
                    return (DbTable<T>)e;
                NewBinding<T>(name, options, schema, out var nd);
                // the DECLARED definitions are compared: Def is the adopted one once the table was used (actual types), never the interned declared one
                if (ReferenceEquals(nd, e.DeclaredDef))
                    return (DbTable<T>)e;
                throw new DbDefinitionException(String.Concat("Table ", e.Ref.Quoted, " of ", typeof(T).Name, " was bound before with a different definition (use table.With(...) for a variant)"), typeof(T));
            }
            CheckSpelling(schema, name);
            var t = NewBinding<T>(name, options, schema, out _);
            var added = (DbTable<T>)Bindings.GetOrAdd(key, t);
            if (!ReferenceEquals(added, t) && !ReferenceEquals(added.DeclaredDef, t.DeclaredDef))
                throw new DbDefinitionException(String.Concat("Table ", t.Ref.Quoted, " of ", typeof(T).Name, " was bound concurrently with a different definition"), typeof(T));
            return added;
        }

        DbTable<T> DefaultTable<T>()
        {
            if (Defaults.TryGetValue(typeof(T), out var t))
                return (DbTable<T>)t;
            var map = DbTypeMap<T>.Instance;
            map.ThrowIfInvalid();
            DbTableAttribute ta = null;
            foreach (var a in map.TableAttributes)
                if (a is DbTableAttribute x)
                    ta = x;
            var name = ta?.Name ?? Dialect.ApplyNaming(typeof(T).Name, Naming);
            var r = BindTable<T>(name, null, String.IsNullOrEmpty(ta?.Schema) ? null : ta.Schema, true);
            return (DbTable<T>)Defaults.GetOrAdd(typeof(T), r);
        }

        IReadOnlyCollection<DbTable> BoundList()
        {
            var l = new List<DbTable>(Bindings.Count);
            foreach (var kv in Bindings)
                l.Add(kv.Value);
            return l;
        }

        /// <summary>
        /// An uncached variant of a binding with other options (DbTable.With)
        /// </summary>
        internal DbTable<T> BindVariant<T>(DbTable<T> t, Action<DbTableOptions> options)
        {
            var n = NewBinding<T>(t.Name, options, t.Schema, out _);
            n.DefaultOptions = false;
            if (t.PartitionSelectionId != 0)
            {
                n.PartitionNames = t.PartitionNames;
                n.PartitionSelectionId = t.PartitionSelectionId;
            }
            return n;
        }

        static String StoredAs(DbMember m) => m.DbType.Kind == DbTypeKind.Json ? "json" : m.Converter is IDbCodec c ? c.Format : "the value";

        /// <summary>
        /// A view of a binding through another type (DbTable.As): the view members must be columns of the table
        /// </summary>
        internal DbTable<TView> BindView<T, TView>(DbTable<T> t)
        {
            if (typeof(TView) == typeof(T))
                return (DbTable<TView>)(Object)t;
            var vm = DbTypeMap<TView>.Instance;
            vm.ThrowIfInvalid();
            var bd = t.Def;
            var cols = new List<DbColumnDef>(vm.Members.Count);
            var byMember = new DbColumnDef[vm.Members.Count];
            foreach (var m in vm.Members)
            {
                var c = bd.Find(m.Column) ?? (m.Column != m.Name ? null : bd.Find(m.Name));
                if (c == null)
                    throw new DbDefinitionException(String.Concat("View ", typeof(TView).Name, " of table ", t.Ref.Quoted, ": member ", m.Name, " has no column \"", m.Column, "\" in ", typeof(T).Name), typeof(TView), m.Name);
                if (StoredAs(m) != StoredAs(c.Member))
                    throw new DbDefinitionException(String.Concat("View ", typeof(TView).Name, " of table ", t.Ref.Quoted, ": member ", m.Name, " is stored as ", StoredAs(m), " by the view and as ", StoredAs(c.Member), " by ", typeof(T).Name), typeof(TView), m.Name);
                var vc = new DbColumnDef
                {
                    Name = c.Name, Member = m, Type = c.Type, Nullable = c.Nullable, Identity = c.Identity, Default = c.Default, Computed = c.Computed, ComputedStored = c.ComputedStored,
                    Merge = c.Merge, MergeCompare = c.MergeCompare, Comment = c.Comment,
                    DefaultKind = c.DefaultKind, MergeIgnoreDefault = c.MergeIgnoreDefault, Sensitive = c.Sensitive, Ordinal = cols.Count,
                    ClrDefault = m.UnderlyingType.IsValueType ? Activator.CreateInstance(m.UnderlyingType) : null,
                }.Storage(c.Roundtrip);
                cols.Add(vc);
                byMember[m.Index] = vc;
            }
            foreach (var c in cols)
            {
                var bc = bd.Find(c.Name)?.MergeCompareColumn;
                if (bc != null)
                    foreach (var x in cols)
                        if (x.Name == bc.Name)
                            c.MergeCompareColumn = x;
            }
            var pk = new List<DbColumnDef>();
            foreach (var p in bd.PrimaryKey)
                foreach (var c in cols)
                    if (c.Name == p.Name)
                        pk.Add(c);
            DbColumnDef identity = null, version = null;
            foreach (var c in cols)
            {
                if (c.Identity)
                    identity = c;
                if (c.Member.IsVersion)
                    version = c;
            }
            var def = new DbTableDef
            {
                Ref = bd.Ref,
                Role = bd.Role,
                RowType = typeof(TView),
                Columns = cols,
                PrimaryKey = pk,
                // full text searches through the view use the indexes of the table
                Indices = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(bd.Indices, x => x.FullText)),
                Partitioning = bd.Partitioning,
                PartitionLocations = bd.PartitionLocations,
                Options = bd.Options,
                Comment = bd.Comment,
                Map = vm,
                ByMember = byMember,
                Identity = identity,
                Version = version,
                Dialect = bd.Dialect,
                AllowMissingColumns = bd.AllowMissingColumns,
                Policy = bd.Policy,
                Key = String.Concat("view|", typeof(TView).AssemblyQualifiedName, "|", bd.Key),
            };
            def = Intern(def);
            return new DbTable<TView>(this, bd.Ref, def)
            {
                State = t.State,
                PartitionNames = t.PartitionNames,
                PartitionSelectionId = t.PartitionSelectionId,
                ViewOf = t,
            };
        }
    }
}
