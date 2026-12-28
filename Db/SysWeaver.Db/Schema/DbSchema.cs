using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    #region Actual state (from the catalog)

    /// <summary>
    /// A table as it exists in the db, read from the catalog (never from the table itself) and normalized to provider neutral types
    /// (so "int(11)" vs "int", "character varying(64)" vs "varchar(64)", MariaDB vs MySql JSON etc. compare equal where they should).
    ///
    /// Returned by <see cref="DbCatalog.GetTableAsync"/> (inspection, debug api, dynamic tables) and used by EnsureAsync for validation.
    /// Reading it is cheap and lock free on both dbs: information_schema / pg_catalog only, no SHOW CREATE TABLE, no table access.
    /// </summary>
    public sealed class DbTableInfo
    {
        public DbTableRef Ref { get; init; }
        public DbTableKind Kind { get; init; }
        public IReadOnlyList<DbColumnInfo> Columns { get; init; }
        public IReadOnlyList<String> PrimaryKey { get; init; }
        public IReadOnlyList<DbIndexInfo> Indices { get; init; }
        public DbPartitionState Partitioning { get; init; }
        /// <summary>
        /// Provider options (MySql: ENGINE, ROW_FORMAT, COMPRESSION, KEY_BLOCK_SIZE, charset / collation; PostgreSql: storage parameters, tablespace, access method)
        /// </summary>
        public IReadOnlyDictionary<String, String> Options { get; init; }
        public String Comment { get; init; }
        public DateTime? Created { get; init; }

        /// <summary>
        /// Approximate size, null unless requested (DbCatalog.GetTableAsync(..., stats: true)).
        /// From information_schema.TABLES / pg_class.reltuples: estimates, never COUNT(*).
        /// MySql note: with innodb_stats_on_metadata=ON (not the default) reading these refreshes statistics, the reader warns once if it's on.
        /// </summary>
        public DbTableStats Stats { get; init; }

        /// <summary>
        /// The table has triggers (SQL Server: OUTPUT needs OUTPUT ... INTO a table variable then; COPY / bulk loaders fire or skip them per provider:
        /// reported by ensure so a bulk path never silently skips trigger logic)
        /// </summary>
        public bool HasTriggers { get; init; }

        /// <summary>
        /// Find a column by name (case insensitive on MySql, exact on PostgreSql), null if missing
        /// </summary>
        public DbColumnInfo Column(ReadOnlySpan<char> name)
        {
            var cs = Columns;
            if (cs == null)
                return null;
            var c = cs.Count;
            for (var i = 0; i < c; ++i)
                if (name.SequenceEqual(cs[i].Name.AsSpan()))
                    return cs[i];
            if (IsOrdinalNames)
                return null;
            for (var i = 0; i < c; ++i)
                if (name.Equals(cs[i].Name.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return cs[i];
            return null;
        }

        /// <summary>
        /// Column names compare exactly (PostgreSql: quoted identifiers are case sensitive); false = case insensitive (MySql)
        /// </summary>
        internal bool IsOrdinalNames => Ref?.Quoted != null && Ref.Quoted.Length > 0 && Ref.Quoted[0] == '"';

        /// <summary>
        /// Readable multi line description (columns with types, keys, indices, partitions), ex for the debug api / logging.
        /// </summary>
        public String ToText()
        {
            var sb = new System.Text.StringBuilder(512);
            sb.Append(Kind.ToString()).Append(' ').Append(Ref?.Quoted);
            if (!String.IsNullOrEmpty(Comment))
                sb.Append(" -- ").Append(Comment);
            sb.Append("\r\n");
            if (Columns != null)
                foreach (var c in Columns)
                {
                    sb.Append("  ").Append(c.Name).Append(' ').Append(c.RawType).Append(" [").Append(c.Type.ToText()).Append(']');
                    sb.Append(c.Nullable ? " NULL" : " NOT NULL");
                    if (c.Identity)
                        sb.Append(" IDENTITY");
                    if (c.PrimaryKey)
                        sb.Append(" PK");
                    if (c.Default != null)
                        sb.Append(" DEFAULT ").Append(c.Default);
                    if (c.Computed != null)
                        sb.Append(" AS ").Append(c.Computed);
                    if (c.Collation != null)
                        sb.Append(" COLLATE ").Append(c.Collation);
                    if (!String.IsNullOrEmpty(c.Comment))
                        sb.Append(" -- ").Append(c.Comment);
                    sb.Append("\r\n");
                }
            if (PrimaryKey != null && PrimaryKey.Count > 0)
                sb.Append("  PRIMARY KEY (").AppendJoin(", ", PrimaryKey).Append(")\r\n");
            if (Indices != null)
                foreach (var ix in Indices)
                {
                    if (ix.Primary)
                        continue;
                    sb.Append("  ").Append(ix.Unique ? "UNIQUE " : ix.FullText ? "FULLTEXT " : "").Append("INDEX ").Append(ix.Name).Append(" (");
                    for (var i = 0; i < ix.Columns.Count; ++i)
                    {
                        if (i > 0)
                            sb.Append(", ");
                        var x = ix.Columns[i];
                        sb.Append(x.Column);
                        if (x.PrefixLength > 0)
                            sb.Append('(').Append(x.PrefixLength).Append(')');
                        if (x.Descending)
                            sb.Append(" DESC");
                    }
                    sb.Append(')');
                    if (ix.Method != null)
                        sb.Append(" USING ").Append(ix.Method);
                    if (ix.Where != null)
                        sb.Append(" WHERE ").Append(ix.Where);
                    sb.Append("\r\n");
                }
            var p = Partitioning;
            if (p != null && p.Partitions != null && p.Partitions.Count > 0)
            {
                sb.Append("  PARTITION BY ").Append(p.Kind.ToString()).Append(" (").Append(p.Expression).Append(")\r\n");
                foreach (var x in p.Partitions)
                {
                    sb.Append("    ").Append(x.Name);
                    if (x.Bound != null)
                        sb.Append(' ').Append(x.Bound);
                    if (x.IsOverflow)
                        sb.Append(" (overflow)");
                    sb.Append("\r\n");
                }
            }
            if (Options != null && Options.Count > 0)
            {
                sb.Append("  OPTIONS");
                foreach (var kv in Options)
                    sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
                sb.Append("\r\n");
            }
            if (Stats != null)
                sb.Append("  ~").Append(Stats.ApproxRows).Append(" rows, ").Append(Stats.DataBytes).Append(" data bytes, ").Append(Stats.IndexBytes).Append(" index bytes\r\n");
            if (HasTriggers)
                sb.Append("  (has triggers)\r\n");
            return sb.ToString();
        }

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToText()
        /// </summary>
        public override String ToString() => ToText();
#endif//DEBUG

        /// <summary>
        /// A CREATE TABLE statement that recreates this table (generated from the info, not SHOW CREATE TABLE)
        /// </summary>
        public String ToCreateSql()
        {
            var q = IsOrdinalNames ? '"' : '`';
            var sb = new System.Text.StringBuilder(512);
            //  (SQL Server: [name], the indices are statements of their own as in PostgreSql)
            var brackets = Ref?.Quoted != null && Ref.Quoted.StartsWith('[');
            if (brackets)
                q = '"';
            void Name(String n)
            {
                if (brackets)
                    sb.Append('[').Append(n?.Replace("]", "]]")).Append(']');
                else
                    sb.Append(q).Append(n?.Replace(q.ToString(), new String(q, 2))).Append(q);
            }
            void Cols(DbIndexInfo ix, bool prefix)
            {
                for (var i = 0; i < ix.Columns.Count; ++i)
                {
                    if (i > 0)
                        sb.Append(", ");
                    var x = ix.Columns[i];
                    if (x.Column != null && x.Column.StartsWith('('))
                        sb.Append(x.Column);
                    else
                        Name(x.Column);
                    if (prefix && x.PrefixLength > 0)
                        sb.Append('(').Append(x.PrefixLength).Append(')');
                    if (x.Descending)
                        sb.Append(" DESC");
                }
            }
            sb.Append("CREATE TABLE ").Append(Ref?.Quoted).Append(" (");
            var first = true;
            if (Columns != null)
                foreach (var c in Columns)
                {
                    sb.Append(first ? "\r\n  " : ",\r\n  ");
                    first = false;
                    Name(c.Name);
                    sb.Append(' ').Append(c.RawType);
                    if (c.Computed != null)
                    {
                        sb.Append(" AS (").Append(c.Computed).Append(')');
                        continue;
                    }
                    sb.Append(c.Nullable ? " NULL" : " NOT NULL");
                    if (c.Default != null)
                        sb.Append(" DEFAULT ").Append(c.Default);
                    if (c.Identity && q == '`')
                        sb.Append(" AUTO_INCREMENT");
                    if (c.Identity && brackets)
                        sb.Append(" IDENTITY");
                }
            if (PrimaryKey != null && PrimaryKey.Count > 0)
            {
                sb.Append(",\r\n  PRIMARY KEY (");
                for (var i = 0; i < PrimaryKey.Count; ++i)
                {
                    if (i > 0)
                        sb.Append(", ");
                    Name(PrimaryKey[i]);
                }
                sb.Append(')');
            }
            if (Indices != null && q == '`')
                foreach (var ix in Indices)
                {
                    if (ix.Primary)
                        continue;
                    sb.Append(",\r\n  ").Append(ix.Unique ? "UNIQUE KEY " : ix.FullText ? "FULLTEXT KEY " : "KEY ");
                    Name(ix.Name);
                    sb.Append(" (");
                    Cols(ix, true);
                    sb.Append(')');
                }
            sb.Append("\r\n)");
            if (!String.IsNullOrEmpty(Comment) && q == '`')
                sb.Append(" COMMENT='").Append(Comment.Replace("'", "''")).Append('\'');
            if (Indices != null && q == '"')
                foreach (var ix in Indices)
                {
                    if (ix.Primary)
                        continue;
                    sb.Append(";\r\n").Append(ix.Unique ? "CREATE UNIQUE INDEX " : "CREATE INDEX ");
                    Name(ix.Name);
                    sb.Append(" ON ").Append(Ref?.Quoted).Append(" (");
                    Cols(ix, false);
                    sb.Append(')');
                }
            return sb.ToString();
        }
    }

    public enum DbTableKind
    {
        Table,
        PartitionedTable,
        View,
        /// <summary>
        /// PostgreSql: a partition (child table) of a partitioned table
        /// </summary>
        Partition,
        MaterializedView,
        /// <summary>
        /// MariaDB WITH SYSTEM VERSIONING
        /// </summary>
        SystemVersioned,
        Other,
    }

    public sealed class DbTableStats
    {
        public long ApproxRows { get; init; }
        public long DataBytes { get; init; }
        public long IndexBytes { get; init; }
        public DateTime? Updated { get; init; }
    }

    public sealed class DbColumnInfo
    {
        public String Name { get; init; }
        public int Ordinal { get; init; }
        /// <summary>
        /// Raw type text from the catalog (for messages), ex: "varchar(64)"
        /// </summary>
        public String RawType { get; init; }
        /// <summary>
        /// Normalized type (null kind = unknown / custom)
        /// </summary>
        public DbColumnType Type { get; init; }
        public bool Nullable { get; init; }
        public bool Identity { get; init; }
        public bool PrimaryKey { get; init; }
        public String Default { get; init; }
        /// <summary>
        /// Name of the default constraint where defaults are named objects (SQL Server DF_...: must be dropped before the column changes)
        /// </summary>
        public String DefaultName { get; init; }
        public String Computed { get; init; }
        public String CharSet { get; init; }
        public String Collation { get; init; }
        public String Comment { get; init; }
        /// <summary>
        /// The natural CLR type to read this column as (dynamic tables, TableData), ex: BINARY(16) -> Byte[] (or Guid if declared so by a converter)
        /// </summary>
        public Type ClrType { get; init; }
    }

    public sealed class DbIndexInfo
    {
        public String Name { get; init; }
        public IReadOnlyList<DbIndexColumn> Columns { get; init; }
        public bool Unique { get; init; }
        public bool Primary { get; init; }
        public bool FullText { get; init; }
        /// <summary>
        /// The table's rows are stored in this index order (InnoDB: always the primary key; SQL Server: the clustered index)
        /// </summary>
        public bool Clustered { get; init; }
        public String Method { get; init; }
        public String Where { get; init; }
    }

    #endregion//Actual state (from the catalog)


    /// <summary>
    /// Reads the actual state of tables (provider implemented).
    /// Batch oriented: one call reads all requested tables of a schema with ~4 catalog queries in total
    /// (MySql: information_schema.TABLES, COLUMNS, STATISTICS, PARTITIONS; PostgreSql: pg_class / pg_attribute / pg_index / pg_partitioned_table / pg_inherits),
    /// instead of SHOW CREATE TABLE parsing (which broke on DECIMAL(10,2)) and ~6 round trips per table.
    /// </summary>
    /// <remarks>
    /// Lifetime: one per provider (<c>DbProvider.SchemaReader</c>), stateless and thread safe; it runs on a session passed in, so it uses a
    /// pooled connection like any other statement. It only reads the catalog views: no table access, no metadata locks, no statistics refresh
    /// unless asked. Used by ensure / adoption, <c>db.Catalog</c> and the partition maintenance; application code uses those instead.
    /// </remarks>
    public abstract class DbSchemaReader
    {
        /// <summary>
        /// Read tables, missing tables are absent from the result. Statistics (row estimates, data / index sizes, also per partition) are
        /// selected ONLY when stats is true: reading them can be expensive or refresh them (MySql TABLE_ROWS / DATA_LENGTH). Table names are
        /// matched with the server's rules (MySql with lower_case_table_names != 0: OrdinalIgnoreCase for schemas and tables).
        /// </summary>
        public abstract ValueTask<IReadOnlyDictionary<String, DbTableInfo>> ReadAsync(DbSession s, String schema, IReadOnlyCollection<String> tables, bool stats, CancellationToken ct);

        /// <summary>
        /// List the tables of a schema (optionally filtered by a LIKE pattern); statistics only when asked, like <see cref="ReadAsync"/>.
        /// </summary>
        public abstract ValueTask<IReadOnlyList<DbTableSummary>> ListTablesAsync(DbSession s, String schema, String likePattern, bool stats, CancellationToken ct);

        /// <summary>
        /// List the schemas visible to the connected user.
        /// </summary>
        public abstract ValueTask<IReadOnlyList<DbSchemaSummary>> ListSchemasAsync(DbSession s, CancellationToken ct);

        /// <summary>
        /// PostgreSql: databases on the server (pg_database). MySql: same as schemas (a MySql "database" is a schema).
        /// </summary>
        public abstract ValueTask<IReadOnlyList<String>> ListDatabasesAsync(DbSession s, CancellationToken ct);
    }


    /// <summary>
    /// What EnsureAsync may do to the database.
    ///
    /// THE RULE: by default an EXISTING table is never changed. Not a column, not an index, not an option, not a partition.
    /// Existing tables are only read from the catalog and checked for compatibility with the code (can the code read and write it?).
    /// Reason: production has 15+ TB of tables where any ALTER can run for hours. Changing an existing table is always an explicit decision:
    /// a policy that allows it (development) or running the generated script by hand (production).
    ///
    /// Missing schemas / tables are created (cheap, can't hurt existing data) unless the policy or DbParams.ReadOnly says otherwise.
    /// </summary>
    /// <remarks>
    /// Lifetime: an immutable settings object (init only properties), create one per use or keep one in a static field; it is passed to
    /// <c>EnsureAsync(policy, ...)</c> (always the FIRST argument), set as <c>DbParams.SchemaPolicy</c> for the database default, or per table in
    /// <see cref="DbTableOptions.Policy"/>. Thread safe. The presets are <see cref="Default"/> (production), <see cref="Migrate"/> (development)
    /// and <see cref="ReportOnly"/> (look, never touch); build your own with object initializers, e.g.
    /// <c>new DbSchemaPolicy { AddColumns = true }</c>. A policy that can alter existing tables (<see cref="AltersExisting"/>) logs a startup
    /// warning. The outcome of applying a policy is a <see cref="DbSchemaReport"/>.
    /// </remarks>
    public sealed class DbSchemaPolicy
    {
        /// <summary>
        /// The default everywhere: create missing schemas and tables, never touch existing tables, report differences.
        /// Incompatible differences (the code can't work with the table) are errors, the rest are warnings / info.
        /// </summary>
        public static readonly DbSchemaPolicy Default = new DbSchemaPolicy();

        /// <summary>
        /// Never change anything, not even create (used by ValidateAsync). A read only Database (DbParams.ReadOnly) / DbTableRole.ReadOnly table
        /// is stricter on its own, whatever the policy: nothing is created or changed, and a missing table, a missing column or a Lossy type throws
        /// <see cref="DbSchemaException"/>.
        /// </summary>
        public static readonly DbSchemaPolicy ReportOnly = new DbSchemaPolicy { CreateSchema = false, CreateTables = false, ConvertBinaryHeaders = false };

        /// <summary>
        /// Create missing schemas and tables, add missing columns and indices; never alter, widen or drop anything (the old
        /// DbSimpleStack InitTable / ValidateTable without its column changes). NOT NULL columns without a default are added to tables with rows
        /// where the server fills them (AddNotNullWithImplicitDefault: MySql, MariaDB), else they need a default.
        /// </summary>
        public static readonly DbSchemaPolicy AddMissing = new DbSchemaPolicy { AddColumns = true, AddIndices = true, AddNotNullWithImplicitDefault = true };

        /// <summary>
        /// Treat every Lossy difference as an Error (default: only on key columns)
        /// </summary>
        public bool LossyIsError { get; init; }

        /// <summary>
        /// Opt in for development databases: also add missing columns / indices, widen columns, apply table options and comments,
        /// partition empty tables. Still never drops anything and never rebuilds tables bigger than MaxRowsForRebuild.
        /// </summary>
        public static readonly DbSchemaPolicy Migrate = new DbSchemaPolicy
        {
            AddColumns = true, WidenColumns = true, RenameColumns = true, RenameTables = true, AddIndices = true, FixIndices = true, TableOptions = true, Comments = true, Partition = DbFixLevel.WhenEmpty,
        };

        /// <summary>
        /// Create a missing schema (MySql: database). Default true.
        /// </summary>
        public bool CreateSchema { get; init; } = true;
        /// <summary>
        /// Create missing tables (only ones the catalog reported missing: <c>CREATE TABLE</c> is never sent for an existing table). Default true.
        /// </summary>
        public bool CreateTables { get; init; } = true;

        // Everything below changes EXISTING tables: all off by default.

        /// <summary>
        /// Add missing columns (NOT NULL columns need a [DbDefaultValue] / [DbDefault] when the table has rows, else it's an error with a clear message).
        /// Uses ALGORITHM=INSTANT on MySql 8.0.29+ when possible, refuses (reports) when the server would copy the table and the table is above MaxRowsForRebuild.
        /// </summary>
        public bool AddColumns { get; init; }
        /// <summary>
        /// With AddColumns: add a NOT NULL column without a default to a table with rows where the server fills the existing rows with the
        /// type's implicit value (DbCapabilities.AddColumnImplicitDefault: MySql, MariaDB fill 0, '', false; a DATETIME fails in strict mode),
        /// like the old DbSimpleStack ValidateTable. Elsewhere such a column is still refused. Default false (AddMissing: true).
        /// </summary>
        public bool AddNotNullWithImplicitDefault { get; init; }
        /// <summary>
        /// Change a column to a wider type (longer string, bigger int), never loses data. Most widenings COPY the table (MySql: a VARCHAR growing
        /// past 255 bytes, any int widening; PostgreSql: most type changes), those are FixRebuilds and obey MaxRowsForRebuild
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "the table is rebuilt")]
        public bool WidenColumns { get; init; }
        /// <summary>
        /// Any other column change (narrowing, type change, nullability), may fail or lose data
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "the table is rebuilt")]
        public bool AlterColumns { get; init; }
        /// <summary>
        /// Drop columns that exist in the db but not in code (data loss!)
        /// </summary>
        public bool DropColumns { get; init; }
        /// <summary>
        /// Add declared indices that are missing (a missing UNIQUE index is always an Error whatever this says: upserts depend on it).
        /// </summary>
        public bool AddIndices { get; init; }
        /// <summary>
        /// Recreate indices whose definition differs (columns, order, uniqueness; composite indices are compared column by column, not by name only)
        /// </summary>
        public bool FixIndices { get; init; }
        /// <summary>
        /// Drop indices that are not declared in code
        /// </summary>
        public bool DropIndices { get; init; }
        /// <summary>
        /// Replace a primary key that differs from the declared one (rebuilds the table: subject to MaxRowsForRebuild).
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "the table is rebuilt")]
        public bool FixPrimaryKey { get; init; }
        /// <summary>
        /// Apply table options (row format, compression, engine, ...) that differ.
        /// </summary>
        public bool TableOptions { get; init; }
        /// <summary>
        /// Apply table / column comments that differ (not on SQLite: no comments).
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no comments")]
        public bool Comments { get; init; }
        /// <summary>
        /// Apply [DbRenamedFrom] renames (RENAME COLUMN / RENAME TABLE: metadata only on MySql 8+ and PostgreSql). Off: the member is adopted
        /// onto the old column and the rename is reported.
        /// </summary>
        public bool RenameColumns { get; init; }
        /// <summary>
        /// Apply [DbRenamedFrom] table renames (see <see cref="RenameColumns"/>).
        /// </summary>
        public bool RenameTables { get; init; }
        /// <summary>
        /// Re-create code owned routines (DbRoutine) whose body changed. Missing routines are created when CreateTables is on.
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no stored routines")]
        public bool Routines { get; init; }
        /// <summary>
        /// Partitioning changes of existing tables: Never / when the table is empty (decided by an exact probe, SELECT 1 ... LIMIT 1, never by
        /// estimates) / always (rebuilds the table: can take hours).
        /// Partition MAINTENANCE (adding future ranges, dropping expired ones) is separate, see <see cref="DbPartitionMaintenance"/>, and is also opt in.
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no partitioning")]
        public DbFixLevel Partition { get; init; } = DbFixLevel.Never;
        /// <summary>
        /// Never apply a fix that rebuilds / copies a table with more rows than this (estimate), report it with the SQL instead.
        /// long.MaxValue = no limit, 0 = never rebuild (every rebuilding fix is reported, not run).
        /// </summary>
        public long MaxRowsForRebuild { get; init; } = 1_000_000;
        /// <summary>
        /// Throw <see cref="DbSchemaException"/> (with the report) if any incompatibility (Error) remains (default true: a table the code can't use is a startup failure, not a runtime surprise)
        /// </summary>
        public bool ThrowOnError { get; init; } = true;
        /// <summary>
        /// Build the report and the fix script but don't execute anything. A dry run never marks a table as ensured (the next EnsureAsync with
        /// a real policy reads the catalog again).
        /// </summary>
        public bool DryRun { get; init; }

        /// <summary>
        /// Command timeout for every DDL statement ensure executes (CREATE, ALTER, rebuilds), in seconds, 0 = none (a primary key rebuild of a
        /// big table can take hours: set it explicitly for such a run). Lock waits are separate: DDL always waits at most a few seconds for a
        /// metadata lock, then retries with back off.
        /// </summary>
        public int DdlTimeoutSeconds { get; init; }

        /// <summary>
        /// Give the values of existing binary columns that have no <see cref="DbBinaryHeader"/> their header (one UPDATE per table, once per
        /// column, recorded in the table <c>swdb_binary_headers</c> of the schema). Default true; <see cref="ReportOnly"/>, a dry run and a read
        /// only database / table only report it (an Error: such values can't be read).
        /// </summary>
        public bool ConvertBinaryHeaders { get; init; } = true;

        /// <summary>
        /// True if this policy can alter existing tables (logged at startup as a warning, so it's visible when a dev policy reaches production)
        /// </summary>
        public bool AltersExisting => AddColumns | WidenColumns | RenameColumns | RenameTables | AlterColumns | DropColumns | AddIndices | FixIndices | DropIndices | FixPrimaryKey | TableOptions | Comments | (Partition != DbFixLevel.Never);
    }

    /// <summary>
    /// How far a policy goes for a fix that rebuilds a table.
    /// </summary>
    public enum DbFixLevel
    {
        /// <summary>
        /// Never apply it (report it with the SQL).
        /// </summary>
        Never,
        /// <summary>
        /// Only when the table is empty (decided by an exact <c>LIMIT 1</c> probe, never by an estimate).
        /// </summary>
        WhenEmpty,
        /// <summary>
        /// Always (a rebuild of the whole table: can take hours).
        /// </summary>
        Always,
    }


    /// <summary>
    /// The result of EnsureAsync / ValidateAsync.
    /// <see cref="ToText"/> is a readable multi line report, <see cref="ToScript"/> the SQL that fixes the remaining issues (to run by hand / review).
    /// Also logged through IMessageHost: Info for applied fixes, Warning / Error for the rest.
    /// </summary>
    /// <remarks>
    /// Lifetime: a value returned by <c>EnsureAsync</c> / <c>ValidateAsync</c>; immutable, holds no connection, safe to keep and to read from any
    /// thread (an admin page, a startup log). Relation: made by applying a <see cref="DbSchemaPolicy"/> to the difference between the declared
    /// <see cref="DbTableDef"/> and the actual <see cref="DbTableInfo"/>; each entry is a <see cref="DbSchemaIssue"/>. A table the code can't work
    /// with makes <c>EnsureAsync</c> throw <see cref="DbSchemaException"/> (unless the policy has <c>ThrowOnError = false</c>); the report is then
    /// the exception's explanation (<see cref="DbSchemaException.Report"/>).
    /// </remarks>
    public sealed class DbSchemaReport
    {
        /// <summary>
        /// Every difference found, applied or not, in table order. Never null (empty when nothing differs).
        /// </summary>
        public IReadOnlyList<DbSchemaIssue> Issues { get; init; } = Array.Empty<DbSchemaIssue>();
        /// <summary>
        /// True if any issue has the Error severity (the code can't work with that table as it is).
        /// </summary>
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
        /// <summary>
        /// How long the ensure took (catalog reads plus any DDL).
        /// </summary>
        public TimeSpan Elapsed { get; init; }

        /// <summary>
        /// Tables that were created by this run. Never null (empty when nothing was created, and always for a DryRun / ValidateAsync).
        /// </summary>
        public IReadOnlyList<DbTableRef> Created { get; init; } = Array.Empty<DbTableRef>();

        /// <summary>
        /// SQL for all issues that were not applied
        /// </summary>
        public String ToScript()
        {
            var sb = new System.Text.StringBuilder(256);
            foreach (var i in Issues)
            {
                if (i.Applied || String.IsNullOrEmpty(i.FixSql))
                    continue;
                sb.Append("-- ").Append(i.Table?.Quoted).Append(' ').Append(i.Kind.ToString());
                if (i.Object != null)
                    sb.Append(' ').Append(i.Object);
                sb.Append(" (").Append(i.Severity.ToString()).Append(i.FixRebuilds ? ", rebuilds the table" : "").Append(")\r\n");
                var fix = i.FixSql.TrimEnd();
                sb.Append(fix);
                if (!fix.EndsWith(';'))
                    sb.Append(';');
                sb.Append("\r\n");
            }
            return sb.ToString();
        }

        /// <summary>
        /// Readable multi line report: a summary line, then one line per issue (table, kind, object, severity, explanation, fix)
        /// </summary>
        public String ToText()
        {
            int errors = 0, warnings = 0, applied = 0;
            foreach (var i in Issues)
            {
                if (i.Severity == DbIssueSeverity.Error)
                    ++errors;
                else if (i.Severity == DbIssueSeverity.Warning)
                    ++warnings;
                if (i.Applied)
                    ++applied;
            }
            var sb = new System.Text.StringBuilder(256);
            sb.Append("Schema report: ").Append(Issues.Count).Append(" issues (").Append(errors).Append(" errors, ").Append(warnings).Append(" warnings, ")
                .Append(applied).Append(" applied), ").Append(Created.Count).Append(" tables created, ").Append(Elapsed.TotalMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(" ms");
            foreach (var t in Created)
                sb.Append("\r\n  created ").Append(t?.Quoted);
            foreach (var i in Issues)
                sb.Append("\r\n  ").Append(i.ToText());
            return sb.ToString();
        }

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToText()
        /// </summary>
        public override String ToString() => ToText();
#endif//DEBUG
    }

    public sealed class DbSchemaIssue
    {
        public DbTableRef Table { get; init; }
        public DbIssueKind Kind { get; init; }
        /// <summary>
        /// What the difference means for the code (drives the severity)
        /// </summary>
        public DbCompat Compat { get; init; }
        public DbIssueSeverity Severity { get; init; }
        /// <summary>
        /// Column / index / partition / option name
        /// </summary>
        public String Object { get; init; }
        /// <summary>
        /// The column name when the issue is about a column (missing, type, nullability, default, rename ...), null otherwise
        /// </summary>
        public String Column { get; init; }
        /// <summary>
        /// The index name when the issue is about an index (missing, different, extra, the primary key), null otherwise
        /// </summary>
        public String Index { get; init; }
        public String Expected { get; init; }
        public String Actual { get; init; }
        /// <summary>
        /// The fix (one or more statements), null if there's no automatic fix
        /// </summary>
        public String FixSql { get; init; }
        /// <summary>
        /// True if the fix rebuilds / copies the table (expensive on big tables)
        /// </summary>
        public bool FixRebuilds { get; init; }
        public bool Applied { get; init; }
        /// <summary>
        /// Why it wasn't applied (policy, table too big, read only ...)
        /// </summary>
        public String Note { get; init; }

        /// <summary>
        /// One line: table, kind, object, severity, expected / actual, fix
        /// </summary>
        public String ToText()
        {
            var sb = new System.Text.StringBuilder(128);
            sb.Append(Severity.ToString()).Append(' ').Append(Table?.Quoted).Append(' ').Append(Kind.ToString());
            if (Object != null)
                sb.Append(' ').Append(Object);
            sb.Append(" (").Append(Compat.ToString()).Append(')');
            if (Expected != null || Actual != null)
                sb.Append(": expected ").Append(Expected ?? "-").Append(", actual ").Append(Actual ?? "-");
            if (Note != null)
                sb.Append(" - ").Append(Note);
            if (FixSql != null)
                sb.Append(Applied ? " [applied] " : " [fix] ").Append(FixSql.Replace("\r\n", " ").Replace('\n', ' '));
            else if (Applied)
                sb.Append(" [applied]");
            return sb.ToString();
        }

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToText()
        /// </summary>
        public override String ToString() => ToText();
#endif//DEBUG
    }

    /// <summary>
    /// How a difference between code and db affects the code. Mapping onto existing tables is the normal case, so most differences are fine:
    /// the column binding adapts to the actual column type (see DbTable.Columns / adoption in 03_Schema.md).
    /// </summary>
    public enum DbCompat
    {
        /// <summary>
        /// Works as is: extra db columns, extra / missing / different indices, wider db types, CHAR(36) guids, different table options, comments.
        /// Reported as Info.
        /// </summary>
        Compatible,
        /// <summary>
        /// Works, but some values may fail or be cut: db column narrower than declared (varchar(32) vs [DbLength(64)]), smaller int,
        /// NOT NULL in db but nullable in code, different collation (comparisons / uniqueness may differ). Reported as Warning, as an ERROR when
        /// it affects a key column or MySql runs without STRICT_TRANS_TABLES (silent truncation). The full matrix is in 03_Schema.md.
        /// </summary>
        Lossy,
        /// <summary>
        /// The code can't work: missing column, no conversion between the types (text column for an int member), missing primary key
        /// for a type that needs one (upsert / update by row), a declared UNIQUE index that is missing or not unique on an existing table
        /// (upserts depend on it: without it they insert duplicates). Reported as Error, EnsureAsync throws <see cref="DbSchemaException"/> if policy.ThrowOnError.
        /// </summary>
        Incompatible,
    }

    public enum DbIssueKind
    {
        SchemaMissing,
        TableMissing,
        ColumnMissing,
        ColumnExtra,
        ColumnType,
        ColumnNullability,
        ColumnDefault,
        ColumnCollation,
        ColumnOrder,
        /// <summary>
        /// A [DbRenamedFrom] column / table found under an old name (adopted, rename pending)
        /// </summary>
        Renamed,
        PrimaryKey,
        /// <summary>
        /// A declared index is missing: Info for a plain index (only slower), Error for a UNIQUE index (correctness: upserts and duplicate
        /// detection depend on it)
        /// </summary>
        IndexMissing,
        /// <summary>
        /// A declared index differs (columns, order, uniqueness): Error when a declared unique index is not unique in the db, else Info
        /// </summary>
        IndexDifferent,
        IndexExtra,
        Partitioning,
        PartitionsMissing,
        TableOption,
        Comment,
        /// <summary>
        /// A code owned routine (Database.Routines) doesn't exist
        /// </summary>
        RoutineMissing,
        /// <summary>
        /// A code owned routine exists with another definition (or without the marker of EnsureAsync)
        /// </summary>
        RoutineChanged,
        /// <summary>
        /// An existing binary column whose values have no <see cref="DbBinaryHeader"/> yet (Info when ensure converted it, Error when it
        /// couldn't: reads of such values fail or return wrong bytes)
        /// </summary>
        BinaryHeaders,
    }

    public enum DbIssueSeverity
    {
        Info,
        Warning,
        Error,
    }

    /// <summary>
    /// One differing table option
    /// </summary>
    public readonly record struct DbOptionDiff(String Option, String Expected, String Actual);
}
