using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{

    /// <summary>
    /// A snapshot of cached database rows
    /// </summary>
    /// <typeparam name="K">The key type</typeparam>
    /// <typeparam name="T">The row type</typeparam>
    public sealed class DbCachedValues<K, T> where T : class, new()
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Values.Count, " @ ", SyncStart, " to ", SyncEnd);
        /// <summary>
        /// The values
        /// </summary>
        public readonly IReadOnlyDictionary<K, T> Values;
        /// <summary>
        /// Time stamp when the db read begun
        /// </summary>
        public readonly DateTime SyncStart;
        /// <summary>
        /// Time stamp when the db read ended
        /// </summary>
        public readonly DateTime SyncEnd;


        /// <summary>
        /// Create a snapshot
        /// </summary>
        /// <param name="values">The values</param>
        /// <param name="syncStart">Time stamp when the db read begun</param>
        /// <param name="syncEnd">Time stamp when the db read ended</param>
        public DbCachedValues(IReadOnlyDictionary<K, T> values, DateTime syncStart, DateTime syncEnd)
        {
            Values = values;
            SyncStart = syncStart;
            SyncEnd = syncEnd;
        }
    }


    /// <summary>
    /// A cache of a database table that can be synced explicitly
    /// </summary>
    public interface IDbTableCache : IDisposable, IPerfMonitored
    {
        /// <summary>
        /// Explicitly sync, call once after creation to populate the cache
        /// </summary>
        /// <returns></returns>
        Task SyncNow();

        /// <summary>
        /// Explicitly sync using an explicit db session, call once after creation to populate the cache
        /// </summary>
        /// <param name="c">The db session to use</param>
        /// <returns></returns>
        Task SyncNow(DbSession c);
    }


    /// <summary>
    /// Utility functions to create a database cache (in a key/value dictionary).
    /// </summary>
    public static class DbTableCache
    {
        /// <summary>
        /// Cache the rows of this table in memory by key, refreshed in the background (call SyncNow or read GetValues to populate it).
        /// Example: <c>var fees = Db.Table&lt;DbFee&gt;().Cache(x =&gt; x.Id);</c>
        /// </summary>
        /// <typeparam name="K">Key type</typeparam>
        /// <typeparam name="T">Database row type</typeparam>
        /// <param name="table">The table to read from</param>
        /// <param name="extractKey">The function that extract the dictionary key for the given data</param>
        /// <param name="refreshEveryMs">Delay between each refresh, if 0 or less, no automatic refreshing is done</param>
        /// <param name="comparer">An optional comparer to use</param>
        /// <param name="refineSelect">An optional action that can be used to filter the select query</param>
        /// <returns>A database cache</returns>
        public static DbTableCache<K, T> Cache<K, T>(this DbTable<T> table, Func<T, K> extractKey, int refreshEveryMs = 30000, IEqualityComparer<K> comparer = null, Action<IDbSelect<T>> refineSelect = null) where T : class, new()
            => new DbTableCache<K, T>(table, extractKey, refreshEveryMs, comparer, refineSelect);

        /// <summary>
        /// Create an in memory cache of the complete database table (in a key/value dictionary).
        /// </summary>
        /// <typeparam name="K">Key type</typeparam>
        /// <typeparam name="T">Database row type</typeparam>
        /// <param name="table">The table to read from (Db.Table&lt;T&gt;() for the default table)</param>
        /// <param name="extractKey">The function that extract the dictionary key for the given data</param>
        /// <param name="refreshEveryMs">Delay between each refresh, if 0 or less, no automatic refreshing is done</param>
        /// <param name="comparer">An optional comparer to use</param>
        /// <param name="refineSelect">An optional action that can be used to filter the select query</param>
        /// <returns>A database cache</returns>
        public static DbTableCache<K, T> Create<K, T>(DbTable<T> table, Func<T, K> extractKey, int refreshEveryMs = 30000, IEqualityComparer<K> comparer = null, Action<IDbSelect<T>> refineSelect = null) where T : class, new()
            => new DbTableCache<K, T>(table, extractKey, refreshEveryMs, comparer, refineSelect);
    }

    /// <summary>
    /// Utility functions to create a database cache (in a key/value dictionary).
    /// </summary>
    /// <typeparam name="T">Database row type</typeparam>
    public static class DbTableCache<T> where T : class, new()
    {
        /// <summary>
        /// Create an in memory cache of the complete database table (in a key/value dictionary).
        /// </summary>
        /// <typeparam name="K">Key type</typeparam>
        /// <param name="table">The table to read from (Db.Table&lt;T&gt;() for the default table)</param>
        /// <param name="extractKey">The function that extract the dictionary key for the given data</param>
        /// <param name="refreshEveryMs">Delay between each refresh, if 0 or less, no automatic refreshing is done</param>
        /// <param name="comparer">An optional comparer to use</param>
        /// <param name="refineSelect">An optional action that can be used to filter the select query</param>
        /// <returns>A database cache</returns>
        public static DbTableCache<K, T> Create<K>(DbTable<T> table, Func<T, K> extractKey, int refreshEveryMs = 30000, IEqualityComparer<K> comparer = null, Action<IDbSelect<T>> refineSelect = null)
            => new DbTableCache<K, T>(table, extractKey, refreshEveryMs, comparer, refineSelect);
    }


    /// <summary>
    /// Type that caches an entire database table in memory (in a key/value dictionary).
    /// Optionally updates it in the background.
    /// </summary>
    /// <typeparam name="K">Key type</typeparam>
    /// <typeparam name="T">Database row type</typeparam>
    public class DbTableCache<K, T> : IDbTableCache where T : class, new()
    {
        /// <inheritdoc />
        public PerfMonitor PerfMon { get; init; }


        /// <summary>
        /// Create an in memory cache of the complete database table (in a key/value dictionary).
        /// </summary>
        /// <param name="table">The table to read from</param>
        /// <param name="extractKey">The function that extract the dictionary key for the given data</param>
        /// <param name="refreshEveryMs">Delay between each refresh, if 0 or less, no automatic refreshing is done</param>
        /// <param name="comparer">An optional comparer to use</param>
        /// <param name="refineSelect">An optional action that can be used to filter the select query</param>
        /// <param name="perfMon">Optional performance mointor instance to use, if null an new internal instance will be created</param>
        public DbTableCache(DbTable<T> table, Func<T, K> extractKey, int refreshEveryMs = 30000, IEqualityComparer<K> comparer = null, Action<IDbSelect<T>> refineSelect = null, PerfMonitor perfMon = null)
        {
            ArgumentNullException.ThrowIfNull(table);
            Table = table;
            var t = "DbTableCache_" + typeof(T).Name;
            var perfNamePrefix = perfMon == null ? "" : (t + '.');
            PerfSyncName = perfNamePrefix + nameof(SyncNow);
            PerfSyncEventsName = String.Concat(perfNamePrefix, nameof(SyncNow), ".Events");
            PerfMon = perfMon ?? new PerfMonitor(t);
            ExtractKey = extractKey;
            Comparer = comparer ?? EqualityComparer<K>.Default;
            RefineSelect = refineSelect;
            if (refreshEveryMs > 0)
                UpdateTask = new PeriodicTask(Update, refreshEveryMs, true, true, true);
        }

        /// <summary>
        /// Get the current values (if no sync have been performed, this will wait until a sync have been done).
        /// </summary>
        /// <returns>The cached rows by key</returns>
        public ValueTask<IReadOnlyDictionary<K, T>> GetValues()
        {
            var c = InternalValues;
            if (c != null)
                return ValueTask.FromResult(c.Values);
            return InternalGetValues();
        }


        /// <summary>
        /// Get the current state (if no sync have been performed, this will wait until a sync have been done).
        /// </summary>
        /// <returns>The cached rows and the time stamps of the sync</returns>
        public ValueTask<DbCachedValues<K, T>> GetCurrent()
        {
            var c = InternalValues;
            if (c != null)
                return ValueTask.FromResult(c);
            return InternalGetCurrent();
        }


        /// <summary>
        /// Get the current values (if no sync have been performed, this will block until a sync have been done).
        /// Prefer to use the async method GetValues() instead.
        /// </summary>
        public IReadOnlyDictionary<K, T> Values
        {
            get
            {
                var c = GetValues();
                if (!c.IsCompleted)
                    c.RunAsync();
                return c.Result;
            }
        }

        /// <summary>
        /// Get the current state (if no sync have been performed, this will block until a sync have been done).
        /// Prefer to use the async method GetCurrent() instead.
        /// </summary>
        public DbCachedValues<K, T> Current
        {
            get
            {
                var c = GetCurrent();
                if (!c.IsCompleted)
                    c.RunAsync();
                return c.Result;
            }
        }

        /// <inheritdoc />
        public async Task SyncNow()
        {
            using var _ = await SyncLock.Lock().ConfigureAwait(false);
            await InternalSyncNow().ConfigureAwait(false);
        }


        /// <inheritdoc />
        public async Task SyncNow(DbSession c)
        {
            using var _ = await SyncLock.Lock().ConfigureAwait(false);
            using var __ = PerfMon.Track(PerfSyncName);
            await Publish(await ReadAll(c).ConfigureAwait(false)).ConfigureAwait(false);
        }

        /// <summary>
        /// Raised after each completed sync
        /// </summary>
        public event Action<DbCachedValues<K, T>> OnSynced;

        /// <summary>
        /// Raised after each completed sync (async handlers)
        /// </summary>
        public event Func<DbCachedValues<K, T>, Task> OnSyncedAsync;

        /// <inheritdoc />
        public void Dispose()
        {
            Interlocked.Exchange(ref UpdateTask, null)?.Dispose();
        }

        PeriodicTask UpdateTask;
        /// <summary>
        /// The perf monitor names of the syncs, built once
        /// </summary>
        readonly String PerfSyncName, PerfSyncEventsName;
        readonly Func<T, K> ExtractKey;
        readonly Action<IDbSelect<T>> RefineSelect;
        readonly DbTable<T> Table;
        readonly IEqualityComparer<K> Comparer;

        readonly AsyncLock SyncLock = new AsyncLock();

        async ValueTask<IReadOnlyDictionary<K, T>> InternalGetValues()
            => (await InternalGetCurrent().ConfigureAwait(false)).Values;


        async ValueTask<DbCachedValues<K, T>> InternalGetCurrent()
        {
            using var _ = await SyncLock.Lock().ConfigureAwait(false);
            var c = InternalValues;
            if (c != null)
                return c;
            await InternalSyncNow().ConfigureAwait(false);
            return InternalValues;
        }

        volatile DbCachedValues<K, T> InternalValues;


        async Task<bool> Update()
        {
            using var _ = await SyncLock.Lock().ConfigureAwait(false);
            await InternalSyncNow().ConfigureAwait(false);
            return true;
        }


        async Task InternalSyncNow()
        {
            using var _ = PerfMon.Track(PerfSyncName);
            DbCachedValues<K, T> v;
            //  The session goes back to the pool before the events run
            await using (var c = await Table.Db.OpenAsync().ConfigureAwait(false))
                v = await ReadAll(c).ConfigureAwait(false);
            await Publish(v).ConfigureAwait(false);
        }

        /// <summary>
        /// Read all rows (the select of <see cref="Table"/>, refined by <see cref="RefineSelect"/>) into new values
        /// </summary>
        async Task<DbCachedValues<K, T>> ReadAll(DbSession c)
        {
            var d = new Dictionary<K, T>(Comparer);
            var extractKey = ExtractKey;
            var start = DateTime.UtcNow;
            foreach (var value in await c.SelectAsync(Table, RefineSelect).ConfigureAwait(false))
                d[extractKey(value)] = value;
            return new DbCachedValues<K, T>(d.Freeze(), start, DateTime.UtcNow);
        }

        /// <summary>
        /// Make new values the current values and raise the sync events
        /// </summary>
        async Task Publish(DbCachedValues<K, T> newVal)
        {
            Interlocked.Exchange(ref InternalValues, newVal);
            var os = OnSynced;
            var osa = OnSyncedAsync;
            if ((os != null) || (osa != null))
            {
                using var __ = PerfMon.Track(PerfSyncEventsName);
                os.RaiseEvents(newVal);
                await osa.RaiseEvents(newVal).ConfigureAwait(false);
            }
        }


    }

}
