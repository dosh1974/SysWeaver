using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace SysWeaver
{

    /// <summary>
    /// Computes and caches file hashes (automatic pruning).
    /// Folders can be overridden using the key "FileHashFolders" in the ApplicationName.Config.json file (shared with DecompressedFileHash).
    /// Default uses the Folders.AllSharedFolders locations.
    /// </summary>
    /// <remarks>
    /// Hashes are MD5 hashes of the file content, encoded as 26 char strings (see <see cref="HashTools"/>), typically used as ETags / cache busters, NOT for security.
    /// The disk cache is a small text file per (file name, creation time, last write time, length) key, a file modified without changing any of these returns a stale hash.
    /// Cache files that haven't been accessed for 30 days are deleted when the process exits.
    /// Cache files are written atomically (a temp file in the same folder renamed to the cache file name), never rewritten in place, so concurrent readers / writers (threads or processes) are safe.
    /// Files are hashed using <see cref="FileReadOnlyMemory"/> (memory mapped on Windows, read into pooled memory on other platforms).
    /// </remarks>
    public static class FileHash
    {
        /// <summary>
        /// Convert a compact hash of length 26 to a hexadecimal hash of length 32 (same as <see cref="HashTools.ToHexHash(string)"/>)
        /// </summary>
        /// <param name="hashStringh16">A string of length 26 with an encoded hash</param>
        /// <returns>Hex hash (32 lower case hexadecimal chars)</returns>
        /// <exception cref="ArgumentNullException">If <paramref name="hashStringh16"/> is null</exception>
        /// <exception cref="ArgumentException">If <paramref name="hashStringh16"/> is shorter than 26 chars</exception>
        public static String ToHexHash(String hashStringh16)
            => HashTools.ToHexHash(hashStringh16);

        /// <summary>
        /// Determines if two files have equal content.
        /// If one file doesn't exist, this function returns false.
        /// If none of the files exist, this function returns true.
        /// Else the file content must match (using MD5 hash and length).
        /// </summary>
        /// <param name="a">One file</param>
        /// <param name="b">Another file</param>
        /// <returns>True if the files are identical, else false (also false if the content of a file couldn't be read)</returns>
        /// <exception cref="ArgumentNullException">If <paramref name="a"/> or <paramref name="b"/> is null</exception>
        /// <exception cref="ArgumentException">If <paramref name="a"/> or <paramref name="b"/> is an invalid path</exception>
        public static bool FilesAreEqual(String a, String b)
        {
            var fa = new FileInfo(a);
            var fb = new FileInfo(b);
            if (!fa.Exists)
                return !fb.Exists;
            if (!fb.Exists)
                return false;
            if (fa.Length != fb.Length)
                return false;
            var ha = GetHash(a);
            if (ha == null)
                return false;
            var hb = GetHash(b);
            return String.Equals(ha, hb, StringComparison.Ordinal);
        }

        /// <summary>
        /// Files larger than this are hashed in chunks instead of from memory (on Windows mapped files of any size are hashed from memory).
        /// On other platforms the file is read to pooled memory, so the limit keeps the memory use bounded.
        /// </summary>
        static int MaxInMemoryHashLength => FileReadOnlyMemory.UsesMemoryMapping ? int.MaxValue : (4 << 20);

        /// <summary>
        /// Compute the MD5 hash of the remaining data of a stream, reading it in 1 MiB chunks (pooled buffer)
        /// </summary>
        /// <param name="s">The stream to read from</param>
        /// <param name="hash">Receives the hash (16 bytes)</param>
        static void HashChunked(Stream s, Span<Byte> hash)
        {
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            var buf = ArrayPoolStream.Rent(1 << 20);
            try
            {
                for (; ; )
                {
                    var r = s.Read(buf, 0, buf.Length);
                    if (r <= 0)
                        break;
                    h.AppendData(buf, 0, r);
                }
            }
            finally
            {
                ArrayPoolStream.Return(buf);
            }
            h.GetHashAndReset(hash);
        }
        /// <summary>
        /// Do never use!
        /// Use GetHash instead, this version don't do any caching or smart stuff
        /// </summary>
        /// <param name="filename">The file to compute the MD5 hash of the content for</param>
        /// <returns>A hash string (26 chars)</returns>
        /// <exception cref="ArgumentNullException">If <paramref name="filename"/> is null</exception>
        /// <exception cref="FileNotFoundException">If the file doesn't exist</exception>
        /// <exception cref="IOException">If the file can't be read</exception>
        /// <exception cref="UnauthorizedAccessException">If the file can't be accessed</exception>
        public static String UncachedGetHash(String filename)
        {
            Span<Byte> hash = stackalloc Byte[MD5.HashSizeInBytes];
            var s = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (FileReadOnlyMemory.TryMap(out var mem, s, true, MaxInMemoryHashLength))
                {
                    using (mem)
                    {
                        s = null;
                        MD5.HashData(mem.Memory.Span, hash);
                    }
                }else
                    HashChunked(s, hash);
                return HashTools.GetHashString16(hash);
            }
            finally
            {
                s?.Dispose();
            }
        }

        /// <summary>
        /// Do never use!
        /// Use GetHashAsync instead, this version don't do any caching or smart stuff
        /// </summary>
        /// <param name="filename">The file to compute the MD5 hash of the content for</param>
        /// <returns>A hash string (26 chars)</returns>
        /// <exception cref="ArgumentNullException">If <paramref name="filename"/> is null</exception>
        /// <exception cref="FileNotFoundException">If the file doesn't exist</exception>
        /// <exception cref="IOException">If the file can't be read</exception>
        /// <exception cref="UnauthorizedAccessException">If the file can't be accessed</exception>
        public static async Task<String> UncachedGetHashAsync(String filename)
        {
            var s = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (FileReadOnlyMemory.TryMap(out var mem, s, true, MaxInMemoryHashLength))
                {
                    using (mem)
                    {
                        s = null;
                        Span<Byte> hash = stackalloc Byte[MD5.HashSizeInBytes];
                        MD5.HashData(mem.Memory.Span, hash);
                        return HashTools.GetHashString16(hash);
                    }
                }
                //  Hashed synchronously (as a mapped file), async reads of a sync handle are slow
                Byte[] h = new Byte[MD5.HashSizeInBytes];
                HashChunked(s, h);
                return HashTools.GetHashString16(h);
            }
            finally
            {
                s?.Dispose();
            }
        }

        /// <summary>
        /// Get a hash of the contents of the supplied file (the MD5 hash encoded using <see cref="HashTools.GetHashString16(ReadOnlySpan{byte})"/>).
        /// The hash is cached on disk (using the file name, creation time, last write time and length as the key).
        /// </summary>
        /// <param name="filename">The existing file to get the hash of the content, may also be a http or https url (see <see cref="IsWeb(string)"/>)</param>
        /// <returns>A hash string (26 chars) or null if there is some error</returns>
        /// <remarks>Urls are hashed by blocking on <see cref="GetHashAsync(string)"/> (sync over async), prefer the async version.</remarks>
        public static String GetHash(String filename)
        {
            bool isWeb = IsWeb(filename);
            if (isWeb)
                return InternalHashAsync(filename, true).RunAsync();
            var keyName = GetCacheKey(filename);
            if (keyName == null)
                return null;
            var d = GetCacheFolder(filename);
            var fn = Path.Combine(d, keyName + ".txt");
            try
            {
                var ci = new FileInfo(fn);
                if (ci.Exists)
                {
                    var s = FileExt.ReadText(fn, Encoding.ASCII);
                    if (s.Length == 26)
                    {
                        PathExt.TouchAccess(ci);
                        return s;
                    }
                }
            }
            catch
            {
            }
            String text;
            try
            {
                text = UncachedGetHash(filename);
            }
            catch
            {
                return null;
            }
            WriteCacheFile(fn, text);
            return text;
        }

        /// <summary>
        /// Get a hash of the contents of the supplied file (the MD5 hash encoded using <see cref="HashTools.GetHashString16(ReadOnlySpan{byte})"/>).
        /// The hash is cached on disk (using the file name, creation time, last write time and length as the key), local files are also cached in memory (for 30 minutes).
        /// </summary>
        /// <param name="filename">The existing file to get the hash of the content, may also be a http or https url (see <see cref="IsWeb(string)"/>)</param>
        /// <returns>A hash string (26 chars) or null if there is some error</returns>
        /// <remarks>
        /// For urls two GET requests are made, one to get the headers for the cache key and one to download and hash the content (unless the hash is cached on disk).
        /// A null result (failure) is never cached in memory, so a transient error (ex: the file is locked) is retried on the next call.
        /// </remarks>
        public static Task<String> GetHashAsync(String filename)
        {
            return InternalHashAsync(filename, IsWeb(filename));
        }


        /// <summary>
        /// In memory cache of local file hashes, the key is the cache key of the file
        /// </summary>
        static readonly FastMemCache<String, String> Cache = new (TimeSpan.FromMinutes(30), StringComparer.Ordinal);

        static async Task<String> InternalHashAsync(String filename, bool isWeb)
        {
            if (!isWeb)
            {
                try
                {
                    var fi = new FileInfo(filename);
                    if (fi.Exists)
                    {
                        var key = await GetCacheKeyAsync(filename, fi).ConfigureAwait(false);
                        //  A failure (null) is thrown inside the factory so that it isn't cached
                        return await Cache.GetOrUpdateAsync(key, _ =>
                            InternalUncachedHashOrThrowAsync(filename, isWeb)).ConfigureAwait(false);
                    }
                }
                catch (HashFailedException)
                {
                    return null;
                }
                catch
                {
                }
            }
            return await InternalUncachedHashAsync(filename, isWeb).ConfigureAwait(false);
        }

        /// <summary>
        /// Thrown inside the memory cache factory when the hash couldn't be computed (so that the failure isn't cached)
        /// </summary>
        sealed class HashFailedException : Exception
        {
        }

        static async Task<String> InternalUncachedHashOrThrowAsync(String filename, bool isWeb)
            => await InternalUncachedHashAsync(filename, isWeb).ConfigureAwait(false) ?? throw new HashFailedException();

        static async Task<String> InternalUncachedHashAsync(String filename, bool isWeb)
        {
            var keyName = await GetCacheKeyAsync(filename, isWeb).ConfigureAwait(false);
            if (keyName == null)
                return null;
            var d = GetCacheFolder(filename);
            var fn = Path.Combine(d, keyName + ".txt");
            try
            {
                var ci = new FileInfo(fn);
                if (ci.Exists)
                {

                    var s = await FileExt.ReadTextAsync(fn, Encoding.ASCII).ConfigureAwait(false);
                    if (s.Length == 26)
                    {
                        PathExt.TouchAccess(ci);
                        return s;
                    }
                }
            }
            catch
            {
            }
            String text;
            try
            {
                if (isWeb)
                {
                    var client = WebTools.HttpClient;
                    using var request = new HttpRequestMessage(HttpMethod.Get, filename);
                    using var response = await client.SendAsync(request).ConfigureAwait(false);
                    // Ensure we got a successful response
                    if (!response.IsSuccessStatusCode)
                        return null;

                    using (var s = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        text = HashTools.GetHashString16(await MD5.HashDataAsync(s).ConfigureAwait(false));

                }
                else
                {
                    text = await UncachedGetHashAsync(filename).ConfigureAwait(false);
                }
            }
            catch
            {
                return null;
            }
            WriteCacheFile(fn, text);
            return text;
        }




        #region Helpers

        /// <summary>
        /// Write a hash to a cache file atomically: the text is written to a unique temp file ("&lt;cache file&gt;.&lt;guid&gt;.tmp") in the same folder, that is then renamed to the cache file name.
        /// The cache file is never truncated or rewritten in place, so a reader sees either the old or the new file (on Linux a concurrent reader keeps reading the old file).
        /// Concurrent writers of the same key are safe (they write the same text, the last rename wins).
        /// Failures are ignored and the temp file is deleted (ex: on Windows the rename fails while someone else has the cache file open).
        /// </summary>
        /// <param name="fn">The cache file name</param>
        /// <param name="text">The hash to write</param>
        static void WriteCacheFile(String fn, String text)
        {
            var tmp = String.Concat(fn, ".", Guid.NewGuid().ToString("N"), TempExt);
            try
            {
                File.WriteAllText(tmp, text, Encoding.ASCII);
                File.Move(tmp, fn, true);
            }
            catch
            {
                try
                {
                    File.Delete(tmp);
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// The extension of temp files (left behind if the process dies between the write and the rename, deleted at process exit after an hour)
        /// </summary>
        const String TempExt = ".tmp";


        /// <summary>
        /// The functions used to determine if the file is a web file or a local file.
        /// A file is a web file if it starts with "http://" or "https://" (case sensitive).
        /// </summary>
        /// <param name="filename">The file name or url, null is treated as an empty string</param>
        /// <returns>True if the file will be downloaded</returns>
        public static bool IsWeb(string filename)
        {
            var s = filename.AsSpan();
            var t = s.IndexOf("://", StringComparison.Ordinal);
            if (t < 0)
                return false;
            var x = s.Slice(0, t);
            return x.SequenceEqual("http") || x.SequenceEqual("https");
        }


        static async Task<String> GetWebKey(String url)
        {
            try
            {
                var client = WebTools.HttpClient;
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                // Only the headers are needed, don't download the content
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                // Ensure we got a successful response
                if (!response.IsSuccessStatusCode)
                    return null;
                var h = response.Headers;
                // Last-Modified and Content-Length are content headers (never found in the response headers)
                var ch = response.Content.Headers;
                String lm = null;
                if (ch.TryGetValues("Last-Modified", out var lmh))
                    lm = lmh.FirstOrDefault();
                if (h.TryGetValues("ETag", out var eth))
                    lm = lm == null ? eth.FirstOrDefault() : String.Join('|', lm, eth.FirstOrDefault());
                if (lm == null)
                    lm = DateOnly.FromDateTime(DateTime.UtcNow).ToString();
                long length = 0;
                if (ch.TryGetValues("Content-Length", out var x2))
                    long.TryParse(x2.FirstOrDefault() ?? "0", out length);
                return String.Join('|', url, lm, length);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Given a file, compute name for meta data.
        /// The key is a hash (26 chars) of the full name, creation time, last write time (ticks) and length of the file.
        /// </summary>
        /// <param name="filename">The existing file to get the hash of the content</param>
        /// <returns>The key name for this file, null if the file doesn't exist or is invalid</returns>
        public static String GetCacheKey(String filename)
        {
            try
            {
                return GetCacheKey(new FileInfo(filename));
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Compute the cache key for a file.
        /// Same as hashing String.Join('|', fi.FullName, fi.CreationTimeUtc.Ticks, fi.LastWriteTimeUtc.Ticks, fi.Length) (invariant culture), but without any heap allocations (for normal path lengths).
        /// The times are written as ticks (full resolution), so that a same length rewrite within a second gets a new key.
        /// </summary>
        /// <param name="fi">The file</param>
        /// <returns>The key or null if the file doesn't exist</returns>
        [SkipLocalsInit]
        static String GetCacheKey(FileInfo fi)
        {
            if (!fi.Exists)
                return null;
            var fullName = fi.FullName;
            Span<Byte> keyHash = stackalloc Byte[MD5.HashSizeInBytes];
            Span<Char> temp = stackalloc Char[1024];
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (temp.TryWrite(inv, $"{fullName}|{fi.CreationTimeUtc.Ticks}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}", out var written))
            {
                MD5.HashData(MemoryMarshal.AsBytes(temp.Slice(0, written)), keyHash);
            }
            else
            {
                var keyName = String.Create(inv, $"{fullName}|{fi.CreationTimeUtc.Ticks}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}");
                MD5.HashData(MemoryMarshal.AsBytes(keyName.AsSpan()), keyHash);
            }
            return HashTools.GetHashString16(keyHash);
        }


        /// <summary>
        /// Given a file, compute name for meta data.
        /// The key is a hash (26 chars) of the full name, creation time, last write time and length of the file (same as <see cref="GetCacheKey(string)"/>).
        /// </summary>
        /// <param name="filename">The existing file to get the hash of the content (not used, the file info is used)</param>
        /// <param name="fi">File information</param>
        /// <returns>The key name for this file, null if the file doesn't exist or is invalid (or if <paramref name="fi"/> is null)</returns>
        public static Task<String> GetCacheKeyAsync(String filename, FileInfo fi)
        {
            String keyName;
            try
            {
                keyName = GetCacheKey(fi);
            }
            catch
            {
                keyName = null;
            }
            return keyName == null ? NullTask : Task.FromResult(keyName);
        }

        static readonly Task<String> NullTask = Task.FromResult<String>(null);

        /// <summary>
        /// Given a file, compute name for meta data.
        /// For a local file the key is a hash (26 chars) of the full name, creation time, last write time and length of the file (same as <see cref="GetCacheKey(string)"/>).
        /// For a web file the key is a hash of the url, the Last-Modified and ETag headers and the Content-Length (a GET request is made, but only the headers are read).
        /// </summary>
        /// <param name="filename">The existing file (or url) to get the hash of the content</param>
        /// <param name="isWeb">Set to true if the file is on the web</param>
        /// <returns>The key name for this file, null if the file doesn't exist, is invalid or the request failed</returns>
        public static async Task<String> GetCacheKeyAsync(String filename, bool isWeb = false)
        {
            String keyName;
            if (isWeb)
            {
                keyName = await GetWebKey(filename).ConfigureAwait(false);
                if (keyName == null)
                    return null;
            }
            else
            {
                try
                {
                    var fi = new FileInfo(filename);
                    return await GetCacheKeyAsync(filename, fi).ConfigureAwait(false);
                }
                catch
                {
                    return null;
                }
            }
            Span<Byte> keyHash = stackalloc Byte[MD5.HashSizeInBytes];
            MD5.HashData(MemoryMarshal.AsBytes(keyName.AsSpan()), keyHash);
            return HashTools.GetHashString16(keyHash);
        }

        /// <summary>
        /// Get the location of the cache folder, create one if none exist
        /// </summary>
        /// <param name="filename">The file to get the cache folder for (the folder is selected based on the location of the file)</param>
        /// <returns>The cache folder to use for the file</returns>
        public static String GetCacheFolder(String filename)
            => Folders.SelectFolder(C.P, filename);

        #endregion//Helpers

        #region Internal

        /// <summary>
        /// Holds the cache folders and deletes cache files that haven't been accessed for 30 days when the process exits (each folder at most once per hour, see <see cref="PruneThrottle"/>)
        /// </summary>
        sealed class CleanUp
        {
            /// <summary>
            /// The cache folders (from the "FileHashFolders" config key, or the shared folders)
            /// </summary>
            public readonly String[] P = Folders.FromConfig("FileHashFolders", Folders.AllSharedFolders, "FileHash", true);

            public CleanUp()
            {
                AppDomain.CurrentDomain.ProcessExit += CurrentDomain_ProcessExit;
            }

            void CurrentDomain_ProcessExit(object sender, EventArgs e)
            {
                var now = DateTime.UtcNow;
                var killOlderThan = now.AddDays(-30);
                var killTempOlderThan = now.AddHours(-1);
                foreach (var folder in P)
                {
                    try
                    {
                        //  At most once per hour per folder (shared by all processes), the folder can hold a lot of files
                        if (!PruneThrottle.TryClaim(folder))
                            continue;
                        //  Use the times from the enumeration (a FileInfo per path is a file system call per file)
                        var di = new DirectoryInfo(folder);
                        foreach (var fi in di.EnumerateFiles("*.txt", SearchOption.TopDirectoryOnly))
                        {
                            try
                            {
                                if (PathExt.IsUnusedSince(fi, killOlderThan))
                                    fi.Delete();
                            }
                            catch
                            {
                            }
                        }
                        //  Temp files of interrupted cache writes
                        foreach (var fi in di.EnumerateFiles("*" + TempExt, SearchOption.TopDirectoryOnly))
                        {
                            try
                            {
                                if (PathExt.IsUnchangedSince(fi, killTempOlderThan))
                                    fi.Delete();
                            }
                            catch
                            {
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }

        static readonly CleanUp C = new CleanUp();


        #endregion//Internal
    }


}


