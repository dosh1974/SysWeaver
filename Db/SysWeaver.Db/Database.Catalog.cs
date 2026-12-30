using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    // The catalog part of the Database (integration agent B): catalog, index tool, routines, dynamic tables, table sets and the partition
    // maintenance. The public members in Database.cs delegate here.
    public sealed partial class Database
    {
        DbCatalog TheCatalog;
        DbIndexTool TheIndices;
        DbRoutineList TheRoutines;
        DbPartitionMaintenance TheMaintenance;

        /// <summary>
        /// The catalog (one per Database, created on first use)
        /// </summary>
        internal DbCatalog CatalogImpl
        {
            get
            {
                var c = TheCatalog;
                if (c != null)
                    return c;
                Interlocked.CompareExchange(ref TheCatalog, new DbCatalog(this), null);
                return TheCatalog;
            }
        }

        /// <summary>
        /// The index tool (one per Database, created on first use)
        /// </summary>
        internal DbIndexTool IndicesImpl
        {
            get
            {
                var c = TheIndices;
                if (c != null)
                    return c;
                Interlocked.CompareExchange(ref TheIndices, new DbIndexTool(this), null);
                return TheIndices;
            }
        }

        /// <summary>
        /// The routines owned by code (one list per Database)
        /// </summary>
        internal DbRoutineList RoutinesImpl
        {
            get
            {
                var c = TheRoutines;
                if (c != null)
                    return c;
                var list = new DbRoutineList();
                if (TheParams?.Routines is { Count: > 0 } declared)
                    list.AddRange(declared);           // the routines of DbParams.Routines first
                Interlocked.CompareExchange(ref TheRoutines, list, null);
                return TheRoutines;
            }
        }

        /// <summary>
        /// The partition maintenance (one per Database, created on first use)
        /// </summary>
        internal DbPartitionMaintenance PartitionsImpl
        {
            get
            {
                var c = TheMaintenance;
                if (c != null)
                    return c;
                Interlocked.CompareExchange(ref TheMaintenance, new DbPartitionMaintenance(this), null);
                return TheMaintenance;
            }
        }

        /// <summary>
        /// Starts the automatic partition maintenance timer (called once by the execution start). The timer stops when the Database is disposed.
        /// </summary>
        internal void StartMaintenance() => PartitionsImpl.Start(Life?.Token ?? CancellationToken.None);

        /// <summary>
        /// Bind an existing table without a row type (null when it doesn't exist)
        /// </summary>
        internal async ValueTask<DbDynTable> DynTableCoreAsync(String name, String schema, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            var info = await CatalogImpl.GetTableAsync(name, schema, false, ct);
            return info == null ? null : new DbDynTable(this, info);
        }

        /// <summary>
        /// How long a kept table structure is used: a change made by another process or with raw SQL is noticed after this time at the latest
        /// </summary>
        internal const int StructureSeconds = 60;

        readonly ConcurrentDictionary<(String Schema, String Name), (DbDynTable Table, int Version, long Time)> Structures = new();
        int StructureVersion;

        /// <summary>
        /// As <see cref="DynTableCoreAsync"/> on an open session, but the structure is kept for a while (<see cref="StructureSeconds"/>) or until
        /// this Database changes a table. For requests that need the structure every time (a page of a typed table).
        /// </summary>
        internal async ValueTask<DbDynTable> KeptDynTableAsync(DbSession s, String name, String schema, CancellationToken ct)
        {
            var key = (schema, name);
            // the version and the time from before the read: a change made while reading is noticed
            var version = Volatile.Read(ref StructureVersion);
            var time = Time.GetTimestamp();
            if (Structures.TryGetValue(key, out var kept) && kept.Version == version && Time.GetElapsedTime(kept.Time, time).TotalSeconds < StructureSeconds)
                return kept.Table;
            var info = await CatalogImpl.ReadTableAsync(s, name, schema, false, ct);
            if (info == null)
                return null;
            var table = new DbDynTable(this, info);
            Structures[key] = (table, version, time);
            return table;
        }

        /// <summary>
        /// Read the structure of a table again the next time (a statement made from it failed: the table may have been changed)
        /// </summary>
        internal void ForgetStructure(String name, String schema) => Structures.TryRemove((schema, name), out _);

        /// <summary>
        /// This Database ran a DDL statement: no kept structure is used after this
        /// </summary>
        internal void StructuresChanged() => Interlocked.Increment(ref StructureVersion);

        /// <summary>
        /// A family of tables with computed names
        /// </summary>
        internal DbTableSet<TKey, T> TableSetCore<TKey, T>(Func<TKey, String> nameOf, Action<DbTableOptions> options, String schema)
        {
            ArgumentNullException.ThrowIfNull(nameOf);
            return new DbTableSet<TKey, T>(this, nameOf, options, schema);
        }
    }
}
