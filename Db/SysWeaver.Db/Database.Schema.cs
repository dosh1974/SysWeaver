using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Db.Testing;

namespace SysWeaver.Db
{
    // The schema part of the Database: catalog based ensure / validation / adoption (03_Schema.md). One catalog read (DbSchemaReader, one batch
    // per schema) for all tables of a call, then per table: create what's missing (policy), compare the existing table with the definition
    // (DbSchemaReport issues with their fix SQL, applied only as far as the policy allows), and adopt it (actual column bindings, the adopted
    // definition statements are rendered from, DbTableState.Version bumped).
    public sealed partial class Database
    {
        /// <summary>
        /// The implicit adoption of a table that is not auto created (never a schema change; only the binary header conversion of existing values)
        /// </summary>
        static readonly DbSchemaPolicy AdoptOnly = new DbSchemaPolicy { CreateSchema = false, CreateTables = false };

        /// <summary>
        /// The implicit adoption when the db policy has ThrowOnError off (everything is reported, nothing throws)
        /// </summary>
        static readonly DbSchemaPolicy AdoptOnlyNoThrow = new DbSchemaPolicy { CreateSchema = false, CreateTables = false, ThrowOnError = false };

        /// <summary>
        /// AdoptOnly / AdoptOnlyNoThrow when the db policy has ConvertBinaryHeaders off
        /// </summary>
        static readonly DbSchemaPolicy AdoptOnlyNoConvert = new DbSchemaPolicy { CreateSchema = false, CreateTables = false, ConvertBinaryHeaders = false };
        static readonly DbSchemaPolicy AdoptOnlyNoThrowNoConvert = new DbSchemaPolicy { CreateSchema = false, CreateTables = false, ThrowOnError = false, ConvertBinaryHeaders = false };

        static DbSchemaPolicy AdoptPolicy(DbSchemaPolicy db) => db.ThrowOnError
            ? (db.ConvertBinaryHeaders ? AdoptOnly : AdoptOnlyNoConvert)
            : (db.ConvertBinaryHeaders ? AdoptOnlyNoThrow : AdoptOnlyNoThrowNoConvert);

        bool IsDefaultTable(DbTable t) => Defaults.TryGetValue(t.RowType, out var d) && ReferenceEquals(d, t);

        static bool HasTableAttribute(DbTable t)
        {
            foreach (var a in DbTypeMap.Get(t.RowType).TableAttributes)
                if (a is DbTableAttribute)
                    return true;
            return false;
        }

        static DbTable PhysicalOf(DbTable t) => (t as IDbViewSource)?.ViewSource ?? t;

        enum EnsureMode
        {
            /// <summary>
            /// EnsureAsync: create / alter as the policy allows, cached per (definition, policy)
            /// </summary>
            Ensure,
            /// <summary>
            /// ValidateAsync: never changes anything, never throws, always reads the catalog
            /// </summary>
            Validate,
            /// <summary>
            /// The adoption before the first statement: a missing table that isn't created is TableNotEnsured
            /// </summary>
            Implicit,
        }

        /// <summary>
        /// Adopt a table before its first statement (once per physical table): the default table of a [DbTable] type is ensured with the
        /// db policy when AutoEnsure is on, every other table is adopted from the catalog (never changed); a missing table that isn't auto
        /// created is a DbUsageException (TableNotEnsured). A failed adoption is cached and thrown again until its back off expired.
        /// </summary>
        internal async ValueTask AdoptAsync(DbTable t, CancellationToken ct)
        {
            var state = t.State;
            using (await state.Lock.Lock())
            {
                if (state.Adopted)
                    return;
                var f = state.Failure;
                if (f != null && Now().Ticks < state.RetryAt)
                    ExceptionDispatchInfo.Throw(f);
                var physical = PhysicalOf(t);
                if (TheProvider is DbFakeProvider)
                {
                    state.Adopt(null, physical.DeclaredBindings(), null);
                    return;
                }
                var auto = TheParams.AutoEnsure && !TheParams.ReadOnly && physical.Role == DbTableRole.Table && IsDefaultTable(physical) && HasTableAttribute(physical);
                try
                {
                    await EnsureTablesAsync([physical], auto ? null : AdoptPolicy(PolicyOf(physical, null)), auto ? EnsureMode.Ensure : EnsureMode.Implicit, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    state.Failed(ex, Now());
                    throw;
                }
            }
        }

        async ValueTask<DbSchemaReport> EnsureCoreAsync(DbSchemaPolicy policy, IEnumerable<DbTable> tables, bool validateOnly, CancellationToken ct)
        {
            ThrowIfDisposed();
            ArgumentNullException.ThrowIfNull(tables);
            var r = TheReady;
            if (!r.IsCompletedSuccessfully)
                await r;
            var list = new List<DbTable>();
            foreach (var t in tables)
            {
                ArgumentNullException.ThrowIfNull(t, nameof(tables));
                list.Add(t);
            }
            // one ensure / adoption per physical table at a time: lock the states in a fixed order (no deadlock between concurrent calls)
            var states = new List<DbTableState>();
            foreach (var t in list)
                if (t.State != null && !states.Contains(t.State))
                    states.Add(t.State);
            states.Sort(static (a, b) => String.CompareOrdinal(a.Ref.Quoted, b.Ref.Quoted));
            var locks = new List<IDisposable>(states.Count);
            try
            {
                foreach (var s in states)
                    locks.Add(await s.Lock.Lock());
                var mode = validateOnly ? EnsureMode.Validate : EnsureMode.Ensure;
                var report = await EnsureTablesAsync(list, validateOnly ? DbSchemaPolicy.ReportOnly : policy, mode, ct);
                // the code owned routines after the tables (a function can read a table)
                return await EnsureRoutinesAsync(report, validateOnly ? DbSchemaPolicy.ReportOnly : policy ?? TheParams.SchemaPolicy ?? DbSchemaPolicy.Default, mode, ct);
            }
            finally
            {
                for (var i = locks.Count - 1; i >= 0; --i)
                    locks[i]?.Dispose();
            }
        }

        #region Routines

        /// <summary>
        /// One routine ensure at a time (two concurrent ensures would both create a missing routine)
        /// </summary>
        readonly SemaphoreSlim RoutineLock = new(1, 1);

        /// <summary>
        /// The routine issues of a finished ensure per (routine set, policy): a later EnsureAsync with the same routines reads nothing
        /// </summary>
        readonly System.Collections.Concurrent.ConcurrentDictionary<(UInt64 Routines, DbSchemaPolicy Policy), DbSchemaIssue[]> RoutinesEnsured = new();

        /// <summary>
        /// The marker kept with a routine on the server (MySql / PostgreSql: its comment, SQL Server: the extended property swdb_hash): a hash of
        /// the definition with whitespace runs collapsed, so a reformatted definition is the same routine
        /// </summary>
        static String RoutineMarker(String sql)
        {
            var sb = new System.Text.StringBuilder(sql.Length);
            var space = false;
            foreach (var ch in sql.AsSpan().Trim())
            {
                if (Char.IsWhiteSpace(ch))
                {
                    space = true;
                    continue;
                }
                if (space)
                    sb.Append(' ');
                space = false;
                sb.Append(ch);
            }
            return String.Concat("swdb:", DbHash.Text(sb.ToString()).ToString("X16", System.Globalization.CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Ensure the code owned routines (<see cref="Routines"/>): a missing routine is created (DbSchemaPolicy.CreateTables), a routine whose
        /// definition changed is dropped and created again only with DbSchemaPolicy.Routines, else reported. Nothing is sent for routines that
        /// are current. The issues are added to the report of the tables; an error throws DbSchemaException like a table error (ThrowOnError).
        /// </summary>
        async ValueTask<DbSchemaReport> EnsureRoutinesAsync(DbSchemaReport tables, DbSchemaPolicy policy, EnsureMode mode, CancellationToken ct)
        {
            // the list is created on first use, seeded from DbParams.Routines: read through the property
            var routines = TheRoutines ?? (TheParams.Routines.Count > 0 ? RoutinesImpl : null);
            if (routines == null || routines.Count == 0 || TheProvider is DbFakeProvider)
                return tables;
            var start = Time.GetTimestamp();
            var provider = TheProvider.Name;
            var defs = new List<(String Name, String Sql, String Marker)>(routines.Count);
            UInt64 key = 0;
            foreach (var r in routines.ToArray())
            {
                if (r == null || String.IsNullOrEmpty(r.Name))
                    throw new DbDefinitionException("A routine of Database.Routines has no name", null);
                String sql = null;
                var score = 0;
                if (r.Definitions != null)
                    foreach (var kv in r.Definitions)
                    {
                        var m = TheProvider.Matches(kv.Key);
                        if (m > score)
                        {
                            sql = kv.Value;
                            score = m;
                        }
                    }
                if (String.IsNullOrWhiteSpace(sql))
                    throw new DbUsageException(String.Concat("Routine ", r.Name, " has no definition for provider ", provider), DbUsageRule.MissingProviderVariant);
                var marker = RoutineMarker(sql);
                defs.Add((r.Name, sql, marker));
                key = DbHash.Mix(DbHash.Mix(key, DbHash.Text(r.Name)), DbHash.Text(marker));
            }
            if (!Dialect.Caps.Routines)
                throw new DbDefinitionException(String.Concat(provider, " has no stored routines: Database.Routines can't be ensured"), null);
            var cacheable = mode == EnsureMode.Ensure && !policy.DryRun;
            if (cacheable && RoutinesEnsured.TryGetValue((key, policy), out var cached))
                return Merge(tables, cached, start);
            await RoutineLock.WaitAsync(ct);
            try
            {
                if (cacheable && RoutinesEnsured.TryGetValue((key, policy), out cached))
                    return Merge(tables, cached, start);
                var ro = TheParams.ReadOnly;
                var canCreate = !ro && policy.CreateTables && !policy.DryRun && mode == EnsureMode.Ensure;
                var canReplace = canCreate && policy.Routines;
                var why = mode == EnsureMode.Validate ? "validate only" : ro ? "read only" : policy.DryRun ? "dry run" : "policy";
                var issues = new List<DbSchemaIssue>();
                await using var s = await OpenAsync(ct);
                foreach (var d in defs)
                {
                    var found = await LookupRoutineAsync(s, d.Name, ct);
                    if (found == null)
                    {
                        if (!canCreate)
                        {
                            var dry = policy.DryRun && policy.CreateTables && mode == EnsureMode.Ensure && !ro;
                            issues.Add(new DbSchemaIssue
                            {
                                Kind = DbIssueKind.RoutineMissing, Compat = DbCompat.Incompatible, Severity = dry ? DbIssueSeverity.Info : DbIssueSeverity.Error, Object = d.Name,
                                FixSql = d.Sql, Note = dry ? "dry run: would be created" : why,
                            });
                            continue;
                        }
                        var err = await CreateRoutineAsync(s, d.Name, d.Sql, d.Marker, policy, ct);
                        issues.Add(new DbSchemaIssue
                        {
                            Kind = DbIssueKind.RoutineMissing, Compat = err == null ? DbCompat.Compatible : DbCompat.Incompatible, Severity = err == null ? DbIssueSeverity.Info : DbIssueSeverity.Error,
                            Object = d.Name, FixSql = d.Sql, Applied = err == null, Note = err ?? "created",
                        });
                        continue;
                    }
                    var (schema, kind, mark) = found.Value;
                    if (mark == d.Marker)
                        continue;
                    var drop = Dialect.RoutineDrop(schema, d.Name, kind);
                    var fix = String.Concat(drop, ";\r\n", d.Sql);
                    var changed = mark == null ? "not created by EnsureAsync (no marker): the definition can differ" : "the definition changed";
                    if (!canReplace)
                    {
                        issues.Add(new DbSchemaIssue
                        {
                            Kind = DbIssueKind.RoutineChanged, Compat = DbCompat.Lossy, Severity = DbIssueSeverity.Warning, Object = d.Name, Expected = d.Marker, Actual = mark,
                            FixSql = fix, Note = String.Concat(changed, " (", canCreate ? "DbSchemaPolicy.Routines is off" : why, ")"),
                        });
                        continue;
                    }
                    var e = await RoutineDdlAsync(s, drop, policy, ct) ?? await CreateRoutineAsync(s, d.Name, d.Sql, d.Marker, policy, ct);
                    issues.Add(new DbSchemaIssue
                    {
                        Kind = DbIssueKind.RoutineChanged, Compat = e == null ? DbCompat.Compatible : DbCompat.Incompatible, Severity = e == null ? DbIssueSeverity.Info : DbIssueSeverity.Error,
                        Object = d.Name, Expected = d.Marker, Actual = mark, FixSql = fix, Applied = e == null, Note = e ?? String.Concat(changed, ": created again"),
                    });
                }
                var array = issues.ToArray();
                var result = Merge(tables, array, start);
                var failed = false;
                foreach (var i in array)
                    failed |= i.Severity == DbIssueSeverity.Error;
                if (failed && mode == EnsureMode.Ensure && !policy.DryRun && (ro || policy.ThrowOnError))
                {
                    var sb = new System.Text.StringBuilder("Routines can't be used:");
                    foreach (var i in array)
                        if (i.Severity == DbIssueSeverity.Error)
                            sb.Append(' ').Append(i.Kind.ToString()).Append(' ').Append(i.Object).Append(": ").Append(i.Note).Append(';');
                    var msg = sb.ToString();
                    Msg?.AddMessage(String.Concat(TheLogPrefix, msg), MessageLevels.Error);
                    throw new DbSchemaException(msg, result);
                }
                if (cacheable && !failed)
                {
                    var remaining = new List<DbSchemaIssue>();
                    foreach (var i in array)
                        if (!i.Applied)
                            remaining.Add(i);
                    RoutinesEnsured[(key, policy)] = remaining.ToArray();
                }
                return result;
            }
            finally
            {
                RoutineLock.Release();
            }
        }

        DbSchemaReport Merge(DbSchemaReport tables, IReadOnlyList<DbSchemaIssue> routines, long start)
        {
            if (routines.Count == 0)
                return tables;
            var all = new List<DbSchemaIssue>(tables.Issues.Count + routines.Count);
            all.AddRange(tables.Issues);
            all.AddRange(routines);
            return new DbSchemaReport { Issues = all, Created = tables.Created, Elapsed = tables.Elapsed + Time.GetElapsedTime(start) };
        }

        /// <summary>
        /// The routine as the server has it: (schema, "FUNCTION" / "PROCEDURE", marker), null = missing
        /// </summary>
        async ValueTask<(String Schema, String Kind, String Marker)?> LookupRoutineAsync(DbSession s, String name, CancellationToken ct)
        {
            var rows = await s.QueryAsync<(String, String, String)>($"{new DbRaw(Dialect.RoutineLookup(TheSchema, name))}", ct);
            if (rows.Count == 0)
                return null;
            var (schema, kind, marker) = rows[0];
            return (schema, kind.ToUpperInvariant(), String.IsNullOrEmpty(marker) ? null : marker);
        }

        /// <summary>
        /// Create a routine and mark it, null = done, else the error text
        /// </summary>
        async ValueTask<String> CreateRoutineAsync(DbSession s, String name, String sql, String marker, DbSchemaPolicy policy, CancellationToken ct)
        {
            var err = await RoutineDdlAsync(s, sql, policy, ct);
            if (err != null)
                return err;
            var found = await LookupRoutineAsync(s, name, ct);
            if (found == null)
                return String.Concat("the definition ran, but no routine named ", name, " exists in the schema (a different name in the CREATE statement?)");
            var (schema, kind, _) = found.Value;
            err = await RoutineDdlAsync(s, Dialect.RoutineMark(schema, name, kind, marker), policy, ct);
            if (err == null)
                Msg?.AddMessage(String.Concat(TheLogPrefix, "Created routine ", name), MessageLevels.Info);
            return err;
        }

        /// <summary>
        /// One DDL statement of the routine ensure (DdlTimeoutSeconds), null = done, else the error text with the server message
        /// </summary>
        async ValueTask<String> RoutineDdlAsync(DbSession s, String sql, DbSchemaPolicy policy, CancellationToken ct)
        {
            var timeout = s.TimeoutSeconds;
            s.TimeoutSeconds = policy.DdlTimeoutSeconds;
            try
            {
                await s.ControlAsync(DbEventKind.Ddl, TextStatement(sql, DbStatementKind.Ddl, null), null, null, 0, ct);
                return null;
            }
            catch (DbStatementException ex)
            {
                Msg?.AddMessage(String.Concat(TheLogPrefix, "Routine DDL failed: ", sql), ex, MessageLevels.Warning);
                return String.Concat("failed: ", ex.InnerException?.Message ?? ex.Message);
            }
            finally
            {
                s.TimeoutSeconds = timeout;
            }
        }

        #endregion//Routines

        IEnumerable<DbTable> DefaultTablesOf(IEnumerable<Type> rowTypes)
        {
            ArgumentNullException.ThrowIfNull(rowTypes);
            var m = typeof(Database).GetMethod(nameof(Table), 1, Type.EmptyTypes);
            var l = new List<DbTable>();
            foreach (var t in rowTypes)
            {
                try
                {
                    l.Add((DbTable)m.MakeGenericMethod(t).Invoke(this, null));
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                }
            }
            return l;
        }

        async ValueTask<DbTable<T>> EnsureTableCoreAsync<T>(String name, DbSchemaPolicy policy, CancellationToken ct)
        {
            var t = name == null ? Table<T>() : Table<T>(name);
            await EnsureCoreAsync(policy, [t], false, ct);
            return t;
        }

        #region Ensure

        /// <summary>
        /// The ensure of one table of a call
        /// </summary>
        sealed class EnsureWork
        {
            public DbTable Table;
            /// <summary>
            /// The table itself, or the table a view was made from
            /// </summary>
            public DbTable Physical;
            public bool IsView;
            public DbSchemaPolicy Policy;
            /// <summary>
            /// Read only database / table: nothing is created or changed, Lossy types and missing columns / tables are errors that always throw
            /// </summary>
            public bool Strict;
            public bool CanCreate;
            public bool CanAlter;
            public bool Throws;
            public String Schema;
            public DbTableInfo Info;
            /// <summary>
            /// The actual table when it is a [DbRenamedFrom] old name (null = the bound name)
            /// </summary>
            public DbTableRef ActualRef;
            public readonly List<DbSchemaIssue> Issues = new();
            /// <summary>
            /// DDL ran on this table (the catalog is read again before the adoption)
            /// </summary>
            public bool Changed;
            /// <summary>
            /// The remaining issues came from the ensure cache (nothing read)
            /// </summary>
            public bool Cached;
            /// <summary>
            /// A rename of the table to its bound name was applied
            /// </summary>
            public bool TableRenamed;

            public bool HasErrors
            {
                get
                {
                    foreach (var i in Issues)
                        if (i.Severity == DbIssueSeverity.Error)
                            return true;
                    return false;
                }
            }

#if DEBUG
            /// <summary>
            /// Debug only: table, policy flags and issue count
            /// </summary>
            public override String ToString() => String.Concat(Table?.Ref?.Quoted, IsView ? " (view)" : "", Strict ? " strict" : "", CanCreate ? " create" : "", CanAlter ? " alter" : "", " ", Issues.Count.ToString(), " issues");
#endif//DEBUG
        }

        String SchemaOf(DbTable t) => String.IsNullOrEmpty(t.DeclaredRef.Schema) ? TheSchema : t.DeclaredRef.Schema;

        static String[] OldTableNames(Type rowType)
        {
            var a = Attribute.GetCustomAttributes(rowType, typeof(DbRenamedFromAttribute), true);
            if (a.Length == 0)
                return Array.Empty<String>();
            var l = new String[a.Length];
            for (var i = 0; i < l.Length; ++i)
                l[i] = ((DbRenamedFromAttribute)a[i]).OldName;
            return l;
        }

        /// <summary>
        /// Read the catalog of the tables of some works (one batch per schema), keyed by the requested names
        /// </summary>
        async ValueTask<Dictionary<String, IReadOnlyDictionary<String, DbTableInfo>>> ReadCatalogAsync(DbSession s, List<EnsureWork> works, bool onlyChanged, CancellationToken ct)
        {
            var bySchema = new Dictionary<String, List<String>>(Dialect.IdentifierComparer);
            foreach (var w in works)
            {
                if (w.Cached || (onlyChanged && !w.Changed))
                    continue;
                if (!bySchema.TryGetValue(w.Schema, out var names))
                    bySchema[w.Schema] = names = new List<String>();
                names.Add(w.Physical.DeclaredRef.Name);
                if (!w.TableRenamed)
                    foreach (var o in OldTableNames(w.Physical.RowType))
                        if (!String.IsNullOrEmpty(o))
                            names.Add(o);
            }
            var res = new Dictionary<String, IReadOnlyDictionary<String, DbTableInfo>>(Dialect.IdentifierComparer);
            var reader = TheProvider.SchemaReader;
            foreach (var kv in bySchema)
                res[kv.Key] = await reader.ReadAsync(s, kv.Key, kv.Value, false, ct);
            return res;
        }

        static DbTableInfo InfoOf(Dictionary<String, IReadOnlyDictionary<String, DbTableInfo>> catalog, String schema, String name)
            => catalog.TryGetValue(schema, out var d) && d != null && d.TryGetValue(name, out var i) ? i : null;

        DbSchemaPolicy PolicyOf(DbTable t, DbSchemaPolicy explicitPolicy) => explicitPolicy ?? t.DeclaredDef.Policy ?? TheParams.SchemaPolicy ?? DbSchemaPolicy.Default;

        /// <summary>
        /// The core of EnsureAsync / ValidateAsync / the implicit adoption (the caller holds the state locks of the tables)
        /// </summary>
        async ValueTask<DbSchemaReport> EnsureTablesAsync(List<DbTable> tables, DbSchemaPolicy explicitPolicy, EnsureMode mode, CancellationToken ct)
        {
            var start = Time.GetTimestamp();
            if (TheProvider is DbFakeProvider)
            {
                // the fake catalog reports every bound table as declared: nothing is read or created
                foreach (var t in tables)
                {
                    var st = t.State;
                    if (st != null && !st.Adopted)
                        st.Adopt(null, PhysicalOf(t).DeclaredBindings(), null);
                }
                return new DbSchemaReport { Elapsed = Time.GetElapsedTime(start) };
            }
            var ro = TheParams.ReadOnly;
            var works = new List<EnsureWork>(tables.Count);
            foreach (var t in tables)
            {
                var physical = PhysicalOf(t);
                var p = mode == EnsureMode.Validate ? DbSchemaPolicy.ReportOnly : PolicyOf(t, explicitPolicy);
                var strict = ro || t.Role == DbTableRole.ReadOnly || physical.Role == DbTableRole.ReadOnly;
                var owned = t.Role == DbTableRole.Table && ReferenceEquals(physical, t);
                var w = new EnsureWork
                {
                    Table = t,
                    Physical = physical,
                    IsView = !ReferenceEquals(physical, t),
                    Policy = p,
                    Strict = strict,
                    CanCreate = owned && !strict && p.CreateTables && !p.DryRun && mode != EnsureMode.Validate,
                    CanAlter = owned && !strict && !p.DryRun && mode != EnsureMode.Validate,
                    Throws = mode != EnsureMode.Validate && (strict || (p.ThrowOnError && !p.DryRun && !ReferenceEquals(p, DbSchemaPolicy.ReportOnly))),
                    Schema = SchemaOf(physical),
                };
                if (mode == EnsureMode.Ensure && !p.DryRun && t.State != null && t.State.Adopted && t.State.Ensured.TryGetValue((t.DeclaredDef.Id, p), out var cached))
                {
                    w.Cached = true;
                    w.Issues.AddRange(cached);
                }
                works.Add(w);
            }
            var created = new List<DbTableRef>();
            var anyRead = false;
            foreach (var w in works)
                anyRead |= !w.Cached;
            if (anyRead)
            {
                await using var s = await OpenCore(ct);
                var catalog = await ReadCatalogAsync(s, works, false, ct);
                var schemas = new HashSet<String>(Dialect.IdentifierComparer);
                foreach (var w in works)
                {
                    if (w.Cached)
                        continue;
                    var t = w.Physical;
                    var name = t.DeclaredRef.Name;
                    var info = InfoOf(catalog, w.Schema, name);
                    // [DbRenamedFrom] on the class: adopt the table under its old name
                    var old = OldTableNames(t.RowType);
                    if (old.Length > 0)
                    {
                        var count = info == null ? 0 : 1;
                        DbTableInfo found = null;
                        String foundName = null;
                        foreach (var o in old)
                        {
                            var x = String.IsNullOrEmpty(o) ? null : InfoOf(catalog, w.Schema, o);
                            if (x == null || ReferenceEquals(x, info) || ReferenceEquals(x, found))
                                continue;
                            ++count;
                            foundName ??= o;
                            found ??= x;
                        }
                        if (count > 1)
                        {
                            w.Issues.Add(new DbSchemaIssue
                            {
                                Table = t.DeclaredRef, Kind = DbIssueKind.Renamed, Compat = DbCompat.Incompatible, Severity = DbIssueSeverity.Error, Object = name,
                                Expected = name, Actual = String.Join(", ", old), Note = "several of the [DbRenamedFrom] names of the table exist (which one holds the data?)",
                            });
                            continue;
                        }
                        if (info == null && found != null)
                        {
                            var oldRef = DbTableRef.Create(Dialect, t.DeclaredRef.Schema, foundName);
                            var fix = Render(Dialect, (ref DbSqlWriter x) => Dialect.RenameTable(ref x, oldRef, t.DeclaredRef));
                            var issue = new DbSchemaIssue
                            {
                                Table = t.DeclaredRef, Kind = DbIssueKind.Renamed, Compat = DbCompat.Compatible, Severity = DbIssueSeverity.Info, Object = name,
                                Expected = name, Actual = oldRef.Name, FixSql = fix, Note = "adopted under its old name",
                            };
                            if (w.CanAlter && w.Policy.RenameTables)
                            {
                                var err = await DdlAsync(s, w, fix, t.DeclaredRef, ct);
                                issue = err == null ? Applied(issue) : NotApplied(issue, err);
                                if (err == null)
                                {
                                    w.TableRenamed = true;
                                    w.Changed = true;
                                }
                                else
                                    w.ActualRef = oldRef;
                            }
                            else
                            {
                                issue = NotApplied(issue, w.CanAlter ? "policy: RenameTables is off" : WhyNot(w, mode));
                                w.ActualRef = oldRef;
                            }
                            w.Issues.Add(issue);
                            info = found;
                        }
                    }
                    if (info == null)
                    {
                        var createSql = String.Join(";\r\n", ((IReadOnlyList<String>)t.ToCreateStatements(true, Dialect)));
                        if (w.CanCreate && !w.IsView)
                        {
                            if (w.Policy.CreateSchema && schemas.Add(w.Schema))
                            {
                                var schemaSql = Render(Dialect, (ref DbSqlWriter x) => Dialect.CreateSchema(ref x, w.Schema, true));
                                await s.ControlAsync(DbEventKind.Ddl, TextStatement(schemaSql, DbStatementKind.Ddl, null), null, null, 0, ct);
                            }
                            String err = null;
                            foreach (var text in ((IReadOnlyList<String>)t.ToCreateStatements(true, Dialect)))
                            {
                                err = await DdlAsync(s, w, text, t.DeclaredRef, ct);
                                if (err != null)
                                    break;
                            }
                            if (err != null)
                                w.Issues.Add(new DbSchemaIssue
                                {
                                    Table = t.DeclaredRef, Kind = DbIssueKind.TableMissing, Compat = DbCompat.Incompatible, Severity = DbIssueSeverity.Error, Object = name,
                                    FixSql = createSql, Note = err,
                                });
                            else
                            {
                                created.Add(t.DeclaredRef);
                                w.Changed = true;
                                w.Issues.Add(new DbSchemaIssue
                                {
                                    Table = t.DeclaredRef, Kind = DbIssueKind.TableMissing, Compat = DbCompat.Compatible, Severity = DbIssueSeverity.Info, Object = name,
                                    FixSql = createSql, Applied = true, Note = "created",
                                });
                                Msg?.AddMessage(String.Concat(TheLogPrefix, "Created table ", t.DeclaredRef.Quoted), MessageLevels.Info);
                                if (t.DeclaredDef.PartitionNote != null)
                                    Msg?.AddMessage(String.Concat(TheLogPrefix, t.DeclaredDef.PartitionNote), MessageLevels.Warning);
                            }
                        }
                        else
                        {
                            var dry = w.Policy.DryRun && t.Role == DbTableRole.Table && !w.IsView && !w.Strict && w.Policy.CreateTables && mode == EnsureMode.Ensure;
                            w.Issues.Add(new DbSchemaIssue
                            {
                                Table = t.DeclaredRef, Kind = DbIssueKind.TableMissing, Compat = DbCompat.Incompatible, Severity = dry ? DbIssueSeverity.Info : DbIssueSeverity.Error, Object = name,
                                FixSql = w.IsView ? null : createSql, Note = dry ? "dry run: would be created" : WhyNot(w, mode),
                            });
                        }
                        continue;
                    }
                    w.Info = info;
                    await CompareAsync(s, w, info, ct);
                }
                // read the tables that changed again: the adoption uses what the server has now
                var any = false;
                foreach (var w in works)
                    any |= w.Changed;
                if (any)
                {
                    var again = await ReadCatalogAsync(s, works, true, ct);
                    foreach (var w in works)
                        if (w.Changed)
                        {
                            var name = w.TableRenamed || w.ActualRef == null ? w.Physical.DeclaredRef.Name : w.ActualRef.Name;
                            w.Info = InfoOf(again, w.Schema, name) ?? w.Info;
                            if (w.TableRenamed)
                                w.ActualRef = null;
                        }
                }
                // the binary header conversion of existing values (after the schema fixes: added columns are recorded too)
                foreach (var w in works)
                    if (!w.Cached && w.Info != null && !(w.Throws && w.HasErrors))
                        await BinaryHeadersAsync(s, w, mode, ct);
            }
            // adopt
            var report = new List<DbSchemaIssue>();
            DbSchemaException fail = null;
            foreach (var w in works)
            {
                report.AddRange(w.Issues);
                var t = w.Table;
                var st = t.State;
                if (w.Cached)
                    continue;
                if (w.Info == null)
                {
                    if (mode == EnsureMode.Implicit)
                        throw new DbUsageException(NotEnsuredMessage(t), DbUsageRule.TableNotEnsured);
                    if (w.Throws && w.HasErrors)
                        fail ??= new DbSchemaException(ErrorMessage(w), null);
                    continue;
                }
                if (w.Policy.DryRun)
                    continue;
                if (w.Throws && w.HasErrors)
                {
                    fail ??= new DbSchemaException(ErrorMessage(w), null);
                    continue;
                }
                if (st != null && (mode != EnsureMode.Validate || !w.HasErrors))
                {
                    var physical = w.Physical;
                    st.Adopt(w.Info, DbAdoption.Bindings(physical.DeclaredDef, w.Info, Dialect), w.ActualRef);
                    if (mode == EnsureMode.Ensure)
                    {
                        var remaining = new List<DbSchemaIssue>();
                        foreach (var i in w.Issues)
                            if (!i.Applied)
                                remaining.Add(i);
                        st.Ensured[(t.DeclaredDef.Id, w.Policy)] = remaining.ToArray();
                    }
                }
                LogLossy(w);
            }
            var result = new DbSchemaReport { Issues = report, Elapsed = Time.GetElapsedTime(start), Created = created };
            if (fail != null)
            {
                Msg?.AddMessage(String.Concat(TheLogPrefix, fail.Message), MessageLevels.Error);
                throw new DbSchemaException(fail.Message, result);
            }
            return result;
        }

        static String NotEnsuredMessage(DbTable t)
        {
            var type = t.RowType.Name;
            return String.Concat("Table ", t.Ref.Quoted, " (", type, ") doesn't exist: call EnsureAsync<", type, ">() / EnsureAsync(table) or add [DbTable] (AutoEnsure only creates the default tables of [DbTable] types)");
        }

        static String ErrorMessage(EnsureWork w)
        {
            var sb = new System.Text.StringBuilder(256);
            sb.Append("Table ").Append(w.Table.Ref.Quoted).Append(" can't be used by ").Append(w.Table.RowType.Name).Append(':');
            var n = 0;
            foreach (var i in w.Issues)
                if (i.Severity == DbIssueSeverity.Error)
                {
                    if (++n > 5)
                    {
                        sb.Append(" ...");
                        break;
                    }
                    sb.Append(' ').Append(i.Kind.ToString());
                    if (i.Object != null)
                        sb.Append(' ').Append(i.Object);
                    if (i.Expected != null || i.Actual != null)
                        sb.Append(" (expected ").Append(i.Expected ?? "-").Append(", actual ").Append(i.Actual ?? "-").Append(')');
                    if (i.Note != null)
                        sb.Append(": ").Append(i.Note);
                    sb.Append(';');
                }
            return sb.ToString();
        }

        void LogLossy(EnsureWork w)
        {
            var m = Msg;
            if (m == null)
                return;
            var n = 0;
            System.Text.StringBuilder sb = null;
            foreach (var i in w.Issues)
                if (i.Compat == DbCompat.Lossy && !i.Applied)
                {
                    ++n;
                    sb ??= new System.Text.StringBuilder();
                    if (n <= 5)
                        sb.Append(n == 1 ? "" : ", ").Append(i.Object).Append(": ").Append(i.Actual).Append(" vs ").Append(i.Expected);
                }
            if (n > 0)
                m.AddMessage(String.Concat(TheLogPrefix, w.Table.Ref.Name, ": ", n.ToString(), " lossy columns (", sb.ToString(), n > 5 ? ", ...)" : ")"), MessageLevels.Warning);
        }

        static String WhyNot(EnsureWork w, EnsureMode mode)
        {
            if (mode == EnsureMode.Validate)
                return "validate only";
            if (w.Strict)
                return "read only";
            if (w.IsView)
                return "a view never creates / changes its table";
            if (w.Table.Role != DbTableRole.Table)
                return String.Concat("role ", w.Table.Role.ToString(), ": never created / changed");
            if (w.Policy.DryRun)
                return "dry run";
            return "policy";
        }

        static DbSchemaIssue Applied(DbSchemaIssue i) => new DbSchemaIssue
        {
            Table = i.Table, Kind = i.Kind, Compat = i.Compat, Severity = DbIssueSeverity.Info, Object = i.Object, Column = i.Column, Index = i.Index,
            Expected = i.Expected, Actual = i.Actual, FixSql = i.FixSql, FixRebuilds = i.FixRebuilds, Applied = true, Note = i.Note,
        };

        static DbSchemaIssue NotApplied(DbSchemaIssue i, String note) => new DbSchemaIssue
        {
            Table = i.Table, Kind = i.Kind, Compat = i.Compat, Severity = i.Severity, Object = i.Object, Column = i.Column, Index = i.Index,
            Expected = i.Expected, Actual = i.Actual, FixSql = i.FixSql, FixRebuilds = i.FixRebuilds, Applied = false,
            Note = i.Note == null ? note : String.Concat(i.Note, " (", note, ")"),
        };

        /// <summary>
        /// Run one DDL statement of ensure (DdlTimeoutSeconds), null = done, else the error text (the issue stays not applied)
        /// </summary>
        async ValueTask<String> DdlAsync(DbSession s, EnsureWork w, String sql, DbTableRef table, CancellationToken ct)
        {
            var timeout = s.TimeoutSeconds;
            s.TimeoutSeconds = w.Policy.DdlTimeoutSeconds;
            try
            {
                await s.ControlAsync(DbEventKind.Ddl, TextStatement(sql, DbStatementKind.Ddl, table), null, null, 0, ct);
                Msg?.AddMessage(String.Concat(TheLogPrefix, "Schema fix applied: ", sql), MessageLevels.Info);
                return null;
            }
            catch (DbStatementException ex)
            {
                Msg?.AddMessage(String.Concat(TheLogPrefix, "Schema fix failed: ", sql), ex, MessageLevels.Warning);
                return String.Concat("failed: ", ex.InnerException?.Message ?? ex.Message);
            }
            finally
            {
                s.TimeoutSeconds = timeout;
            }
        }


        delegate void DefText(ref DbSqlWriter w, DbDialect d);

        String DdlText(DefText write)
        {
            var d = Dialect;
            var w = new DbSqlWriter(d, 256);
            try
            {
                write(ref w, d);
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        static DbIssueSeverity SeverityOf(DbCompat c, bool error) => c switch
        {
            DbCompat.Compatible => DbIssueSeverity.Info,
            DbCompat.Lossy => error ? DbIssueSeverity.Error : DbIssueSeverity.Warning,
            _ => DbIssueSeverity.Error,
        };

        static bool SameKindWidening(in DbColumnType declared, in DbColumnType actual)
        {
            if (declared.Kind != actual.Kind)
                return false;
            switch (declared.Kind)
            {
                case DbTypeKind.String:
                case DbTypeKind.Binary:
                case DbTypeKind.Text:
                case DbTypeKind.Blob:
                case DbTypeKind.Decimal:
                case DbTypeKind.DateTime:
                case DbTypeKind.Time:
                    return DbColumnType.Compare(actual, declared) == DbTypeMatch.Wider;
            }
            return false;
        }

        async ValueTask<bool> IsEmptyAsync(DbSession s, DbTableRef table, CancellationToken ct)
        {
            try
            {
                // portable (no LIMIT / TOP): every supported server has SELECT without FROM, CASE and EXISTS
                var n = await s.QueryScalarAsync<long>($"SELECT CASE WHEN EXISTS (SELECT 1 FROM {new DbRaw(table.Quoted)}) THEN 1 ELSE 0 END", ct);
                return n == 0;
            }
            catch (DbStatementException)
            {
                return false;
            }
        }

        /// <summary>
        /// Compare an existing table with the definition of a binding, apply what the policy allows
        /// </summary>
        async ValueTask CompareAsync(DbSession s, EnsureWork w, DbTableInfo info, CancellationToken ct)
        {
            var t = w.Table;
            var def = t.DeclaredDef;
            var p = w.Policy;
            var tref = w.ActualRef ?? w.Physical.DeclaredRef;
            // the definition the fixes are written for (actual table, adopted names)
            var fixDef = DbAdoption.AdoptDef(def, info, w.ActualRef);
            var matched = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            var why = WhyNot(w, EnsureMode.Ensure);
            async ValueTask Fix(DbSchemaIssue issue, bool allowed, String policyNote)
            {
                if (issue.FixSql != null && allowed && w.CanAlter)
                {
                    var err = await DdlAsync(s, w, issue.FixSql, tref, ct);
                    if (err == null)
                    {
                        w.Changed = true;
                        w.Issues.Add(Applied(issue));
                    }
                    else
                        w.Issues.Add(NotApplied(issue, err));
                    return;
                }
                if (issue.FixSql == null)
                {
                    w.Issues.Add(issue);
                    return;
                }
                w.Issues.Add(NotApplied(issue, w.CanAlter ? policyNote : why));
            }
            // missing columns first: a fix that rebuilds the table (SQLite) then copies every column of the definition
            foreach (var c in System.Linq.Enumerable.OrderBy(def.Columns, x => DbAdoption.Find(info, x, out _, out _) == null ? 0 : 1))
            {
                var a = DbAdoption.Find(info, c, out var renamedFrom, out var ambiguous);
                if (ambiguous)
                {
                    foreach (var o in DbAdoption.OldNames(c.Member.Info))
                        if (info.Column(o) is DbColumnInfo x)
                            matched.Add(x.Name);
                    if (info.Column(c.Name) is DbColumnInfo cur)
                        matched.Add(cur.Name);
                    w.Issues.Add(new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.Renamed, Compat = DbCompat.Incompatible, Severity = DbIssueSeverity.Error, Object = c.Name, Column = c.Name,
                        Expected = c.Name, Actual = String.Join(", ", DbAdoption.OldNames(c.Member.Info)), Note = "several of the [DbRenamedFrom] names exist (which one holds the data?)",
                    });
                    continue;
                }
                if (a == null)
                {
                    var allowMissing = def.AllowMissingColumns;
                    var fix = w.IsView ? null : DdlText((ref DbSqlWriter x, DbDialect d) => d.AddColumn(ref x, fixDef, c));
                    var issue = new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.ColumnMissing, Compat = allowMissing ? DbCompat.Compatible : DbCompat.Incompatible,
                        Severity = allowMissing ? DbIssueSeverity.Info : DbIssueSeverity.Error, Object = c.Name, Column = c.Name, Expected = c.Type.ToText(),
                        FixSql = fix, Note = allowMissing ? "skipped for this table (AllowMissingColumns)" : null,
                    };
                    var allowed = p.AddColumns;
                    var note = "policy: AddColumns is off";
                    if (allowed && w.CanAlter && !c.Nullable && c.Default == null && c.DefaultKind == DbDefaultKind.None && !c.Identity && c.Computed == null
                        && !(p.AddNotNullWithImplicitDefault && Dialect.Caps.AddColumnImplicitDefault) && !await IsEmptyAsync(s, tref, ct))
                    {
                        allowed = false;
                        note = "a NOT NULL column on a table with rows needs [DbDefaultValue] or [DbDefault]";
                    }
                    await Fix(issue, allowed, note);
                    continue;
                }
                matched.Add(a.Name);
                if (renamedFrom != null)
                {
                    var actual = a;
                    var fix = Render(Dialect, (ref DbSqlWriter x) => Dialect.RenameColumn(ref x, tref, renamedFrom, c.Name, actual));
                    // no fix (MySql 5.7 for a column it can't rename without restating more than the catalog reports): adopted, nothing to apply
                    var noFix = String.IsNullOrEmpty(fix);
                    var issue = new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.Renamed, Compat = DbCompat.Compatible, Severity = DbIssueSeverity.Info, Object = c.Name, Column = c.Name,
                        Expected = c.Name, Actual = renamedFrom, FixSql = w.IsView || noFix ? null : fix,
                        Note = noFix ? "adopted onto the old column (this server can't rename it in place: rename it by hand)" : "adopted onto the old column",
                    };
                    await Fix(issue, p.RenameColumns, "policy: RenameColumns is off");
                }
                if (w.IsView)
                    continue;
                var r = DbAdoption.Compare(c, a);
                var isKey = c.Member.IsKey;
                var lossyError = isKey || p.LossyIsError;
                if (r.Match != DbTypeMatch.Exact || r.UseActual || r.TypeCompat != DbCompat.Compatible)
                {
                    var compat = r.TypeCompat;
                    var sev = SeverityOf(compat, lossyError || w.Strict);
                    var fix = DdlText((ref DbSqlWriter x, DbDialect d) => d.AlterColumn(ref x, fixDef, c, a));
                    var widen = SameKindWidening(c.Type, a.Type);
                    var issue = new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.ColumnType, Compat = compat, Severity = sev, Object = c.Name, Column = c.Name,
                        Expected = c.Type.ToText(), Actual = a.RawType, FixSql = fix, FixRebuilds = !widen || c.Type.Kind != DbTypeKind.String, Note = r.Note,
                    };
                    var rebuildOk = p.MaxRowsForRebuild > 0 || !issue.FixRebuilds;
                    if (widen)
                        await Fix(issue, p.WidenColumns && rebuildOk, rebuildOk ? "policy: WidenColumns is off" : "policy: MaxRowsForRebuild = 0");
                    else
                        await Fix(issue, p.AlterColumns && rebuildOk, rebuildOk ? "policy: AlterColumns is off (type change)" : "policy: MaxRowsForRebuild = 0");
                }
                if (r.NullCompat != DbCompat.Compatible)
                {
                    var fix = DdlText((ref DbSqlWriter x, DbDialect d) => d.AlterColumn(ref x, fixDef, c, a));
                    var issue = new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.ColumnNullability, Compat = r.NullCompat, Severity = SeverityOf(r.NullCompat, lossyError), Object = c.Name, Column = c.Name,
                        Expected = c.Nullable ? "NULL" : "NOT NULL", Actual = a.Nullable ? "NULL" : "NOT NULL", FixSql = fix,
                        Note = c.Nullable ? "writing null fails" : "a NULL reads as the default value",
                    };
                    await Fix(issue, p.AlterColumns, "policy: AlterColumns is off");
                }
                if (r.TextCompat != DbCompat.Compatible)
                {
                    var fix = DdlText((ref DbSqlWriter x, DbDialect d) => d.AlterColumn(ref x, fixDef, c, a));
                    // a key column whose character set can't store every character (latin1 / utf8mb3 tables of other services) is only a
                    // warning: reads are exact and values it can't store are rejected before a write (the adopted type is not Unicode); a key
                    // whose case rules differ is still an Error (declare [DbText(CaseInsensitive)] / the collation on the member)
                    var textError = p.LossyIsError || (isKey && r.CollationDiffers);
                    var issue = new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.ColumnCollation, Compat = r.TextCompat, Severity = SeverityOf(r.TextCompat, textError), Object = c.Name, Column = c.Name,
                        Expected = c.Type.Collation ?? c.Type.Text.ToString(), Actual = String.Concat(a.CharSet, " ", a.Collation), FixSql = fix,
                        Note = r.NotUnicode ? "the character set can't store every character (4 byte characters / emoji fail)" : "comparisons differ (case / accent / pad rules)",
                    };
                    await Fix(issue, p.AlterColumns, "policy: AlterColumns is off");
                }
                if (c.Comment != null && !String.Equals(c.Comment, a.Comment ?? "", StringComparison.Ordinal))
                {
                    var typeOk = r.Match == DbTypeMatch.Exact && !r.UseActual && r.NullCompat == DbCompat.Compatible && r.TextCompat == DbCompat.Compatible;
                    var fix = DdlText((ref DbSqlWriter x, DbDialect d) => d.AlterColumn(ref x, fixDef, c, a));
                    var issue = new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.Comment, Compat = DbCompat.Compatible, Severity = DbIssueSeverity.Info, Object = c.Name, Column = c.Name,
                        Expected = c.Comment, Actual = a.Comment, FixSql = fix,
                    };
                    await Fix(issue, p.Comments && typeOk, typeOk ? "policy: Comments is off" : "the column type differs: the fix would change it");
                }
            }
            if (w.IsView)
                return;
            // extra columns
            foreach (var a in info.Columns)
            {
                if (matched.Contains(a.Name) || Dialect.IsJsonIndexColumn(a.Name))
                    continue;
                var name = a.Name;
                var fix = DdlText((ref DbSqlWriter x, DbDialect d) => d.DropColumn(ref x, fixDef, name));
                var issue = new DbSchemaIssue
                {
                    Table = tref, Kind = DbIssueKind.ColumnExtra, Compat = DbCompat.Compatible, Severity = DbIssueSeverity.Info, Object = a.Name, Column = a.Name,
                    Actual = a.RawType, FixSql = fix, Note = "not mapped (never dropped unless DropColumns)",
                };
                if (p.DropColumns && w.CanAlter)
                    await Fix(issue, true, null);
                else
                    w.Issues.Add(issue);
            }
            // primary key
            if (def.PrimaryKey.Count > 0)
            {
                var want = new List<String>(def.PrimaryKey.Count);
                foreach (var k in def.PrimaryKey)
                    want.Add(DbAdoption.Find(info, k, out _, out _)?.Name ?? k.Name);
                var have = info.PrimaryKey ?? Array.Empty<String>();
                var same = want.Count == have.Count;
                for (var i = 0; same && i < want.Count; ++i)
                    same = String.Equals(want[i], have[i], StringComparison.OrdinalIgnoreCase);
                if (!same)
                {
                    var none = have.Count == 0;
                    var fix = none ? null : DdlText((ref DbSqlWriter x, DbDialect d) => d.ReplacePrimaryKey(ref x, fixDef));
                    var issue = new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.PrimaryKey, Compat = none ? DbCompat.Incompatible : DbCompat.Lossy, Severity = DbIssueSeverity.Error, Object = "PRIMARY", Index = "PRIMARY",
                        Expected = String.Join(", ", want), Actual = none ? "(none)" : String.Join(", ", have), FixSql = fix, FixRebuilds = true,
                        Note = none ? "the type needs a primary key (Get, UpdateAsync(row), upserts)" : "the primary key differs: a key reads / writes other rows",
                    };
                    await Fix(issue, p.FixPrimaryKey && p.MaxRowsForRebuild > 0, "policy: FixPrimaryKey is off");
                }
            }
            // indices: compared by columns, order and uniqueness (not by name)
            var used = new HashSet<DbIndexInfo>();
            var actualIx = info.Indices ?? Array.Empty<DbIndexInfo>();
            foreach (var ix in def.Indices)
            {
                var cols = new List<String>(ix.Columns.Count);
                foreach (var x in ix.Columns)
                {
                    var dc = def.Find(x.Column);
                    cols.Add(dc == null ? x.Column : DbAdoption.Find(info, dc, out _, out _)?.Name ?? x.Column);
                }
                DbIndexInfo same = null, byName = null;
                foreach (var ai in actualIx)
                {
                    if (ai.Primary || used.Contains(ai))
                        continue;
                    if (String.Equals(ai.Name, ix.Name, StringComparison.OrdinalIgnoreCase))
                        byName = ai;
                    if (ai.Columns.Count != cols.Count)
                        continue;
                    var eq = true;
                    for (var i = 0; eq && i < cols.Count; ++i)
                        eq = String.Equals(ai.Columns[i].Column, cols[i], StringComparison.OrdinalIgnoreCase);
                    if (eq && (same == null || (ai.Unique == ix.Unique && same.Unique != ix.Unique)))
                        same = ai;
                }
                var ixDef = ix;
                foreach (var fx in fixDef.Indices)
                    if (String.Equals(fx.Name, ix.Name, StringComparison.Ordinal))
                        ixDef = fx;
                if (same != null && same.Unique == ix.Unique && same.FullText == ix.FullText)
                {
                    used.Add(same);
                    continue;
                }
                var other = same ?? byName;
                if (other != null)
                {
                    used.Add(other);
                    var notUnique = ix.Unique && !other.Unique;
                    var dropName = other.Name;
                    var fix = String.Concat(DdlText((ref DbSqlWriter x, DbDialect d) => d.DropIndex(ref x, fixDef, dropName)), ";\r\n", DdlText((ref DbSqlWriter x, DbDialect d) => d.CreateIndex(ref x, fixDef, ixDef)));
                    var issue = new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.IndexDifferent, Compat = notUnique ? DbCompat.Incompatible : DbCompat.Compatible,
                        Severity = notUnique && !w.Strict ? DbIssueSeverity.Error : DbIssueSeverity.Info, Object = ix.Name, Index = ix.Name,
                        Expected = String.Concat(ix.Unique ? "UNIQUE (" : "(", String.Join(", ", cols), ")"), Actual = String.Concat(other.Name, other.Unique ? " UNIQUE (" : " (", String.Join(", ", NamesOf(other)), ")"),
                        FixSql = fix, Note = notUnique ? "upserts and duplicate detection need the unique index" : null,
                    };
                    if (issue.FixSql != null && p.FixIndices && w.CanAlter)
                    {
                        String err = await DdlAsync(s, w, DdlText((ref DbSqlWriter x, DbDialect d) => d.DropIndex(ref x, fixDef, dropName)), tref, ct);
                        if (err == null)
                            err = await DdlAsync(s, w, DdlText((ref DbSqlWriter x, DbDialect d) => d.CreateIndex(ref x, fixDef, ixDef)), tref, ct);
                        w.Changed = true;
                        w.Issues.Add(err == null ? Applied(issue) : NotApplied(issue, err));
                    }
                    else
                        w.Issues.Add(NotApplied(issue, w.CanAlter ? "policy: FixIndices is off" : why));
                    continue;
                }
                {
                    var fix = DdlText((ref DbSqlWriter x, DbDialect d) => d.CreateIndex(ref x, fixDef, ixDef));
                    var issue = new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.IndexMissing, Compat = ix.Unique ? DbCompat.Incompatible : DbCompat.Compatible,
                        Severity = ix.Unique && !w.Strict ? DbIssueSeverity.Error : DbIssueSeverity.Info, Object = ix.Name, Index = ix.Name,
                        Expected = String.Concat(ix.Unique ? "UNIQUE (" : "(", String.Join(", ", cols), ")"), FixSql = fix,
                        Note = ix.Unique ? "upserts and duplicate detection need the unique index" : "queries on these columns are slower",
                    };
                    await Fix(issue, p.AddIndices, "policy: AddIndices is off");
                }
            }
            // [DbJsonIndex] paths: identified by name (expression indexes)
            if (def.JsonIndices.Count > 0)
                foreach (var (jname, jsql) in Dialect.JsonIndexes(def))
                {
                    DbIndexInfo found = null;
                    foreach (var ai in actualIx)
                        if (String.Equals(ai.Name, jname, StringComparison.OrdinalIgnoreCase))
                            found = ai;
                    if (found != null)
                    {
                        used.Add(found);
                        continue;
                    }
                    var issue = new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.IndexMissing, Compat = DbCompat.Compatible, Severity = DbIssueSeverity.Info, Object = jname, Index = jname,
                        Expected = "[DbJsonIndex]", Actual = "(none)", FixSql = jsql,
                    };
                    await Fix(issue, p.AddIndices, "policy: AddIndices is off");
                }
            foreach (var ai in actualIx)
            {
                if (ai.Primary || used.Contains(ai))
                    continue;
                var dropName = ai.Name;
                var issue = new DbSchemaIssue
                {
                    Table = tref, Kind = DbIssueKind.IndexExtra, Compat = DbCompat.Compatible, Severity = DbIssueSeverity.Info, Object = ai.Name, Index = ai.Name,
                    Actual = String.Concat(ai.Unique ? "UNIQUE (" : "(", String.Join(", ", NamesOf(ai)), ")"),
                    FixSql = DdlText((ref DbSqlWriter x, DbDialect d) => d.DropIndex(ref x, fixDef, dropName)), Note = "not declared (never dropped unless DropIndices)",
                };
                if (p.DropIndices && w.CanAlter)
                    await Fix(issue, true, null);
                else
                    w.Issues.Add(issue);
            }
            // table comment and options
            var changes = new List<DbOptionDiff>();
            if (def.Comment != null && !String.Equals(def.Comment, info.Comment ?? "", StringComparison.Ordinal))
            {
                var fix = DdlText((ref DbSqlWriter x, DbDialect d) => d.AlterTableOptions(ref x, fixDef, [new DbOptionDiff("COMMENT", def.Comment, info.Comment)]));
                var issue = new DbSchemaIssue
                {
                    Table = tref, Kind = DbIssueKind.Comment, Compat = DbCompat.Compatible, Severity = DbIssueSeverity.Info, Object = "COMMENT",
                    Expected = def.Comment, Actual = info.Comment, FixSql = fix,
                };
                await Fix(issue, p.Comments, "policy: Comments is off");
            }
            if (def.Options != null)
                foreach (var kv in def.Options)
                {
                    String actual = null;
                    if (info.Options != null)
                        foreach (var ao in info.Options)
                            if (String.Equals(ao.Key.Replace(' ', '_'), kv.Key.Replace(' ', '_'), StringComparison.OrdinalIgnoreCase))
                                actual = ao.Value;
                    if (actual != null && String.Equals(actual.Trim('\'', '"'), kv.Value?.Trim('\'', '"'), StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (actual == null && info.Options != null && info.Options.TryGetValue("CREATE_OPTIONS", out var co) && co != null
                        && co.Contains(String.Concat(kv.Key, "=", kv.Value), StringComparison.OrdinalIgnoreCase))
                        continue;
                    var diff = new DbOptionDiff(kv.Key, kv.Value, actual);
                    var fix = DdlText((ref DbSqlWriter x, DbDialect d) => d.AlterTableOptions(ref x, fixDef, [diff]));
                    var issue = new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.TableOption, Compat = DbCompat.Compatible, Severity = DbIssueSeverity.Info, Object = kv.Key,
                        Expected = kv.Value, Actual = actual, FixSql = fix, FixRebuilds = true,
                    };
                    await Fix(issue, p.TableOptions && p.MaxRowsForRebuild > 0, "policy: TableOptions is off");
                }
            // partitioning: reported, never changed by ensure (rebuilds the table; partition maintenance is DbPartitionMaintenance)
            var wantPart = def.Partitioning != null;
            var havePart = info.Partitioning != null && info.Partitioning.Partitions != null && info.Partitioning.Partitions.Count > 0;
            if (wantPart != havePart)
                w.Issues.Add(new DbSchemaIssue
                {
                    Table = tref, Kind = DbIssueKind.Partitioning, Compat = DbCompat.Compatible, Severity = DbIssueSeverity.Info, Object = "PARTITION",
                    Expected = wantPart ? def.Partitioning.ToString() : "(none)", Actual = havePart ? info.Partitioning.Kind.ToString() : "(none)",
                    Note = "partitioning an existing table rebuilds it: not done by ensure",
                });
        }

        static List<String> NamesOf(DbIndexInfo ix)
        {
            var l = new List<String>(ix.Columns.Count);
            foreach (var c in ix.Columns)
                l.Add(c.Column);
            return l;
        }

        #endregion//Ensure
    }
}
