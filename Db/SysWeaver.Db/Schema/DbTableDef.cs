using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;

namespace SysWeaver.Db
{
    /// <summary>
    /// The full definition of a table as code wants it (provider refined): columns, primary key, indices, partitioning, options.
    /// Built from: DbTypeMap (attributes) + DbTableOptions (per table) + dialect (type mapping).
    /// Immutable. Comparable with the actual state read from the catalog (<see cref="DbTableInfo"/>).
    ///
    /// Definition time checks (throw <see cref="DbDefinitionException"/> early, at Db.Table&lt;T&gt;(), with clear messages):
    /// - partition columns must be part of the PK and of every unique index (MySql and PostgreSql both require it, checked here instead of
    ///   failing at ALTER time)
    /// - index members exist, full text members are strings with one collation
    /// - identity column is part of the PK (MySql requirement) / is an integer
    /// - names fit MaxIdentifierLength
    /// </summary>
    public sealed class DbTableDef
    {
        public DbTableRef Ref { get; init; }
        public DbTableRole Role { get; init; }
        public Type RowType { get; init; }
        public IReadOnlyList<DbColumnDef> Columns { get; init; }
        public IReadOnlyList<DbColumnDef> PrimaryKey { get; init; }
        public IReadOnlyList<DbIndexDef> Indices { get; init; }
        public DbPartitioning Partitioning { get; init; }
        public IReadOnlyList<String> PartitionLocations { get; init; }
        /// <summary>
        /// Why the declared partitioning was dropped for this provider (ByKey on a dialect without key partitioning), logged as a warning when
        /// the table is created; null = nothing dropped
        /// </summary>
        internal String PartitionNote { get; init; }
        /// <summary>
        /// Provider options for THIS provider only (others filtered out), ex: ENGINE=InnoDB, ROW_FORMAT=COMPRESSED
        /// </summary>
        public IReadOnlyDictionary<String, String> Options { get; init; }
        public String Comment { get; init; }

        /// <summary>
        /// The interned definition id (per Database: equal definitions share it)
        /// </summary>
        internal int Id;

        /// <summary>
        /// The type map of the row type
        /// </summary>
        internal DbTypeMap Map;

        /// <summary>
        /// The column of each member (index = DbMember.Index), null for a member without a column
        /// </summary>
        internal DbColumnDef[] ByMember;

        bool? TheHasStored;

        /// <summary>
        /// Some column holds its member in a stored form (DbColumnDef.Stored: [DbRoundtrip] ticks, char codes, sql_variant)
        /// </summary>
        internal bool HasStored
        {
            get
            {
                if (TheHasStored is { } h)
                    return h;
                var any = false;
                foreach (var c in Columns)
                    any |= c.Stored != DbStoredForm.None;
                TheHasStored = any;
                return any;
            }
        }

        /// <summary>
        /// The identity column (null = none)
        /// </summary>
        internal DbColumnDef Identity;

        /// <summary>
        /// The version column ([DbVersion], null = none)
        /// </summary>
        internal DbColumnDef Version;

        /// <summary>
        /// The [DbJsonIndex] paths of the JSON document columns (_docs/09_Json.md), empty when none
        /// </summary>
        public IReadOnlyList<DbJsonIndexDef> JsonIndices { get; internal set; } = Array.Empty<DbJsonIndexDef>();

        /// <summary>
        /// The dialect the definition was refined for (renders ToCreateSql)
        /// </summary>
        internal DbDialect Dialect;

        /// <summary>
        /// The clock partition ranges of new tables are computed from (DbParams.Time)
        /// </summary>
        internal TimeProvider Time = TimeProvider.System;

        /// <summary>
        /// The unique key upserts target when stated by [DbUpsertTarget] (column names, null = the primary key)
        /// </summary>
        internal IReadOnlyList<DbColumnDef> UpsertTarget;

        /// <summary>
        /// Members whose column may be missing on an existing table (DbTableOptions.AllowMissingColumns)
        /// </summary>
        internal bool AllowMissingColumns;

        /// <summary>
        /// The schema policy of this table (null = the db policy)
        /// </summary>
        internal DbSchemaPolicy Policy;

        /// <summary>
        /// Canonical text of the definition (interning key)
        /// </summary>
        internal String Key;

        /// <summary>
        /// The declared definition of an ADOPTED one (statements of an existing table are rendered from the actual names / types), null for a
        /// declared definition
        /// </summary>
        internal DbTableDef DeclaredDef;

        /// <summary>
        /// A copy for an existing table: every column replaced by map[ordinal] (null = the column doesn't exist and is left out), on the actual
        /// table reference (a [DbRenamedFrom] table). Keeps the id and key: it is the same definition, adopted.
        /// </summary>
        internal DbTableDef CloneAdopted(DbColumnDef[] map, DbTableRef actualRef)
        {
            var cs = Columns;
            var cols = new List<DbColumnDef>(cs.Count);
            var byOld = new Dictionary<DbColumnDef, DbColumnDef>(cs.Count);
            for (var i = 0; i < cs.Count; ++i)
            {
                var m = map[i];
                if (m == null)
                    continue;
                var n = m.CloneAdopted(m.Name, m.Type, m.Nullable, m.Default);
                n.Ordinal = cols.Count;
                cols.Add(n);
                byOld[cs[i]] = n;
            }
            DbColumnDef New(DbColumnDef c) => c != null && byOld.TryGetValue(c, out var n) ? n : null;
            foreach (var c in cols)
                c.MergeCompareColumn = c.MergeCompareColumn == null ? null : New(c.MergeCompareColumn.DeclaredColumn ?? c.MergeCompareColumn) ?? New(c.MergeCompareColumn);
            var byMember = new DbColumnDef[ByMember.Length];
            for (var i = 0; i < byMember.Length; ++i)
                byMember[i] = New(ByMember[i]);
            var pk = new List<DbColumnDef>(PrimaryKey.Count);
            foreach (var p in PrimaryKey)
            {
                var n = New(p);
                if (n != null)
                    pk.Add(n);
            }
            List<DbColumnDef> ut = null;
            if (UpsertTarget != null)
            {
                ut = new List<DbColumnDef>(UpsertTarget.Count);
                foreach (var p in UpsertTarget)
                {
                    var n = New(p);
                    if (n != null)
                        ut.Add(n);
                }
            }
            var indices = new List<DbIndexDef>(Indices.Count);
            foreach (var ix in Indices)
            {
                var ic = new DbIndexColumn[ix.Columns.Count];
                var ok = true;
                for (var i = 0; i < ic.Length; ++i)
                {
                    var x = ix.Columns[i];
                    var oc = Find(x.Column);
                    var n = New(oc);
                    if (oc != null && n == null)
                        ok = false;
                    ic[i] = n == null ? x : x with { Column = n.Name };
                }
                if (!ok)
                    continue;
                List<String> inc = null;
                if (ix.Include != null)
                {
                    inc = new List<String>(ix.Include.Count);
                    foreach (var x in ix.Include)
                        inc.Add(New(Find(x))?.Name ?? x);
                }
                indices.Add(new DbIndexDef { Name = ix.Name, Columns = ic, Unique = ix.Unique, FullText = ix.FullText, Method = ix.Method, Where = ix.Where, Include = inc, Config = ix.Config, Parser = ix.Parser });
            }
            return new DbTableDef
            {
                Ref = actualRef ?? Ref,
                Role = Role,
                RowType = RowType,
                Columns = cols,
                PrimaryKey = pk,
                Indices = indices,
                Partitioning = Partitioning,
                PartitionLocations = PartitionLocations,
                PartitionNote = PartitionNote,
                Options = Options,
                Comment = Comment,
                Id = Id,
                Map = Map,
                ByMember = byMember,
                Identity = New(Identity),
                Version = New(Version),
                Dialect = Dialect,
                Time = Time,
                UpsertTarget = ut,
                JsonIndices = JsonIndices,
                AllowMissingColumns = AllowMissingColumns,
                Policy = Policy,
                Key = Key,
                DeclaredDef = DeclaredDef ?? this,
            };
        }

        public DbColumnDef Find(String column)
        {
            if (column == null)
                return null;
            var cs = Columns;
            var c = cs.Count;
            var cmp = Dialect?.IdentifierComparer ?? StringComparer.OrdinalIgnoreCase;
            for (var i = 0; i < c; ++i)
                if (String.Equals(cs[i].Name, column, StringComparison.Ordinal))
                    return cs[i];
            for (var i = 0; i < c; ++i)
                if (cmp.Equals(cs[i].Name, column))
                    return cs[i];
            return null;
        }

        /// <summary>
        /// The CREATE TABLE statement(s) for this provider, ex for the debug api: "show me what the code wants".
        /// Several statements (PostgreSql indices, partitions, comments) are separated by ";" and a line break.
        /// </summary>
        public String ToCreateSql()
        {
            var d = Dialect ?? throw new InvalidOperationException("The definition has no dialect");
            var w = new DbSqlWriter(d, 1024);
            try
            {
                d.CreateTable(ref w, this, true);
                AppendJsonIndexes(ref w, d);
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        /// <summary>
        /// The [DbJsonIndex] indexes after the CREATE TABLE (_docs/09_Json.md)
        /// </summary>
        void AppendJsonIndexes(ref DbSqlWriter w, DbDialect d)
        {
            if (JsonIndices.Count == 0)
                return;
            foreach (var (_, sql) in d.JsonIndexes(this))
            {
                w.StatementEnd();
                w.Append(sql);
            }
        }

        /// <summary>
        /// The CREATE statements in execution order
        /// </summary>
        internal String[] ToCreateStatements(bool ifNotExists, DbDialect dialect = null)
        {
            // the dialect of the database NOW (a table bound before init captured the declared default profile, not the server's)
            var d = dialect ?? Dialect;
            var w = new DbSqlWriter(d, 1024);
            try
            {
                d.CreateTable(ref w, this, ifNotExists);
                AppendJsonIndexes(ref w, d);
                return w.ToStatements();
            }
            finally
            {
                w.Dispose();
            }
        }

#if DEBUG
        /// <summary>
        /// Debug only: the table, the definition id, columns, key, indices and partitioning
        /// </summary>
        public override String ToString() => String.Concat(Ref?.Quoted, " def#", Id.ToString(), " ", Role.ToString(), " (", String.Join(", ", (IEnumerable<DbColumnDef>)Columns), ")",
            PrimaryKey.Count == 0 ? "" : " PK(" + String.Join(", ", PrimaryKey.Select(x => x.Name)) + ")", Indices.Count == 0 ? "" : " " + String.Join(", ", (IEnumerable<DbIndexDef>)Indices),
            Partitioning == null ? "" : " " + Partitioning.ToString());
#endif//DEBUG
    }

    public sealed class DbColumnDef
    {
        public String Name { get; init; }
        public DbMember Member { get; init; }
        /// <summary>
        /// Provider neutral type (compared with the actual state)
        /// </summary>
        public DbColumnType Type { get; init; }
        public bool Nullable { get; init; }
        public bool Identity { get; init; }
        /// <summary>
        /// Default as a provider literal / expression (normalized for comparison)
        /// </summary>
        public String Default { get; init; }
        public String Computed { get; init; }
        public bool ComputedStored { get; init; }
        public DbMergeOp Merge { get; init; }
        public String MergeCompare { get; init; }
        public String Comment { get; init; }

        /// <summary>
        /// A portable default ([DbDefault(kind)]) the dialect renders (Default is null then)
        /// </summary>
        internal DbDefaultKind DefaultKind;

        /// <summary>
        /// [DbMerge(IgnoreDefault)]: an incoming CLR default never wins a Min / Max / compare merge
        /// </summary>
        internal bool MergeIgnoreDefault = true;

        /// <summary>
        /// The column of the compare member of a compare based merge op (null = none)
        /// </summary>
        internal DbColumnDef MergeCompareColumn;

        /// <summary>
        /// Values of this column are masked in debug text
        /// </summary>
        internal bool Sensitive;

        /// <summary>
        /// The position in DbTableDef.Columns
        /// </summary>
        internal int Ordinal;

        /// <summary>
        /// The CLR default of the member type as a value (for NULLIF(new.c, default) in merges), null for reference types
        /// </summary>
        internal Object ClrDefault;

        /// <summary>
        /// The quoted name (cached on first use by raw SQL column references)
        /// </summary>
        internal String Quoted;

        /// <summary>
        /// The declared column of an ADOPTED column (actual name / type / nullability of an existing table), null for a declared column
        /// </summary>
        internal DbColumnDef DeclaredColumn;

        /// <summary>
        /// The member has [DbRoundtrip] (every value must come back: no "not set" / portable range checks of DateTime values)
        /// </summary>
        internal bool Roundtrip;

        /// <summary>
        /// How the column holds the member when its type isn't the member's own (ticks, char codes, sql_variant): queries convert it
        /// </summary>
        internal DbStoredForm Stored;

        /// <summary>
        /// The converter of the values written to / compared with the column: the member's ([DbConverter], codecs, JSON), else the stored form's
        /// (null = the connector writes the member type)
        /// </summary>
        internal IDbValueConverter Converter;

        /// <summary>
        /// Set <see cref="Roundtrip"/>, <see cref="Stored"/> and <see cref="Converter"/> from the member and the column type (ClrDefault in the
        /// stored form); returns this
        /// </summary>
        internal DbColumnDef Storage(bool roundtrip)
        {
            Roundtrip = roundtrip;
            var m = Member;
            Stored = m != null && m.Converter == null ? DbRoundtrip.Form(m.Type, Type) : DbStoredForm.None;
            Converter = m?.Converter ?? (m == null ? null : DbRoundtrip.Converter(m.Type, Stored));
            if (Stored != DbStoredForm.None)
                ClrDefault = DbRoundtrip.StoredValue(ClrDefault);
            return this;
        }

        /// <summary>
        /// A copy with the actual name, type and nullability of an existing table (adoption)
        /// </summary>
        internal DbColumnDef CloneAdopted(String name, in DbColumnType type, bool nullable, String defaultText) => new DbColumnDef
        {
            Name = name,
            Member = Member,
            Type = type,
            Nullable = nullable,
            Identity = Identity,
            Default = defaultText,
            Computed = Computed,
            ComputedStored = ComputedStored,
            Merge = Merge,
            MergeCompare = MergeCompare,
            Comment = Comment,
            DefaultKind = DefaultKind,
            MergeIgnoreDefault = MergeIgnoreDefault,
            MergeCompareColumn = MergeCompareColumn,
            Sensitive = Sensitive,
            Ordinal = Ordinal,
            // (the member type's default: Storage puts it in the stored form of the actual type)
            ClrDefault = Member != null && Member.UnderlyingType.IsValueType ? Activator.CreateInstance(Member.UnderlyingType) : null,
            DeclaredColumn = DeclaredColumn ?? this,
        }.Storage(Roundtrip);

#if DEBUG
        /// <summary>
        /// Debug only: the column with its type and flags
        /// </summary>
        public override String ToString() => String.Concat(Name, " ", Type.ToText(), Nullable ? " NULL" : " NOT NULL", Identity ? " IDENTITY" : "",
            Default != null ? " DEFAULT " + Default : DefaultKind != DbDefaultKind.None ? " DEFAULT " + DefaultKind.ToString() : "",
            Computed != null ? " AS " + Computed : "", Merge != DbMergeOp.Set ? " merge " + Merge.ToString() + (MergeCompare == null ? "" : "(" + MergeCompare + ")") : "");
#endif//DEBUG
    }

    public sealed class DbIndexDef
    {
        /// <summary>
        /// Name in the db. Generated names are deterministic: "IX_{table}_{members joined by _}", "UX_..." for unique (index names are schema
        /// global on PostgreSql, so they contain the table name), unless named in the attribute.
        /// </summary>
        public String Name { get; init; }
        public IReadOnlyList<DbIndexColumn> Columns { get; init; }
        public bool Unique { get; init; }
        public bool FullText { get; init; }
        public String Method { get; init; }
        public String Where { get; init; }
        public IReadOnlyList<String> Include { get; init; }

        /// <summary>
        /// Full text: the PostgreSql text search config / the MySql parser
        /// </summary>
        internal String Config;
        internal String Parser;
#if DEBUG
        /// <summary>
        /// Debug only: the index with its columns
        /// </summary>
        public override String ToString() => String.Concat(Unique ? "UNIQUE " : FullText ? "FULLTEXT " : "", Name, " (", String.Join(", ", Columns.Select(x => x.Column + (x.Descending ? " DESC" : "") + (x.PrefixLength > 0 ? "(" + x.PrefixLength.ToString() + ")" : ""))), ")",
            Method == null ? "" : " USING " + Method, Where == null ? "" : " WHERE " + Where);
#endif//DEBUG
    }

    public readonly record struct DbIndexColumn(String Column, bool Descending, int PrefixLength);


    /// <summary>
    /// Builds the definition of a table: type map + table options + provider refinement, with the definition time checks
    /// </summary>
    internal static class DbTableDefBuilder
    {
        static DbDefinitionException Fail(Type t, String member, String message) => new DbDefinitionException(message, t, member);

        [ThreadStatic] static String BuildFamily;

        /// <summary>
        /// 2 = a is the provider, 1 = a is the provider's family (DbProvider.Family), 0 = another provider
        /// </summary>
        static int ProviderScore(String a, String b) => DbProvider.Match(a, b, BuildFamily);

        static bool ProviderIs(String a, String b) => ProviderScore(a, b) > 0;

        static bool IsTimeOnly(Type t) => (Nullable.GetUnderlyingType(t) ?? t) == typeof(TimeOnly);

        /// <summary>
        /// The default expression of a ticks column with [DbDefault(Now)]: the dialect's conversion of its UTC time to ticks, in parentheses
        /// (MySql takes an expression default only in parentheses)
        /// </summary>
        static String TicksNow(DbDialect dialect)
        {
            var now = new DbFunctionNode { Function = DbSqlFunction.Now, Args = Array.Empty<DbExprNode>(), Type = new DbColumnType(DbTypeKind.DateTime, 0, 6) };
            var ticks = new DbFunctionNode { Function = DbSqlFunction.DateTimeToTicks, Args = [now], Type = new DbColumnType(DbTypeKind.Int64) };
            var w = new DbSqlWriter(dialect, 128);
            try
            {
                w.Append('(');
                dialect.WriteExpression(ref w, ticks);
                w.Append(')');
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        /// <summary>
        /// Build the definition (not interned, Id is 0)
        /// </summary>
        /// <param name="map">The row type map (validated)</param>
        /// <param name="r">The table reference</param>
        /// <param name="o">The per table options (null = none)</param>
        /// <param name="dialect">The dialect (type refinement, identifier rules, literals)</param>
        /// <param name="provider">The active provider name (provider specific attributes and options)</param>
        /// <param name="naming">The naming convention for columns without [DbColumn]</param>
        /// <param name="sensitive">DbParams.SensitiveColumns</param>
        /// <param name="family">The provider's family (DbProvider.Family: its attributes and options apply when the provider has none of its own)</param>
        public static DbTableDef Build(DbTypeMap map, DbTableRef r, DbTableOptions o, DbDialect dialect, String provider, DbNaming naming, IReadOnlyCollection<String> sensitive, String family = null)
        {
            var saved = BuildFamily;
            BuildFamily = family;
            try
            {
                return BuildCore(map, r, o, dialect, provider, naming, sensitive);
            }
            finally
            {
                BuildFamily = saved;
            }
        }

        static DbTableDef BuildCore(DbTypeMap map, DbTableRef r, DbTableOptions o, DbDialect dialect, String provider, DbNaming naming, IReadOnlyCollection<String> sensitive)
        {
            var t = map.Type;
            map.ThrowIfInvalid();
            var ms = map.Members;
            var cols = new DbColumnDef[ms.Count];
            var byMember = new DbColumnDef[ms.Count];
            DbColumnDef identity = null;
            DbColumnDef version = null;
            for (var i = 0; i < ms.Count; ++i)
            {
                var m = ms[i];
                var info = m.Info;
                var colAttr = (DbColumnAttribute)Attribute.GetCustomAttribute(info, typeof(DbColumnAttribute), true);
                var name = String.IsNullOrEmpty(colAttr?.Name) ? dialect.ApplyNaming(m.Column, naming) : colAttr.Name;
                dialect.ValidateIdentifier(name, "column");
                var wanted = m.DbType;
                DbTypeAttribute bestType = null;
                foreach (DbTypeAttribute ta in Attribute.GetCustomAttributes(info, typeof(DbTypeAttribute), true))
                    if (ta.Provider != null && ProviderScore(ta.Provider, provider) > (bestType == null ? 0 : ProviderScore(bestType.Provider, provider)))
                        bestType = ta;
                if (bestType != null)
                    wanted = bestType.SqlType != null ? new DbColumnType(DbTypeKind.Custom, Custom: bestType.SqlType) : wanted with { Kind = bestType.Kind };
                if (DbMapping.Problem(m) is { } problem)
                    throw Fail(t, m.Name, String.Concat("Member ", t.Name, ".", m.Name, " ", problem));
                // [DbRoundtrip]: the provider's type that gives back every value (unchanged for types that round trip anyway)
                var roundtrip = Attribute.IsDefined(info, typeof(DbRoundtripAttribute), true);
                if (roundtrip)
                    wanted = dialect.RoundtripType(m.Type, wanted);
                var type = dialect.MapType(m.Type, wanted);
                if (type.Kind == DbTypeKind.Default)
                    throw Fail(t, m.Name, String.Concat("Member ", t.Name, ".", m.Name, " of type ", m.Type.Name, " has no column type mapping (add [DbJson], [DbBlob], [DbType] or a converter)"));
                var form = m.Converter == null ? DbRoundtrip.Form(m.Type, type) : DbStoredForm.None;
                String computed = null;
                var stored = true;
                if (m.IsComputed)
                {
                    // own provider (2) > family (1) > "*" (0)
                    var best = -1;
                    foreach (DbComputedAttribute ca in Attribute.GetCustomAttributes(info, typeof(DbComputedAttribute), true))
                    {
                        var score = ca.Provider == "*" ? 0 : ProviderScore(ca.Provider, provider);
                        if ((score > 0 || ca.Provider == "*") && score > best)
                        {
                            best = score;
                            computed = ca.SqlExpression;
                            stored = ca.Stored;
                        }
                    }
                    if (computed == null)
                        throw new DbUsageException(String.Concat("Member ", t.Name, ".", m.Name, " has [DbComputed] but no expression for provider ", provider), DbUsageRule.MissingProviderVariant);
                }
                String defText = null;
                var defKind = DbDefaultKind.None;
                var dv = (DbDefaultValueAttribute)Attribute.GetCustomAttribute(info, typeof(DbDefaultValueAttribute), true);
                if (dv != null)
                    defText = RenderLiteral(dialect, form != DbStoredForm.None ? DbRoundtrip.StoredValue(dv.Value) : dv.Value);
                var rawDefaults = Attribute.GetCustomAttributes(info, typeof(DbDefaultAttribute), true);
                if (rawDefaults.Length > 0)
                {
                    var hasRaw = false;
                    String raw = null;
                    var rawScore = 0;
                    foreach (DbDefaultAttribute da in rawDefaults)
                    {
                        if (da.Provider == null)
                        {
                            defKind = da.Kind;
                            continue;
                        }
                        hasRaw = true;
                        var score = ProviderScore(da.Provider, provider);
                        if (score > 0 && score >= rawScore)
                        {
                            raw = da.SqlExpression;
                            rawScore = score;
                        }
                    }
                    if (raw != null)
                    {
                        defText = raw;
                        defKind = DbDefaultKind.None;
                    }
                    else if (hasRaw && defKind == DbDefaultKind.None)
                        throw new DbUsageException(String.Concat("Member ", t.Name, ".", m.Name, " has a raw [DbDefault] but no variant for provider ", provider), DbUsageRule.MissingProviderVariant);
                }
                if (form == DbStoredForm.Ticks && defKind == DbDefaultKind.Now)
                {
                    // a ticks column ([DbRoundtrip] on MySql / PostgreSql): the server's UTC time as ticks (an expression default, microseconds
                    // like the default of a date time column)
                    if (IsTimeOnly(m.Type))
                        throw Fail(t, m.Name, String.Concat("Member ", t.Name, ".", m.Name, ": [DbDefault(Now)] is for DateTime / DateTimeOffset members, not TimeOnly"));
                    defText = TicksNow(dialect);
                    defKind = DbDefaultKind.None;
                }
                var merge = (DbMergeAttribute)Attribute.GetCustomAttribute(info, typeof(DbMergeAttribute), true);
                var colComment = ((DbCommentAttribute)Attribute.GetCustomAttribute(info, typeof(DbCommentAttribute), true))?.Comment;
                var sens = (m.Flags & DbMemberFlags.Sensitive) != 0;
                if (!sens && sensitive != null)
                    foreach (var s in sensitive)
                        if (String.Equals(s, name, StringComparison.OrdinalIgnoreCase))
                            sens = true;
                var c = new DbColumnDef
                {
                    Name = name,
                    Member = m,
                    Type = type,
                    Nullable = m.IsNullable,
                    Identity = m.IsAutoIncrement,
                    Default = defText,
                    Computed = computed,
                    ComputedStored = stored,
                    Merge = merge?.Op ?? DbMergeOp.Set,
                    MergeCompare = merge?.CompareMember,
                    Comment = colComment,
                    DefaultKind = defKind,
                    MergeIgnoreDefault = merge?.IgnoreDefault ?? true,
                    Sensitive = sens,
                    Ordinal = i,
                    ClrDefault = m.UnderlyingType.IsValueType ? Activator.CreateInstance(m.UnderlyingType) : null,
                }.Storage(roundtrip);
                cols[i] = c;
                byMember[m.Index] = c;
                if (c.Identity)
                    identity = c;
                if (m.IsVersion)
                    version = c;
            }
            // merge compare members
            foreach (var c in cols)
            {
                if (c.MergeCompare == null)
                    continue;
                var cm = map.Find(c.MergeCompare);
                if (cm == null)
                    throw Fail(t, c.Member.Name, String.Concat("Member ", t.Name, ".", c.Member.Name, ": [DbMerge] compare member \"", c.MergeCompare, "\" is not a mapped member"));
                c.MergeCompareColumn = byMember[cm.Index];
            }
            var pk = new DbColumnDef[map.Key.Count];
            for (var i = 0; i < pk.Length; ++i)
                pk[i] = byMember[map.Key[i].Index];

            // indices
            var indices = new List<DbIndexDef>();
            var tableName = r.Name;
            var tattrs = map.TableAttributes;
            foreach (var a in tattrs)
            {
                switch (a)
                {
                    case DbIndexAttribute ia when ia.Members != null:
                        indices.Add(ClassIndex(map, byMember, tableName, ia.Name, ia.Members, ia.Unique, false, ia.Method, ia.Where, ia.Include, null, null));
                        break;
                    case DbUniqueAttribute ua when ua.Members != null:
                        indices.Add(ClassIndex(map, byMember, tableName, ua.Name, ua.Members, true, false, null, null, null, null, null));
                        break;
                    case DbFullTextAttribute fa when fa.Members != null && fa.Members.Length > 0:
                        indices.Add(ClassIndex(map, byMember, tableName, fa.Name, fa.Members, false, true, null, null, null, fa.Config, fa.Parser));
                        break;
                }
            }
            // member level, grouped by name
            var groups = new Dictionary<String, List<(int Order, int Seq, DbColumnDef Col, bool Desc, DbIndexAttribute Attr, bool Unique, bool FullText, DbFullTextAttribute Ft)>>(StringComparer.OrdinalIgnoreCase);
            var groupOrder = new List<String>();
            var seq = 0;
            foreach (var m in ms)
            {
                var col = byMember[m.Index];
                foreach (Attribute a in Attribute.GetCustomAttributes(m.Info, true))
                {
                    String name;
                    switch (a)
                    {
                        case DbIndexAttribute ia:
                            name = ia.Name ?? String.Concat(ia.Unique ? "UX_" : "IX_", tableName, "_", m.Name);
                            Add(name, (ia.Order, seq++, col, ia.Descending, ia, ia.Unique, false, null));
                            break;
                        case DbUniqueAttribute ua:
                            name = ua.Name ?? String.Concat("UX_", tableName, "_", m.Name);
                            Add(name, (0, seq++, col, false, null, true, false, null));
                            break;
                        case DbFullTextAttribute fa:
                            Add(fa.Name, (0, seq++, col, false, null, false, true, fa));
                            break;
                    }
                }
            }
            void Add(String name, (int, int, DbColumnDef, bool, DbIndexAttribute, bool, bool, DbFullTextAttribute) e)
            {
                if (!groups.TryGetValue(name, out var l))
                {
                    groups[name] = l = new();
                    groupOrder.Add(name);
                }
                l.Add(e);
            }
            foreach (var name in groupOrder)
            {
                var l = groups[name];
                l.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.Seq.CompareTo(b.Seq));
                var ic = new DbIndexColumn[l.Count];
                var unique = false;
                var ft = false;
                String method = null, where = null, config = null, parser = null;
                List<String> include = null;
                for (var i = 0; i < l.Count; ++i)
                {
                    var e = l[i];
                    ic[i] = new DbIndexColumn(e.Col.Name, e.Desc, 0);
                    unique |= e.Unique;
                    ft |= e.FullText;
                    method ??= e.Attr?.Method;
                    where ??= e.Attr?.Where;
                    config ??= e.Ft?.Config;
                    parser ??= e.Ft?.Parser;
                    if (e.Attr?.Include != null)
                        foreach (var inc in e.Attr.Include)
                            (include ??= new()).Add(Column(map, byMember, inc, t).Name);
                }
                indices.Add(new DbIndexDef { Name = name, Columns = ic, Unique = unique, FullText = ft, Method = method, Where = where, Include = include, Config = config, Parser = parser });
            }
            if (o != null)
            {
                if (o.NoIndices != null)
                    indices.RemoveAll(x => o.NoIndices.Contains(x.Name, StringComparer.OrdinalIgnoreCase));
                if (o.Indices != null)
                    foreach (var (n, u, mem) in o.Indices)
                        indices.Add(ClassIndex(map, byMember, tableName, n, mem, u, false, null, null, null, null, null));
            }
            var seenIx = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            foreach (var ix in indices)
            {
                dialect.ValidateIdentifier(ix.Name, "index");
                if (!seenIx.Add(ix.Name))
                    throw Fail(t, null, String.Concat("Table ", tableName, ": two indices are named \"", ix.Name, "\""));
                foreach (var x in ix.Columns)
                    foreach (var c in cols)
                        if (c.Name == x.Column && c.Member.Converter is IDbCodec { Opaque: true } codec)
                            throw Fail(t, c.Member.Name, String.Concat("Member ", t.Name, ".", c.Member.Name, " is in the index ", ix.Name, " but stored as ", codec.Format, ": such bytes can't be compared (an indexed binary member: [DbBinary(Compressor = null)])"));
            }

            // partitioning
            DbPartitioning part = null;
            foreach (var a in tattrs)
                if (a is DbPartitionAttribute pa)
                    part = pa.Create();
            if (o?.Partitioning != null)
                part = o.Partitioning;
            if (part is DbNoPartitioning)
                part = null;
            String partNote = null;
            if (part is DbKeyPartitioning kp)
            {
                // ByKey: the members (empty = the primary key) and the count (0 = one per partition location) are resolved here, so the
                // definition (and its interning key) holds what is created
                IReadOnlyList<String> km = kp.Members;
                if (km.Count == 0)
                {
                    if (pk.Length == 0)
                        throw Fail(t, null, String.Concat("Table ", tableName, ": key partitioning on the primary key needs a primary key"));
                    var l = new String[pk.Length];
                    for (var i = 0; i < l.Length; ++i)
                        l[i] = pk[i].Member.Name;
                    km = l;
                }
                var locs = o?.PartitionLocations ?? dialect.DefaultPartitionLocations;
                var count = kp.Count > 0 ? kp.Count : (locs?.Count ?? 0);
                if (!dialect.KeyPartitioning)
                {
                    partNote = String.Concat("Table ", tableName, " of ", t.Name, ": ", provider ?? "this provider", " has no key / hash partitioning, the table is created unpartitioned");
                    part = null;
                }
                else if (count < 2)
                    part = null;
                else
                    part = new DbKeyPartitioning(km, count) { Scheme = kp.Scheme };
                // the member rules are checked even when the provider drops the partitioning (a row type is shared across providers)
                foreach (var pm in km)
                {
                    var m = map.Find(pm) ?? throw Fail(t, pm, String.Concat("Table ", tableName, ": partition member \"", pm, "\" is not a mapped member of ", t.Name));
                    var col = byMember[m.Index];
                    if (Array.IndexOf(pk, col) < 0)
                        throw Fail(t, m.Name, String.Concat("Table ", tableName, ": the key partition member ", m.Name, " must be part of the primary key (MySql and PostgreSql require every unique key to contain the partition columns)"));
                    foreach (var ix in indices)
                    {
                        if (!ix.Unique)
                            continue;
                        var found = false;
                        foreach (var x in ix.Columns)
                            found |= x.Column == col.Name;
                        if (!found)
                            throw Fail(t, m.Name, String.Concat("Table ", tableName, ": the unique index ", ix.Name, " must contain the key partition member ", m.Name, " (MySql and PostgreSql require every unique key to contain the partition columns)"));
                    }
                }
            }
            else if (part != null)
            {
                foreach (var pm in part.Members)
                {
                    var m = map.Find(pm) ?? throw Fail(t, pm, String.Concat("Table ", tableName, ": partition member \"", pm, "\" is not a mapped member of ", t.Name));
                    var col = byMember[m.Index];
                    if (Array.IndexOf(pk, col) < 0)
                        throw Fail(t, m.Name, String.Concat("Table ", tableName, ": the partition member ", m.Name, " must be part of the primary key (MySql and PostgreSql require every unique key to contain the partition columns)"));
                    foreach (var ix in indices)
                    {
                        if (!ix.Unique)
                            continue;
                        var found = false;
                        foreach (var x in ix.Columns)
                            found |= x.Column == col.Name;
                        if (!found)
                            throw Fail(t, m.Name, String.Concat("Table ", tableName, ": the unique index ", ix.Name, " must contain the partition member ", m.Name));
                    }
                    if (part is DbRangePartitioning rp)
                    {
                        var ut = m.UnderlyingType;
                        if (rp.Interval != null && ut != typeof(DateTime) && ut != typeof(DateOnly) && ut != typeof(DateTimeOffset))
                            throw Fail(t, m.Name, String.Concat("Table ", tableName, ": time partitioning needs a DateTime / DateOnly member, ", m.Name, " is ", m.Type.Name));
                        if (rp.Interval == null && !DbMapping.IsInteger(ut))
                            throw Fail(t, m.Name, String.Concat("Table ", tableName, ": step partitioning needs an integer member, ", m.Name, " is ", m.Type.Name));
                    }
                }
            }

            // options and comment
            var opts = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
            String comment = null;
            foreach (var a in tattrs)
            {
                if (a is DbProviderOptionAttribute po && ProviderIs(po.Provider, provider))
                    opts[po.Option] = po.Value;
                else if (a is DbCommentAttribute ca)
                    comment = ca.Comment;
            }
            if (o?.ProviderOptions != null)
                foreach (var (p, k, v) in o.ProviderOptions)
                    if (ProviderIs(p, provider) && k != null)
                        opts[k] = v;
            if (o?.Comment != null)
                comment = o.Comment;

            IReadOnlyList<DbColumnDef> upsertTarget = null;
            foreach (var a in tattrs)
                if (a is DbUpsertTargetAttribute ut && ut.Members != null)
                {
                    var l = new DbColumnDef[ut.Members.Length];
                    for (var i = 0; i < l.Length; ++i)
                        l[i] = Column(map, byMember, ut.Members[i], t);
                    upsertTarget = l;
                }

            var def = new DbTableDef
            {
                Ref = r,
                Role = o?.Role ?? DbTableRole.Table,
                RowType = t,
                Columns = cols,
                PrimaryKey = pk,
                Indices = indices,
                Partitioning = part,
                PartitionLocations = o?.PartitionLocations,
                PartitionNote = partNote,
                Options = opts,
                Comment = comment,
                Map = map,
                ByMember = byMember,
                Identity = identity,
                Version = version,
                Dialect = dialect,
                UpsertTarget = upsertTarget,
                AllowMissingColumns = o?.AllowMissingColumns ?? false,
                Policy = o?.Policy,
            };
            def.JsonIndices = DbJsonIndexDef.Of(def);
            def.Key = MakeKey(def, o);
            return def;
        }

        static DbColumnDef Column(DbTypeMap map, DbColumnDef[] byMember, String member, Type t)
        {
            var m = map.Find(member) ?? throw Fail(t, member, String.Concat("Type ", t.Name, ": \"", member, "\" is not a mapped member"));
            return byMember[m.Index];
        }

        static DbIndexDef ClassIndex(DbTypeMap map, DbColumnDef[] byMember, String table, String name, String[] members, bool unique, bool fullText, String method, String where, String[] include, String config, String parser)
        {
            var t = map.Type;
            var cols = new DbIndexColumn[members.Length];
            var defName = new StringBuilder(unique ? "UX_" : "IX_").Append(table);
            for (var i = 0; i < members.Length; ++i)
            {
                var s = members[i]?.Trim() ?? "";
                var desc = s.StartsWith('-');
                if (desc)
                    s = s.Substring(1);
                var prefix = 0;
                var p = s.IndexOf('(');
                if (p > 0 && s.EndsWith(')'))
                {
                    int.TryParse(s.AsSpan(p + 1, s.Length - p - 2), out prefix);
                    s = s.Substring(0, p);
                }
                var m = map.Find(s) ?? throw Fail(t, s, String.Concat("Type ", t.Name, ": index ", name ?? "", " member \"", s, "\" is not a mapped member"));
                cols[i] = new DbIndexColumn(byMember[m.Index].Name, desc, prefix);
                defName.Append('_').Append(m.Name);
            }
            List<String> inc = null;
            if (include != null)
                foreach (var x in include)
                    (inc ??= new()).Add(Column(map, byMember, x, t).Name);
            return new DbIndexDef { Name = name ?? defName.ToString(), Columns = cols, Unique = unique, FullText = fullText, Method = method, Where = where, Include = inc, Config = config, Parser = parser };
        }

        static String RenderLiteral(DbDialect d, Object value)
        {
            if (value != null && value.GetType().IsEnum)
                value = Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), System.Globalization.CultureInfo.InvariantCulture);
            var w = new DbSqlWriter(d, 64);
            try
            {
                d.Literal(ref w, value);
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        static String MakeKey(DbTableDef d, DbTableOptions o)
        {
            var sb = new StringBuilder(256);
            sb.Append(d.RowType.AssemblyQualifiedName).Append('|').Append(d.Ref.Schema).Append('|').Append(d.Ref.Name).Append('|').Append(d.Role).Append('|');
            foreach (var ix in d.Indices)
            {
                sb.Append(ix.Name).Append(ix.Unique ? "!" : "").Append('(');
                foreach (var c in ix.Columns)
                    sb.Append(c.Column).Append(c.Descending ? "-" : "").Append(',');
                sb.Append(')');
            }
            sb.Append('|').Append(d.Partitioning?.Key).Append('|');
            if (d.PartitionLocations != null)
                sb.AppendJoin(",", d.PartitionLocations);
            sb.Append('|');
            foreach (var kv in d.Options)
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append(';');
            sb.Append('|').Append(d.Comment).Append('|').Append(d.AllowMissingColumns).Append('|').Append(d.Policy == null ? "" : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(d.Policy).ToString());
            return sb.ToString();
        }
    }
}
