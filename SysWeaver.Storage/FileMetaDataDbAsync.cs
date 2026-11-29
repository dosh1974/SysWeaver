using SysWeaver.Compression;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Collections.Concurrent;

namespace SysWeaver
{
    /// <summary>
    /// Meta data database for a given type and key with an async API, see <see cref="FileMetaData"/> for details.
    /// </summary>
    /// <typeparam name="T">The type of the meta data (must be json serializable)</typeparam>
    /// <remarks>
    /// Deserialized meta data is cached in memory (shared with <see cref="FileMetaDataDb{T}"/>), the same instance may be returned to many callers so treat it as immutable.
    /// </remarks>
    public sealed class FileMetaDataDbAsync<T> where T : class, new()
    {

        /// <summary>
        /// Build a database for a given meta data type.
        /// </summary>
        /// <param name="keyType">A unique key for this application, only valid file chars are allowed</param>
        /// <param name="processMetaData">An async function that is always called (while holding the lock): first argument is the filename supplied, second is the base name (full path without extension) to use for any files associated with the meta data, third is the existing meta data or null.
        /// Return non null to store (replace) the meta data, or null to keep the existing meta data unchanged.</param>
        /// <param name="cacheExpirationDays">Number of days to keep this meta data around</param>
        /// <param name="keySuffix">Typically a string representation of the parameters, only valid file chars are allowed</param>
        public FileMetaDataDbAsync(String keyType, Func<String, String, T, Task<T>> processMetaData, int cacheExpirationDays = 30, String keySuffix = "")
        {
            KeyType = keyType;
            CacheExpirationDays = cacheExpirationDays;
            KeySuffix = String.IsNullOrEmpty(keySuffix) ? "" : ("_" + keySuffix);
            OnDataAsync = processMetaData;
        }

        /// <summary>
        /// Build a database for a given meta data type.
        /// </summary>
        /// <param name="keyType">A unique key for this application, only valid file chars are allowed</param>
        /// <param name="processMetaData">A synchronous function that is always called (while holding the lock): first argument is the filename supplied, second is the base name (full path without extension) to use for any files associated with the meta data, third is the existing meta data or null.
        /// Return non null to store (replace) the meta data, or null to keep the existing meta data unchanged.</param>
        /// <param name="cacheExpirationDays">Number of days to keep this meta data around</param>
        /// <param name="keySuffix">Typically a string representation of the parameters, only valid file chars are allowed</param>
        public FileMetaDataDbAsync(String keyType, Func<String, String, T, T> processMetaData, int cacheExpirationDays = 30, String keySuffix = "")
        {
            KeyType = keyType;
            CacheExpirationDays = cacheExpirationDays;
            KeySuffix = String.IsNullOrEmpty(keySuffix) ? "" : ("_" + keySuffix);
            OnData = processMetaData;
        }

        readonly String KeyType;
        readonly int CacheExpirationDays;

        readonly String KeySuffix;

        readonly Func<String, String, T, Task<T>> OnDataAsync;
        readonly Func<String, String, T, T> OnData;



        /// <summary>
        /// In-memory cache of deserialized meta data, key is the full meta data file name, value is the last write time of the file and the data.
        /// </summary>
        internal static readonly ConcurrentDictionary<String, Tuple<DateTime, Object>> Cache = new ConcurrentDictionary<string, Tuple<DateTime, object>>(StringComparer.Ordinal);

        /// <summary>
        /// The most entries of <see cref="Cache"/> (one per processed file content, kept for the life of the process before): when full it's cleared,
        /// the meta data is then read from the disc again
        /// </summary>
        internal const int MaxCached = 20_000;

        static void Remember(String dataName, DateTime lwt, T data)
        {
            var c = Cache;
            //  (Count takes every lock, but this only runs after a disc read or write)
            if (c.Count >= MaxCached)
                c.Clear();
            c[dataName] = Tuple.Create(lwt, (Object)data);
        }

        /// <summary>
        /// Process a single file and return it's meta data.
        /// Reads any existing meta data, calls the process function and stores the result if non null.
        /// Failure to store the meta data is ignored (the associated files are deleted at process exit).
        /// If the key type folder was deleted while the process is running, the process function (or the meta data write) fails with a <see cref="DirectoryNotFoundException"/>:
        /// the folder is then re-created and the failed call is retried once.
        /// </summary>
        /// <param name="filename">The file to process.</param>
        /// <returns>The new meta data if the process function returned non null, else the existing meta data (may be null). Null if the file doesn't exist.</returns>
        public async Task<T> ProcessAsync(String filename)
        {
            var ser = FileMetaData.Serializer;
            var comp = FileMetaData.Compressor;
            var hash = await FileHash.GetHashAsync(filename).ConfigureAwait(false);
            if (hash == null)
                return default(T);


            var folder = FileMetaData.GetTempFolder(filename, KeyType, CacheExpirationDays);
            var destBase = Path.Combine(folder, String.Concat(hash, KeySuffix));
            var cleanMeta = Path.Combine(folder, String.Concat("Meta_", hash, KeySuffix));
            var dataName = cleanMeta + FileMetaData.FileExt;

            //  Lock on the key type, key suffix and the content (case insensitive like the file names), so that a callback can process the same content using another key type / suffix (storage-cov-6)
            using var sysLock = await SystemLock.GetAsync(String.Concat("FileMetaData_", KeyType, KeySuffix, "_", hash).FastToLower()).ConfigureAwait(false);
            var fi = new FileInfo(dataName);
            dataName = fi.FullName;
            T data = null;
            var cache = Cache;
            if (fi.Exists)
            {
                var lwt = fi.LastWriteTimeUtc;
                if (cache.TryGetValue(dataName, out var ce) && (ce.Item1 == lwt))
                {
                    data = (T)ce.Item2;
                    FileMetaData.Touch(fi);
                }
                else
                {
                    try
                    {
                        using var ms = new MemoryStream((int)Math.Min(fi.Length * 4, 64L << 20));
                        using (var s = fi.OpenRead())
                            await comp.DecompressAsync(s, ms).ConfigureAwait(false);
                        data = ser.Create<T>(ms.GetBuffer().AsSpan().Slice(0, (int)ms.Length));
                        FileMetaData.Touch(fi);
                        Remember(dataName, lwt, data);
                    }
                    catch
                    {
                    }
                }
            }
            var pd = data;
            var ad = OnDataAsync;
            try
            {
                data = ad == null ? OnData(filename, destBase, pd) : await ad(filename, destBase, pd).ConfigureAwait(false);
            }
            catch (DirectoryNotFoundException)
            {
                //  The folder was deleted while the process is running (rare), re-create it and retry once (storage-cov-4)
                await PathExt.EnsureFolderExistAsync(folder).ConfigureAwait(false);
                data = ad == null ? OnData(filename, destBase, pd) : await ad(filename, destBase, pd).ConfigureAwait(false);
            }
            if (data == null)
                return pd;
            try
            {
                try
                {
                    using (var o = new FileStream(dataName, FileMode.Create))
                        await comp.CompressAsync(ser.Serialize(data), o, CompEncoderLevels.Balanced).ConfigureAwait(false);
                }
                catch (DirectoryNotFoundException)
                {
                    //  The folder was deleted while the process is running (rare), re-create it and retry once (storage-cov-4)
                    await PathExt.EnsureFolderExistAsync(folder).ConfigureAwait(false);
                    using (var o = new FileStream(dataName, FileMode.Create))
                        await comp.CompressAsync(ser.Serialize(data), o, CompEncoderLevels.Balanced).ConfigureAwait(false);
                }
                fi.Refresh();
                Remember(dataName, fi.LastWriteTimeUtc, data);
            }
            catch
            {
                FileMetaData.AdditionalCleanup.Enqueue(destBase);
                FileMetaData.AdditionalCleanup.Enqueue(cleanMeta);
            }
            return data;
        }
    }



}
