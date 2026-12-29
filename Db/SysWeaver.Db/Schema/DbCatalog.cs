using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// Inspect what exists on the server: databases, schemas, tables, columns, indices, partitions.
    /// Read only, catalog queries only (information_schema / pg_catalog), never touches table data.
    /// <code>
    /// foreach (var schema in await db.Catalog.ListSchemasAsync())
    ///     Console.WriteLine(schema.Name);
    /// foreach (var t in await db.Catalog.ListTablesAsync(prefix: "Room_", stats: true))
    ///     Console.WriteLine($"{t.Name} ~{t.Stats?.ApproxRows} rows");
    /// var info = await db.Catalog.GetTableAsync("Users");          // null if missing
    /// Console.WriteLine(info.ToText());                             // columns, types, keys, indices, partitions
    /// </code>
    /// Results are not cached (always the current state), they are cheap: one or a few catalog queries. Statistics (row estimates, sizes) are
    /// only read with stats: true, never as a side effect.
    /// </summary>
    public sealed class DbCatalog
    {
        readonly Database Db;

        internal DbCatalog(Database db) => Db = db;

        String SchemaOf(String schema) => String.IsNullOrEmpty(schema) ? Db.Schema : schema;

        DbSchemaReader Reader => Db.Provider.SchemaReader ?? throw new NotSupportedException(String.Concat("The provider ", Db.Provider.Name, " has no schema reader"));

        /// <summary>
        /// PostgreSql: databases on the server. MySql: same as <see cref="ListSchemasAsync"/> names (a MySql database IS a schema).
        /// </summary>
        public async ValueTask<IReadOnlyList<String>> ListDatabasesAsync(CancellationToken ct = default)
        {
            await using var s = await Db.OpenAsync(ct);
            return await Reader.ListDatabasesAsync(s, ct);
        }

        /// <summary>
        /// Schemas in the current database (system schemas excluded unless includeSystem)
        /// </summary>
        public async ValueTask<IReadOnlyList<DbSchemaSummary>> ListSchemasAsync(bool includeSystem = false, CancellationToken ct = default)
        {
            IReadOnlyList<DbSchemaSummary> all;
            await using (var s = await Db.OpenAsync(ct))
                all = await Reader.ListSchemasAsync(s, ct);
            if (includeSystem)
                return all;
            var l = new List<DbSchemaSummary>(all.Count);
            foreach (var x in all)
                if (!x.IsSystem)
                    l.Add(x);
            return l;
        }

        /// <summary>
        /// Tables and views in a schema. Same semantics on both providers:
        /// - partitions are NOT listed as tables (PostgreSql child tables are filtered with relispartition), DbTableSummary.Partitions counts them,
        ///   includePartitions: true lists them too, with Kind = Partition and Parent set,
        /// - views and materialized views are listed with their Kind (GetTableAsync works on them too, read only),
        /// - MariaDB system versioned tables are Kind = SystemVersioned (their hidden row_start / row_end columns are listed as such).
        /// prefix: a plain name prefix ("Log_" means "Log_", the _ is NOT a wildcard). like: a raw LIKE pattern for anything else.
        /// stats: approximate rows / sizes, ESTIMATES from the catalog (InnoDB TABLE_ROWS can be far off, PostgreSql reltuples is -1 when never
        /// analyzed: then null), never COUNT(*).
        /// </summary>
        public async ValueTask<IReadOnlyList<DbTableSummary>> ListTablesAsync(String prefix = null, String schema = null, bool stats = false, String like = null,
            bool includePartitions = false, CancellationToken ct = default)
        {
            var pattern = like;
            if (pattern == null && !String.IsNullOrEmpty(prefix))
                pattern = String.Concat(Db.Dialect.EscapeLike(prefix), "%");
            IReadOnlyList<DbTableSummary> all;
            await using (var s = await Db.OpenAsync(ct))
                all = await Reader.ListTablesAsync(s, SchemaOf(schema), pattern, stats, ct);
            var checkPrefix = like != null && !String.IsNullOrEmpty(prefix);
            var l = new List<DbTableSummary>(all.Count);
            foreach (var t in all)
            {
                if (t.Kind == DbTableKind.Partition && !includePartitions)
                    continue;
                // a partition entry is named by its partition, the prefix / like apply to its table
                if (checkPrefix && !(t.Parent ?? t.Name).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                l.Add(t);
            }
            return l;
        }

        /// <summary>
        /// Full description of one table: columns (raw + normalized types), primary key, indices, partitions, options, comment.
        /// Returns null if the table doesn't exist.
        /// </summary>
        public async ValueTask<DbTableInfo> GetTableAsync(String name, String schema = null, bool stats = false, CancellationToken ct = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            await using var s = await Db.OpenAsync(ct);
            return await ReadTableAsync(s, name, schema, stats, ct);
        }

        /// <summary>
        /// The description of one table read on an open session (a request that has a session must not wait for a second connection)
        /// </summary>
        internal async ValueTask<DbTableInfo> ReadTableAsync(DbSession s, String name, String schema, bool stats, CancellationToken ct)
        {
            var map = await Reader.ReadAsync(s, SchemaOf(schema), [name], stats, ct);
            return map.TryGetValue(name, out var info) ? info : null;
        }

        /// <summary>
        /// Many tables with the same ~4 catalog queries as one (the batch reader EnsureAsync uses), missing tables are absent
        /// </summary>
        public async ValueTask<IReadOnlyDictionary<String, DbTableInfo>> GetTablesAsync(IReadOnlyCollection<String> names, String schema = null, bool stats = false, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(names);
            if (names.Count == 0)
                return new Dictionary<String, DbTableInfo>();
            await using var s = await Db.OpenAsync(ct);
            return await Reader.ReadAsync(s, SchemaOf(schema), names, stats, ct);
        }

        /// <summary>
        /// True if the table (or view) exists
        /// </summary>
        public async ValueTask<bool> TableExistsAsync(String name, String schema = null, CancellationToken ct = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            IReadOnlyList<DbTableSummary> all;
            await using (var s = await Db.OpenAsync(ct))
                all = await Reader.ListTablesAsync(s, SchemaOf(schema), Db.Dialect.EscapeLike(name), false, ct);
            var cmp = Db.Dialect.IdentifierComparer ?? StringComparer.Ordinal;
            foreach (var t in all)
                if (t.Kind != DbTableKind.Partition && cmp.Equals(t.Name, name))
                    return true;
            return false;
        }

        /// <summary>
        /// True if the schema exists
        /// </summary>
        public async ValueTask<bool> SchemaExistsAsync(String schema, CancellationToken ct = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(schema);
            var all = await ListSchemasAsync(true, ct);
            var cmp = Db.Dialect.IdentifierComparer ?? StringComparer.Ordinal;
            foreach (var x in all)
                if (cmp.Equals(x.Name, schema))
                    return true;
            return false;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the database the catalog reads
        /// </summary>
        public override String ToString() => String.Concat("Catalog of ", Db.LogPrefix);
#endif//DEBUG
    }

    public sealed class DbSchemaSummary
    {
        public String Name { get; init; }
        public String CharSet { get; init; }
        public String Collation { get; init; }
        public bool IsSystem { get; init; }
#if DEBUG
        /// <summary>
        /// Debug only: the schema name
        /// </summary>
        public override String ToString() => Name;
#endif//DEBUG
    }

    /// <summary>
    /// One row of ListTablesAsync
    /// </summary>
    public sealed class DbTableSummary
    {
        public DbTableRef Ref { get; init; }
        public String Name => Ref.Name;
        public DbTableKind Kind { get; init; }
        /// <summary>
        /// MySql: InnoDB, MyISAM ..., PostgreSql: heap or the access method
        /// </summary>
        public String Engine { get; init; }
        public String Comment { get; init; }
        /// <summary>
        /// Number of partitions (0 = not partitioned)
        /// </summary>
        public int Partitions { get; init; }
        /// <summary>
        /// The partitioned table this partition belongs to (Kind = Partition), else null
        /// </summary>
        public String Parent { get; init; }
        /// <summary>
        /// Null unless requested
        /// </summary>
        public DbTableStats Stats { get; init; }
#if DEBUG
        /// <summary>
        /// Debug only: the quoted table name
        /// </summary>
        public override String ToString() => Ref.Quoted;
#endif//DEBUG
    }
}
