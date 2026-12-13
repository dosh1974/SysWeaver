using SysWeaver.Compression;

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Net
{

    /// <summary>
    /// A transformer that can replace the handler of a file served by <see cref="FileHttpServerModule"/>, selected by the query string of the request
    /// (ex: "image.png?Thumb64x64" for a transformer registered with the key "Thumb64x64").
    /// Register using <see cref="FileHttpServerModule.AddFileTransformer(string, IFileTransformer)"/>.
    /// </summary>
    public interface IFileTransformer
    {
        /// <summary>
        /// Return a request handler for a given file.
        /// </summary>
        /// <param name="key">The key as registered (the query string of the request, without the '?')</param>
        /// <param name="mime">The mime type of the file and a flag that is true if the type is compressible</param>
        /// <param name="fi">File information (may be a pre-compressed variant of the requested file, see <paramref name="decoder"/>)</param>
        /// <param name="options">Request options of the disc folder that the file belongs to</param>
        /// <param name="isAccepted">True if the file isn't pre-compressed or if the pre-compressed format is accepted by the client</param>
        /// <param name="decoder">Non-null if the file is pre-compressed, else null</param>
        /// <param name="updateAccessTime">If true, the file's access time should be updated whenever the file is read</param>
        /// <param name="isDynamic">If true, the file is probably changed frequently</param>
        /// <returns>Must return a valid request handler</returns>
        /// <remarks>
        /// Called concurrently. The returned handler may be cached by the module for a few seconds.
        /// The returned value task is consumed exactly once.
        /// </remarks>
        ValueTask<IHttpRequestHandler> Modify(String key, Tuple<String, bool> mime, FileInfo fi, RequestOptions options, bool isAccepted, ICompDecoder decoder, bool updateAccessTime, bool isDynamic);
    }

    /// <summary>
    /// A http server module that serves files from one or more disc folders, mapped to web folders (GET and HEAD requests only).
    /// </summary>
    /// <remarks>
    /// Several disc folders can be mapped to the same web folder, the most recently added folder is searched first.
    /// Longer (more specific) web folders are matched before shorter ones.
    /// Optionally serves pre-compressed variants (ex: "file.js.br") in place of the original file, and supports "virtual" files that only exist pre-compressed.
    /// Query strings can select an <see cref="IFileTransformer"/> (ex: thumbnails).
    /// Folders can be added and removed at runtime (thread safe), handler lookups are cached for a few seconds.
    /// </remarks>
    public sealed class FileHttpServerModule : IHttpServerModule, IPerfMonitored
    {

        delegate ValueTask<IHttpRequestHandler> FtDel(String key, Tuple<String, bool> mime, FileInfo fi, RequestOptions options, bool isAccepted, ICompDecoder decoder, bool updateAccessTime, bool isDynamic);

        /// <summary>
        /// Create a file server module.
        /// </summary>
        /// <param name="p">Parameters (null to use defaults, i.e no folders)</param>
        /// <remarks>
        /// Folders whose disc folder doesn't exist are silently ignored.
        /// If <see cref="FileHttpServerModuleParams.CacheSeconds"/> is positive, handler lookups are cached for that many seconds (folder changes clear the cache).
        /// </remarks>
        public FileHttpServerModule(FileHttpServerModuleParams p = null)
        {
            FileTransformersLookup = FileTransformers.GetAlternateLookup<ReadOnlySpan<Char>>();
            p = p ?? new FileHttpServerModuleParams();
            PerfMon.Enabled = p.PerMon;
            var f = p.Folders;
            if (f != null)
            {
                foreach (var x in f)
                    AddFolder(x);
            }
            var c = p.CacheSeconds;
            //  (where the file system ignores the case; on Linux it already refuses a wrong case)
            if (p.CaseSensitive && FileSystemIgnoresCase)
                Names = new FolderNames(c);
            if (c > 0)
            {
                Cache = new(TimeSpan.FromSeconds(c));
                AsyncHandler = InternalCachedHandler;
            }else
            {
                AsyncHandler = InternalUncachedHandler;
            }
        }

        /// <summary>
        /// Performance monitor of this module.
        /// </summary>
        public PerfMonitor PerfMon { get; private set; } = new PerfMonitor(nameof(FileHttpServerModule));


        /// <summary>
        /// Change the disc path of an already added disc folder (keeping all other options).
        /// </summary>
        /// <param name="webFolder">The web folder that the disc folder is mapped to (ex: "site/"), leading and trailing '/' are handled as in <see cref="AddFolder"/> ("" is the root web folder)</param>
        /// <param name="currentDiscFolder">The current full path of the disc folder (as stored, without a trailing separator)</param>
        /// <param name="newDiscFolder">The new full path (no trailing separator)</param>
        /// <returns>True if the folder was found and changed</returns>
        /// <remarks>
        /// The disc-to-web lookup used by <see cref="LocalToWeb(string)"/> is updated and the handler cache is cleared.
        /// </remarks>
        public bool ChangeDiscFolder(String webFolder, String currentDiscFolder, String newDiscFolder)
        {
            webFolder = (webFolder ?? "").Trim('/');
            if (webFolder.Length > 0)
                webFolder += '/';
            var r = WebFolders;
            lock (r)
            {
                if (!r.TryGetValue(webFolder, out var rs))
                    return false;
                var wt = rs.DiscFolders.FirstOrDefault(x => x.Path.FastEquals(currentDiscFolder));
                if (wt == null)
                    return false;
                wt.Path = newDiscFolder;
                UpdateFolderLookups(r);
            }
            return true;
        }

        /// <summary>
        /// Rebuild the ordered folders and the disc-to-web lookups from all web folders, and clear the handler cache.
        /// Must be called while holding the <see cref="WebFolders"/> lock.
        /// </summary>
        void UpdateFolderLookups(ConcurrentDictionary<String, WebFolder> r)
        {
            var ordered = r.OrderByDescending(x => x.Key.Length).ToArray();
            Dictionary<String, String> discToWeb = new(StringComparer.Ordinal);
            foreach (var x in ordered)
                foreach (var y in x.Value.DiscFolders)
                    discToWeb.TryAdd(y.Path + Path.DirectorySeparatorChar, x.Value.Url);
            HavePreCompressed = ordered.Any(x => x.Value.DiscFolders.Any(y => y.AssumePreCompressed));
            DeepestDiscFolders = ordered.SelectMany(x => x.Value.DiscFolders).OrderByDescending(x => x.Path.Length).ToArray();
            OrderedFolders = ordered;
            DiscToWeb = discToWeb;
            DiscToWebPrefix = StringTree.Build(discToWeb.Keys);
            Cache?.Clear();
        }

        /// <summary>
        /// True if any disc folder have <see cref="DiscFolder.AssumePreCompressed"/> set, the cached handler lookups then depends on the encodings accepted by the client.
        /// </summary>
        volatile bool HavePreCompressed;

        /// <summary>
        /// Get a bit mask of the encodings accepted by the client, only the supported encodings are included (the others doesn't affect the selection in <see cref="GetSmallestPreComp"/>).
        /// </summary>
        /// <param name="acceptedEncoders">The encodings accepted by the client</param>
        /// <returns>A bit mask of the accepted supported encodings (bit i = <see cref="CompManager.HttpCodes"/>[i])</returns>
        static ulong GetAcceptedMask(IReadOnlySet<String> acceptedEncoders)
        {
            if ((acceptedEncoders == null) || (acceptedEncoders.Count <= 0))
                return 0;
            ulong mask = 0;
            int bit = 0;
            foreach (var code in CompManager.HttpCodes)
            {
                //  More than 64 supported encodings isn't realistic, any more are ignored
                if (bit >= 64)
                    break;
                if (acceptedEncoders.Contains(code))
                    mask |= 1UL << bit;
                ++bit;
            }
            return mask;
        }

        /// <summary>
        /// The key of a cached handler lookup: the local url, the key of the file transformer selected by the query string (null for none)
        /// and, when any disc folder is pre-compressed (<see cref="WithMask"/>), the encodings accepted by the client.
        /// </summary>
        /// <remarks>
        /// Equivalent to the string key url + ["?" + ftKey] + ["\n" + mask in hex] (a local url never contains a '?', the query string starts at the first '?' of the decoded url,
        /// and the hex mask never contains a '\n', so two requests share a string key exactly when they share this key), without allocating a string per request.
        /// </remarks>
        readonly record struct CacheKey(String Url, String FtKey, bool WithMask, ulong Mask);

        /// <summary>
        /// Add a folder (prefer to add folders using the constructor params).
        /// The added disc folder is searched before any previously added disc folders mapped to the same web folder.
        /// </summary>
        /// <param name="folder">The folder to add, a null <see cref="FileHttpServerModuleFolder.DiscFolder"/> means "web" (relative to the current directory)</param>
        /// <returns>True if the folder was added, false if the disc folder doesn't exist</returns>
        /// <remarks>Thread safe. Cached handler lookups are cleared.</remarks>
        public bool AddFolder(FileHttpServerModuleFolder folder)
        {
            //  Path variables are resolved (ex: "$(ExecutableDir)/../web")
            var df = PathTemplate.Resolve(folder.DiscFolder ?? "web");
            var di = new DirectoryInfo(df);
            if (!di.Exists)
                return false;
            df = di.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var webFolder = (folder.WebFolder ?? "").Trim('/');
            if (webFolder.Length > 0)
                webFolder += '/';
            var r = WebFolders;
            lock (r)
            {
                if (!r.TryGetValue(webFolder, out var rs))
                {
                    rs = new WebFolder(webFolder);
                    r[webFolder] = rs;
                }
                rs.DiscFolders = rs.DiscFolders.PushFront(new DiscFolder(df, folder));
                UpdateFolderLookups(r);
            }
            return true;
        }

        Dictionary<String, String> DiscToWeb;
        StringTree DiscToWebPrefix;

        /// <summary>
        /// Remove a folder previously added (matched on the web folder and the full path of the disc folder).
        /// </summary>
        /// <param name="folder">The folder to remove</param>
        /// <returns>True if the folder was found and removed</returns>
        /// <remarks>Thread safe. Cached handler lookups are cleared.</remarks>
        public bool RemoveFolder(FileHttpServerModuleFolder folder)
        {
            if (folder == null)
                return false;
            //  Path variables are resolved (ex: "$(ExecutableDir)/../web")
            var df = PathTemplate.Resolve(folder.DiscFolder ?? "web");
            var di = new DirectoryInfo(df);
            df = di.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var webFolder = (folder.WebFolder ?? "").Trim('/');
            if (webFolder.Length > 0)
                webFolder += '/';
            var r = WebFolders;
            lock (r)
            {
                if (!r.TryGetValue(webFolder, out var rs))
                    return false;
                var t = rs.DiscFolders;
                var i = t.IndexOf(x => x.Path.FastEquals(df));
                if (i < 0)
                    return false;
                t = t.RemoveAt(i);
                rs.DiscFolders = t;
                if (t.Length <= 0)
                    r.TryRemove(webFolder, out _);
                UpdateFolderLookups(r);
            }
            return true;
        }

        /// <summary>
        /// Map a local url (relative to the server root, no leading '/') to the full path of an existing file on disc.
        /// </summary>
        /// <param name="url">The local url, ex: "site/images/logo.png"</param>
        /// <returns>The full path of the first matching existing file, or null if no such file exists</returns>
        /// <remarks>
        /// Paths that resolve to a location outside of a disc folder (ex: ".." segments or rooted paths) are ignored.
        /// Pre-compressed variants are not considered.
        /// </remarks>
        public String WebToLocal(String url)
        {
            var f = OrderedFolders;
            if (f == null)
                return null;
            foreach (var webFolder in f)
            {
                var rootFolder = webFolder.Key;
                if (!url.StartsWith(rootFolder, StringComparison.Ordinal))
                    continue;
                //  Same as ToDiscPath(url.Substring(rootFolder.Length)) using at most one allocation
                var localDiscPath = GetLocalDiscPath(url, rootFolder.Length);
                foreach (var discFolder in webFolder.Value.DiscFolders)
                {
                    var absPath = SafeCombine(discFolder.Path, localDiscPath);
                    if ((absPath != null) && File.Exists(absPath) && HasDiscCase(absPath, discFolder.Path.Length))
                        return absPath;
                }

            }
            return null;
        }

        /// <summary>
        /// Map the full path of a file on disc to the local url that serves it.
        /// </summary>
        /// <param name="localFile">The full path of a file</param>
        /// <returns>The local url (no leading '/') or null if the file isn't inside any added disc folder</returns>
        public String LocalToWeb(String localFile)
        {
            var tree = DiscToWebPrefix;
            if (tree == null)
                return null;
            var p = tree.StartsWithAny(localFile);
            if (p == null)
                return null;
            var look = DiscToWeb;
            if (!look.TryGetValue(p, out var web))
                return null;
            //  Same as web + localFile.Substring(p.Length).Replace('\\', '/') using a single allocation
            web ??= "";
            var offset = p.Length;
            return String.Create(web.Length + localFile.Length - offset, (web, localFile, offset), static (dst, s) =>
            {
                s.web.CopyTo(dst);
                var rest = dst.Slice(s.web.Length);
                s.localFile.AsSpan(s.offset).CopyTo(rest);
                rest.Replace('\\', '/');
            });

            /*foreach (var x in Repos)
            {
                var f = x.Value.Item1.ExposeFolder;
                if (f == null)
                    continue;
                var df = f.DiscFolder + Path.DirectorySeparatorChar;
                if (!localFile.StartsWith(df))
                    continue;
                return localFile.Substring(df.Length).Replace('\\', '/');
            }
            return null;
            */
        }


        const int ValidMethods = (1 << (int)HttpServerMethods.GET) | (1 << (int)HttpServerMethods.HEAD);

        /// <summary>
        /// Not used, this module always supplies an <see cref="AsyncHandler"/>.
        /// </summary>
        /// <param name="context">The request</param>
        /// <returns>Never returns</returns>
        /// <exception cref="NotImplementedException">Always thrown</exception>
        public IHttpRequestHandler Handler(HttpServerRequest context)
            => throw new NotImplementedException();

        /// <summary>
        /// A cached handler lookup: the file that a local url resolved to (null if not found).
        /// </summary>
        sealed class CachedFile
        {
            public CachedFile(String path, Tuple<String, bool> mime, DiscFolder folder, bool isAccepted, ICompDecoder decoder)
            {
                Path = path;
                Mime = mime;
                Folder = folder;
                IsAccepted = isAccepted;
                Decoder = decoder;
            }
            public readonly String Path;
            public readonly Tuple<String, bool> Mime;
            public readonly DiscFolder Folder;
            public readonly bool IsAccepted;
            public readonly ICompDecoder Decoder;
        }

        readonly FastMemCache<CacheKey, CachedFile> Cache;


        /// <summary>
        /// A completed value task with a null handler (the request isn't handled by this module).
        /// </summary>
        static readonly ValueTask<IHttpRequestHandler> NullHandlerTask = default;

        /// <summary>
        /// Creates the cache entry of a local url on a cache miss (static, the url and the request are passed as the state, no closure per request).
        /// </summary>
        static readonly Func<CacheKey, FileHttpServerModule, ValueTuple<String, HttpServerRequest>, Task<CachedFile>> FindFileFn =
            static (_, m, s) => Task.FromResult(m.FindFile(s.Item1, s.Item2));

        /// <summary>
        /// Span lookup of <see cref="FileTransformers"/>, the query string is only allocated if it selects a transformer.
        /// </summary>
        readonly ConcurrentDictionary<String, FtDel>.AlternateLookup<ReadOnlySpan<Char>> FileTransformersLookup;

        /// <summary>
        /// Look up the file transformer selected by the query string of a request.
        /// </summary>
        /// <param name="ftKey">The registered key of the transformer (equals the query string), null if no transformer was selected</param>
        /// <param name="context">The request</param>
        /// <returns>The file transformer, or null if there is no query string or it doesn't select a transformer</returns>
        FtDel GetFileTransformer(out String ftKey, HttpServerRequest context)
        {
            //  QueryStringStart is 0 when there is no query string
            var qs = context.QueryStringStart;
            //  A query longer than every transformer key can't select one (ex: the json value of an api GET): no hash of it, nothing to do without transformers
            if ((qs > 0) && ((context.Url.Length - qs) <= Volatile.Read(ref MaxFtKeyLength)) && FileTransformersLookup.TryGetValue(context.Url.AsSpan(qs), out ftKey, out var ft))
                return ft;
            ftKey = null;
            return null;
        }

        /// <summary>
        /// Invoke a file transformer, the returned value task is faulted if the transformer throws (like awaiting it in an async method).
        /// </summary>
        static ValueTask<IHttpRequestHandler> Transform(FtDel ft, String ftKey, Tuple<String, bool> mime, FileInfo fi, DiscFolder df, bool isAccepted, ICompDecoder decoder)
        {
            try
            {
                return ft(ftKey, mime, fi, df, isAccepted, decoder, df.UpdateAccessTime, df.IsDynamic);
            }
            catch (Exception ex)
            {
                return ValueTask.FromException<IHttpRequestHandler>(ex);
            }
        }

        ValueTask<IHttpRequestHandler> InternalCachedHandler(HttpServerRequest context)
        {
            //  Not an async method: a cache hit completes synchronously (no state machine, closure, delegate or task per request), exceptions are returned in the value task
            try
            {
                if (((ValidMethods >> (int)context.HttpMethod) & 1) == 0)
                    return NullHandlerTask;
                var url = context.LocalUrl;
                //  A url that isn't inside any web folder maps to no file (FindFileInfo only looks in the folders it starts with): no cache key or look up
                //  (ex: every api call when the files are served from sub folders, or a module without folders)
                if ((url != null) && !InAnyFolder(url))
                    return NullHandlerTask;
                //  The handler depends on the file transformer (selected by the query string), so include the query in the key when it selects one (the local url never contains a '?')
                var fileTransformer = GetFileTransformer(out var ftKey, context);
                //  The pre-compressed file to serve is selected using the encodings accepted by the client
                var withMask = HavePreCompressed;
                //  A null url was a null string key only without a mask and a transformer (ArgumentNullException), else it was concatenated as ""
                var cacheKey = new CacheKey(url ?? (withMask || (ftKey != null) ? "" : throw new ArgumentNullException("key")), ftKey, withMask, withMask ? GetAcceptedMask(context.AcceptedEncoders) : 0);
                fileTransformer ??= NoFT;
                //  Only the location of the file is cached, the handler is created per request, since a FileInfo only reads the file state (time and size, used for the etag) once
                var t = Cache.GetOrUpdateAsync(cacheKey, FindFileFn, this, ValueTuple.Create(url, context));
                if (!t.IsCompletedSuccessfully)
                    return CachedHandlerAsync(t, fileTransformer, ftKey);
                return GetHandler(t.Result, fileTransformer, ftKey);
            }
            catch (Exception ex)
            {
                return ValueTask.FromException<IHttpRequestHandler>(ex);
            }
        }

        /// <summary>
        /// True if the local url starts with any web folder (the same test as <see cref="FindFileInfo"/>)
        /// </summary>
        bool InAnyFolder(String url)
        {
            var f = OrderedFolders;
            if (f == null)
                return false;
            foreach (var x in f)
                if (url.FastStartsWith(x.Key))
                    return true;
            return false;
        }

        static ValueTask<IHttpRequestHandler> GetHandler(CachedFile cf, FtDel fileTransformer, String ftKey)
        {
            if (cf == null)
                return NullHandlerTask;
            return Transform(fileTransformer, ftKey, cf.Mime, new FileInfo(cf.Path), cf.Folder, cf.IsAccepted, cf.Decoder);
        }

        static async ValueTask<IHttpRequestHandler> CachedHandlerAsync(ValueTask<CachedFile> t, FtDel fileTransformer, String ftKey)
        {
            var cf = await t.ConfigureAwait(false);
            return await GetHandler(cf, fileTransformer, ftKey).ConfigureAwait(false);
        }

        /// <summary>
        /// Get the relative disc path of a local url (from an index), with the '/' replaced by the directory separator, using at most one allocation.
        /// </summary>
        static String GetLocalDiscPath(String url, int start)
        {
            var c = Path.DirectorySeparatorChar;
            if ((c == '/') || (url.IndexOf('/', start) < 0))
                return url.Substring(start);
            return String.Create(url.Length - start, (url, start, c), static (dst, s) =>
            {
                s.url.AsSpan(s.start).CopyTo(dst);
                dst.Replace('/', s.c);
            });
        }

        /// <summary>
        /// Find the file (or pre-compressed variant) that a local url maps to.
        /// </summary>
        /// <param name="mime">The mime type of the requested file</param>
        /// <param name="discFolder">The disc folder of the file</param>
        /// <param name="isAccepted">True if the file isn't pre-compressed or if the pre-compressed format is accepted by the client</param>
        /// <param name="decoder">Non-null if the file is pre-compressed</param>
        /// <param name="url">The local url</param>
        /// <param name="context">The request</param>
        /// <returns>The (existing) file, null if not found</returns>
        FileInfo FindFileInfo(out Tuple<String, bool> mime, out DiscFolder discFolder, out bool isAccepted, out ICompDecoder decoder, String url, HttpServerRequest context)
        {
            var f = OrderedFolders;
            if (f != null)
            {
                foreach (var webFolder in f)
                {
                    var rootFolder = webFolder.Key;
                    if (!url.FastStartsWith(rootFolder))
                        continue;
                    var localDiscPath = GetLocalDiscPath(url, rootFolder.Length);
                    foreach (var df in webFolder.Value.DiscFolders)
                    {
                        var absPath = SafeCombine(df.Path, localDiscPath);
                        if (absPath == null)
                            continue;
                        var fi = new FileInfo(absPath);
                        decoder = null;
                        isAccepted = true;
                        if (df.AssumePreCompressed)
                        {
                            var ti = GetSmallestPreComp(out decoder, out isAccepted, absPath, context.AcceptedEncoders, fi.Exists ? fi.LastWriteTimeUtc : null);
                            //  A copy the client doesn't accept is only used without the file (decompressed for the client): the file is the same content
                            //  without the work, and smaller when the copy isn't the compressed file (ex: a png's copy is a compressed uncompressed png)
                            if ((ti != null) && ((!fi.Exists) || (isAccepted && (ti.Length < fi.Length))))
                            {
                                fi = ti;
                            }
                            else
                            {
                                decoder = null;
                                isAccepted = ti == null;
                            }
                        }
                        if (!fi.Exists)
                            continue;
                        //  (CaseSensitive: a url in another letter case than the file on disc finds nothing here, as on Linux)
                        if (!HasDiscCase(fi.FullName, df.Path.Length))
                            continue;
                        //  GetMimeType lower cases the extension (on the stack), the extension of the requested file (not of a pre-compressed variant)
                        mime = MimeTypeMap.GetMimeType(GetExtension(absPath));
                        //  The deepest disc folder that holds the file decides (its auth, caching ...): a protected folder inside the disc folder of a public
                        //  one is still protected when the file is asked for through the public web folder (on Windows also in another letter case)
                        discFolder = GoverningFolder(absPath, df);
                        return fi;
                    }
                }
            }
            mime = null;
            discFolder = null;
            isAccepted = false;
            decoder = null;
            return null;
        }

        /// <summary>
        /// Find the file (or pre-compressed variant) that a local url maps to.
        /// </summary>
        /// <param name="url">The local url</param>
        /// <param name="context">The request</param>
        /// <returns>The file location, null if not found</returns>
        CachedFile FindFile(String url, HttpServerRequest context)
        {
            var fi = FindFileInfo(out var mime, out var df, out var isAccepted, out var decoder, url, context);
            return fi == null ? null : new CachedFile(fi.FullName, mime, df, isAccepted, decoder);
        }

        ValueTask<IHttpRequestHandler> InternalUncachedHandler(HttpServerRequest context)
        {
            //  Not an async method (no state machine or task per request), exceptions are returned in the value task
            try
            {
                if (((ValidMethods >> (int)context.HttpMethod) & 1) == 0)
                    return NullHandlerTask;
                var fi = FindFileInfo(out var mime, out var df, out var isAccepted, out var decoder, context.LocalUrl, context);
                if (fi == null)
                    return NullHandlerTask;
                var fileTransformer = GetFileTransformer(out var ftKey, context) ?? NoFT;
                return Transform(fileTransformer, ftKey, mime, fi, df, isAccepted, decoder);
            }
            catch (Exception ex)
            {
                return ValueTask.FromException<IHttpRequestHandler>(ex);
            }
        }

        /// <summary>
        /// The handler lookup (always set): returns a handler for GET/HEAD requests whose local url maps to an existing file (or pre-compressed variant), else null.
        /// The query string (if any) selects a registered <see cref="IFileTransformer"/>.
        /// </summary>
        public Func<HttpServerRequest, ValueTask<IHttpRequestHandler>> AsyncHandler { get; init; }



        #region File transforms


        static readonly FtDel NoFT = (fileTransform, mime, fi, discFolder, isAccepted, decoder, updateAccessTime, isDynamic) => new ValueTask<IHttpRequestHandler>(new FileHttpRequestHandler(mime, fi, discFolder, isAccepted, decoder, updateAccessTime, isDynamic));

        /// <summary>
        /// Register a file transformer, used when a file is requested with a query string that equals the <paramref name="suffix"/>.
        /// </summary>
        /// <param name="suffix">The query string (without the '?') that selects the transformer, case sensitive</param>
        /// <param name="t">The transformer</param>
        /// <returns>True if added, false if a transformer is already registered for the suffix</returns>
        /// <exception cref="ArgumentNullException"><paramref name="t"/> is null (debug builds only; release builds throw a <see cref="NullReferenceException"/>)</exception>
        public bool AddFileTransformer(String suffix, IFileTransformer t)
        {
#if DEBUG
            ArgumentNullException.ThrowIfNull(t);
#endif//DEBUG
            //  (the bound is raised before the transformer can be found, and never lowered: a removed key only costs a lookup)
            var len = suffix?.Length ?? 0;
            int cur;
            while (len > (cur = Volatile.Read(ref MaxFtKeyLength)))
                if (Interlocked.CompareExchange(ref MaxFtKeyLength, len, cur) == cur)
                    break;
            return FileTransformers.TryAdd(suffix, t.Modify);
        }

        /// <summary>
        /// The length of the longest key added with <see cref="AddFileTransformer"/> (an upper bound, see <see cref="GetFileTransformer"/>)
        /// </summary>
        int MaxFtKeyLength;

        /// <summary>
        /// Remove a file transformer.
        /// </summary>
        /// <param name="suffix">The query string that the transformer was registered with</param>
        /// <returns>True if removed</returns>
        public bool RemoveFileTransformer(String suffix) => FileTransformers.TryRemove(suffix, out var t);

        readonly ConcurrentDictionary<String, FtDel> FileTransformers = new ConcurrentDictionary<string, FtDel>(StringComparer.Ordinal);

        #endregion//File transforms


        readonly ConcurrentDictionary<String, WebFolder> WebFolders = new(StringComparer.Ordinal);
        

        KeyValuePair<String, WebFolder>[] OrderedFolders;

        /// <summary>
        /// Every disc folder, the longest path first (see <see cref="GoverningFolder"/>)
        /// </summary>
        DiscFolder[] DeepestDiscFolders;

        /// <summary>
        /// The disc folder whose options apply to a file: the deepest disc folder that holds it (compared as the file system does: case insensitive
        /// on Windows), at least the folder it was found in. A file is governed by the same folder whatever web folder (or letter case) it was asked for with.
        /// </summary>
        /// <param name="fullPath">The full path of the file</param>
        /// <param name="foundIn">The disc folder the file was found in</param>
        /// <returns>The disc folder</returns>
        internal DiscFolder GoverningFolder(String fullPath, DiscFolder foundIn)
        {
            var all = DeepestDiscFolders;
            if (all == null)
                return foundIn;
            var minLen = foundIn.Path.Length;
            foreach (var x in all)
            {
                var p = x.Path;
                var l = p.Length;
                if (l <= minLen)
                    break;
                if ((fullPath.Length > l) && (fullPath[l] == Path.DirectorySeparatorChar) && fullPath.StartsWith(p, PathComparison))
                    return x;
            }
            return foundIn;
        }


        /// <summary>
        /// The number of web folders served by this module.
        /// </summary>
        /// <returns>A short text for debugging.</returns>
        public override string ToString() => String.Concat(
            nameof(WebFolders), ": ", WebFolders.Count);

        #region Helpers

        static Func<String, String> GetToDiscPath()
        {
            var c = Path.DirectorySeparatorChar;
            if (c == '/')
                return x => x;
            return x => x.Replace('/', c);
        }

        static Func<String, String> GetToUrlPath()
        {
            var c = Path.DirectorySeparatorChar;
            if (c == '/')
                return x => x;
            return x => x.Replace(c, '/');
        }


        static readonly Func<String, String> ToDiscPath = GetToDiscPath();

        /// <summary>
        /// Chars that are never allowed in the (url decoded) relative disc path: NUL, and on Windows ':' (drive letters and alternate data streams).
        /// </summary>
        static readonly SearchValues<Char> InvalidLocalPathChars = SearchValues.Create(OperatingSystem.IsWindows() ? "\0:" : "\0");

        /// <summary>
        /// Comparison used for file system paths (case insensitive on Windows).
        /// </summary>
        static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        /// <summary>
        /// True where the file system finds a file in any letter case (Windows, macOS), see <see cref="FileHttpServerModuleParams.CaseSensitive"/>.
        /// </summary>
        static readonly bool FileSystemIgnoresCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

        /// <summary>
        /// The names on disc of the folders that served files (<see cref="FileHttpServerModuleParams.CaseSensitive"/>), null when not checked.
        /// </summary>
        readonly FolderNames Names;

        /// <summary>
        /// True if the part of an existing file's full path below its disc folder has the letter case of the names on disc (always true when
        /// <see cref="FileHttpServerModuleParams.CaseSensitive"/> is off or the file system is case sensitive).
        /// </summary>
        /// <param name="fullPath">The full path of an existing file (made from the url, so in the url's letter case)</param>
        /// <param name="folderLength">The length of the disc folder's path (no trailing separator) that starts the full path</param>
        /// <returns>True if every name below the disc folder is as on disc</returns>
        bool HasDiscCase(String fullPath, int folderLength)
        {
            var names = Names;
            if (names == null)
                return true;
            var sep = Path.DirectorySeparatorChar;
            var start = folderLength + 1;
            var l = fullPath.Length;
            //  Folder by folder from the disc folder: a folder is only listed after its own name matched (the folders listed are real ones)
            while (start < l)
            {
                var end = fullPath.IndexOf(sep, start);
                if (end < 0)
                    end = l;
                //  (the folder with its trailing separator: a drive root "D:\" is that drive's root, "D:" is its current folder)
                if (!names.Contains(fullPath.AsSpan(0, start), fullPath.AsSpan(start, end - start)))
                    return false;
                start = end + 1;
            }
            return true;
        }

        /// <summary>
        /// The names of the entries of folders on disc, compared ordinal (in their letter case), each folder read once and kept for a while.
        /// </summary>
        sealed class FolderNames
        {
            /// <param name="seconds">How long the names of a folder are kept (a name added or renamed on disc is seen after this long), 0 or negative: read per check</param>
            public FolderNames(int seconds)
            {
                KeepMs = seconds > 0 ? seconds * 1000L : 0;
                Lookup = Folders.GetAlternateLookup<ReadOnlySpan<Char>>();
            }

            readonly long KeepMs;

            sealed class Entry
            {
                public Entry(long expires, HashSet<String> names)
                {
                    Expires = expires;
                    Names = names.GetAlternateLookup<ReadOnlySpan<Char>>();
                }
                public readonly long Expires;
                public readonly HashSet<String>.AlternateLookup<ReadOnlySpan<Char>> Names;
            }

            readonly ConcurrentDictionary<String, Entry> Folders = new(StringComparer.Ordinal);
            readonly ConcurrentDictionary<String, Entry>.AlternateLookup<ReadOnlySpan<Char>> Lookup;

            static readonly EnumerationOptions Options = new()
            {
                AttributesToSkip = 0,
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false,
            };

            /// <summary>
            /// True if a folder has an entry (file or folder) with exactly this name.
            /// </summary>
            /// <param name="folder">The full path of an existing folder, with a trailing separator</param>
            /// <param name="name">The name</param>
            public bool Contains(ReadOnlySpan<Char> folder, ReadOnlySpan<Char> name)
            {
                var now = Environment.TickCount64;
                if (!Lookup.TryGetValue(folder, out var e) || (now >= e.Expires))
                {
                    var path = folder.ToString();
                    HashSet<String> set = new(StringComparer.Ordinal);
                    try
                    {
                        foreach (var x in new FileSystemEnumerable<String>(path, static (ref FileSystemEntry fe) => fe.FileName.ToString(), Options))
                            set.Add(x);
                    }
                    catch
                    {
                    }
                    e = new Entry(now + KeepMs, set);
                    if (KeepMs > 0)
                        Folders[path] = e;
                }
                return e.Names.Contains(name);
            }
        }

        /// <summary>
        /// Combine a disc folder with a relative path that comes from a (url decoded, untrusted) request url.
        /// </summary>
        /// <param name="discFolder">The full path of the disc folder (no trailing separator)</param>
        /// <param name="localDiscPath">The relative path</param>
        /// <returns>The full path, or null if the path contains invalid chars or resolves to a location outside of the disc folder (ex: ".." segments or rooted paths)</returns>
        static String SafeCombine(String discFolder, String localDiscPath)
        {
            if (localDiscPath.AsSpan().ContainsAny(InvalidLocalPathChars))
                return null;
            var absPath = Path.GetFullPath(Path.Combine(discFolder, localDiscPath));
            var l = discFolder.Length;
            if ((absPath.Length <= l) || (absPath[l] != Path.DirectorySeparatorChar) || !absPath.StartsWith(discFolder, PathComparison))
                return null;
            return absPath;
        }

        static readonly Func<String, String> ToUrlPath = GetToUrlPath();

        static String GetWebPreCompressed(String ext)
        {
            var decomp = CompManager.GetFromExt(ext.FastToLower());
            if (decomp == null)
                return null;
            var code = decomp.HttpCode;
            return code.Length > 0 ? code : null;
        }

        /// <summary>
        /// The extension of a full path, the same chars as <see cref="FileSystemInfo.Extension"/> of a <see cref="FileInfo"/> of the path (without a string)
        /// </summary>
        static ReadOnlySpan<Char> GetExtension(String fullPath)
        {
            for (int i = fullPath.Length; --i >= 0;)
            {
                var ch = fullPath[i];
                if (ch == '.')
                    return fullPath.AsSpan(i);
                if ((ch == Path.DirectorySeparatorChar) || (ch == Path.AltDirectorySeparatorChar) || (ch == Path.VolumeSeparatorChar))
                    break;
            }
            return default;
        }

        static String RemoveExt(String url)
        {
            var l = url.LastIndexOf('.');
            return l < 0 ? url : url.Substring(0, l);
        }

        static String GetExt(String url)
        {
            var l = url.LastIndexOf('.');
            return l < 0 ? "" : url.Substring(l);
        }

        #endregion Helpers



        /// <summary>
        /// Given an uncompressed file, returns the smallest valid pre-compressed file (if any), preferring formats accepted by the client.
        /// </summary>
        /// <param name="decoder">Output of the decoder with the smallest size</param>
        /// <param name="isAccepted">True if the decoder is among the accepted encoders (typically meaning that there is no runtime decompression / compression)</param>
        /// <param name="absPath">The path to the uncompressed file</param>
        /// <param name="acceptedEncoders">A set of the accepted compression coders (typically from the client via the http accept encodings header)</param>
        /// <param name="orgTime">If the compressed data may not be older than a time (typically the original file), specify it here</param>
        /// <returns>File information about the pre-compressed alternative or null if non exist</returns>
        static FileInfo GetSmallestPreComp(out ICompDecoder decoder, out bool isAccepted, String absPath, IReadOnlySet<String> acceptedEncoders, DateTime? orgTime = null)
        {
            decoder = null;
            long smallest = long.MaxValue;
            FileInfo fis = null;
            //  The extensions that aren't accepted by the client, in enumeration order (the fallback only needs these: every accepted candidate already failed),
            //  so the handlers are enumerated once (one boxed enumerator) unless there are more than PreCompCandidates.Length of them
            PreCompCandidates other = default;
            int otherCount = 0;
            //  Find smallest of the accepted encoders
            foreach (var x in CompManager.ExtensionHandlers)
            {
                var ext = x.Key;
                if (ext[0] == '.')
                    continue;
                var dec = x.Value;
                if ((acceptedEncoders == null) || !acceptedEncoders.Contains(dec.HttpCode))
                {
                    if (otherCount < PreCompCandidates.Length)
                        other[otherCount] = x;
                    ++otherCount;
                    continue;
                }
                var fi = TryGetSmaller(absPath, ext, smallest, orgTime);
                if (fi == null)
                    continue;
                decoder = dec;
                smallest = fi.Length;
                fis = fi;
            }
            if (fis != null)
            {
                isAccepted = true;
                return fis;
            }
            isAccepted = false;
            //  Find smallest using any encoder (the accepted ones were already checked and failed)
            if (otherCount <= PreCompCandidates.Length)
            {
                for (int i = 0; i < otherCount; ++i)
                {
                    var x = other[i];
                    var fi = TryGetSmaller(absPath, x.Key, smallest, orgTime);
                    if (fi == null)
                        continue;
                    decoder = x.Value;
                    smallest = fi.Length;
                    fis = fi;
                }
                return fis;
            }
            foreach (var x in CompManager.ExtensionHandlers)
            {
                var ext = x.Key;
                if (ext[0] == '.')
                    continue;
                var dec = x.Value;
                if ((acceptedEncoders != null) && acceptedEncoders.Contains(dec.HttpCode))
                    continue;
                var fi = TryGetSmaller(absPath, ext, smallest, orgTime);
                if (fi == null)
                    continue;
                decoder = dec;
                smallest = fi.Length;
                fis = fi;
            }
            return fis;
        }

        /// <summary>
        /// Get a pre-compressed variant of a file if it exists, is smaller than a size and isn't older than a time.
        /// </summary>
        /// <param name="absPath">The path to the uncompressed file</param>
        /// <param name="ext">The extension of the pre-compressed variant (without a '.')</param>
        /// <param name="smallest">The variant must be smaller than this</param>
        /// <param name="orgTime">If non-null, the variant may not be older than this</param>
        /// <returns>The file info of the variant or null</returns>
        static FileInfo TryGetSmaller(String absPath, String ext, long smallest, DateTime? orgTime)
        {
            var fi = new FileInfo(String.Concat(absPath, ".", ext));
            if (!fi.Exists)
                return null;
            if (fi.Length >= smallest)
                return null;
            if ((orgTime != null) && (fi.LastWriteTimeUtc < orgTime))
                return null;
            return fi;
        }

        /// <summary>
        /// Inline storage for the extension handlers that aren't accepted by the client (no allocation).
        /// </summary>
        [InlineArray(Length)]
        struct PreCompCandidates
        {
            public const int Length = 8;
            KeyValuePair<String, ICompType> Item;
        }

        readonly ConcurrentDictionary<String, Tuple<DateTime, TextTemplate, bool>> Templates = new ();

        /*
        TextTemplate GetTextTemplate(out bool isDynamic, FileInfo fi, ICompDecoder decoder, HttpServerRequest context)
        {
            var ts = Templates;
            var fn = fi.FullName;
            ts.TryGetValue(fn, out var t);
            var ft = fi.LastWriteTimeUtc;
            if ((t == null) || (t.Item1 != ft))
            {
                using (PerfMon.Track("CreateTemplate"))
                {
                    String text;
                    if (decoder == null)
                        text = FileExt.ReadText(fn);
                    else
                    {
                        Memory<Byte> b;
                        //  Not fi.OpenRead(): on .NET 11 it refreshes the FileInfo, and the etag of the response must use the state captured before the file was opened
                        using (var s = new FileStream(fn, FileMode.Open, FileAccess.Read, FileShare.Read))
                            b = decoder.GetDecompressed(s);
                        text = Encoding.UTF8.GetString(b.Span);
                    }
                    var temp = new TextTemplate(text);
                    isDynamic = context.Server.IsDynamic(temp);
                    t = Tuple.Create(ft, temp, isDynamic);
                }
                ts[fn] = t;
            }
            isDynamic = t.Item3;
            return t.Item2;
        }
        */

        /// <summary>
        /// Get the enpoint for a given file (and a virtual enpoint if applicable)
        /// </summary>
        /// <param name="fileEp">Enpoint information for a file</param>
        /// <param name="virtualFileEp">Additional virtual endpoint information (if applicable)</param>
        /// <param name="absPath">The path to an existing file</param>
        /// <param name="seen">A table of already seen url's (to avoid duplicates)</param>
        /// <param name="df">The disc folder that this file belong to</param>
        /// <param name="epl">The length of the base path (that should be removed from the url)</param>
        /// <param name="uriPrefix">A prefix to add to the uri</param>
        void GetEndPointFromFile(out HttpServerEndPoint fileEp, out HttpServerEndPoint virtualFileEp, String absPath, HashSet<String> seen, DiscFolder df, int epl, String uriPrefix)
        {
            fileEp = null;
            virtualFileEp = null;
            try
            {
                var url = uriPrefix + ToUrlPath(absPath.Substring(epl));
                if (!seen.Add(url))
                    return;
                var comp = df.Compression?.ToString();
                var fi = new FileInfo(absPath);
                var ext = fi.Extension.FastToLower();
                var mime = MimeTypeMap.GetMimeType(ext);
                if (!df.AssumePreCompressed)
                {
                    var loc = String.Join(fi.FullName, "[File] \"", '"');
                    var len = fi.Length;
                    var lwt = fi.LastWriteTimeUtc;
                    fileEp = new HttpServerEndPoint
                    (
                        url,
                        "GET",
                        df.ClientCacheDuration,
                        len < df.MaxCacheSize ? df.RequestCacheDuration : 0,
                        mime.Item2 ? comp : null,
                        null,
                        df.Auth,
                        HttpServerEndpointTypes.File,
                        loc,
                        len,
                        lwt,
                        HttpServerTools.ToEtag(lwt),
                        mime.Item1,
                        null
                    );
                    return;
                }else
                {
                    var ci = GetSmallestPreComp(out var decompC, out var acc, absPath, ReadOnlyData.Set(CompManager.HttpCodes), fi.LastWriteTimeUtc) ?? fi;
                    var loc = String.Join(ci.FullName, "[File] \"", '"');
                    var len = fi.Length;
                    var lwt = fi.LastWriteTimeUtc;
                    fileEp = new HttpServerEndPoint
                    (
                        url,
                        "GET",
                        df.ClientCacheDuration,
                        len < df.MaxCacheSize ? df.RequestCacheDuration : 0,
                        mime.Item2 ? comp : null,
                        decompC?.HttpCode,
                        df.Auth,
                        HttpServerEndpointTypes.File,
                        loc,
                        len,
                        lwt,
                        HttpServerTools.ToEtag(lwt),
                        mime.Item1,
                        null
                    );
                }
                //  If this is a compressed file, we might add it as a virtual file
                var decomp = GetWebPreCompressed(ext);
                if (decomp == null)
                    return;
                var org = RemoveExt(url);
                if (!seen.Add(org))
                    return;
                var orgDisc = RemoveExt(absPath);
                if (File.Exists(orgDisc))
                    return;
                {
                    fi = GetSmallestPreComp(out var decompC, out var acc, orgDisc, ReadOnlyData.Set(CompManager.HttpCodes)) ?? fi;
                    if (decompC != null)
                        decomp = decompC.HttpCode;
                    var loc = String.Join(fi.FullName, "[Virtual File] \"", '"');
                    var len = fi.Length;
                    var lwt = fi.LastWriteTimeUtc;
                    ext = GetExt(org).FastToLower();
                    mime = MimeTypeMap.GetMimeType(ext);
                    virtualFileEp = new HttpServerEndPoint
                    (
                        org,
                        "GET",
                        df.ClientCacheDuration,
                        len < df.MaxCacheSize ? df.RequestCacheDuration : 0,
                        mime.Item2 ? comp : null,
                        decomp,
                        df.Auth,
                        HttpServerEndpointTypes.File,
                        loc,
                        len,
                        lwt,
                        HttpServerTools.ToEtag(lwt),
                        mime.Item1,
                        null
                    );
                }
            }
            catch
            {
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Scans the disc, enumerating with a null <paramref name="root"/> recursively scans all folders (slow).
        /// </remarks>
        public IEnumerable<IHttpServerEndPoint> EnumEndPoints(String root = null)
        {
            IEnumerable<KeyValuePair<String, WebFolder>> wfs = OrderedFolders;
            var uriPrefix = root ?? String.Empty;
            if (wfs != null)
            {
                String[] emptyArray = [];
                var opt = new EnumerationOptions();
                if (root == null)
                {
                //  To enumerate it all (slow, not recommended)
                    opt.RecurseSubdirectories = true;
                    root = "";
                }
                else
                {
                    //  Find what web folders to get files from
                    var lwt = HttpServerTools.StartedTime;
                    var etag = HttpServerTools.StartedETag;
                    List<KeyValuePair<String, WebFolder>> folders = new List<KeyValuePair<string, WebFolder>>();
                    var rootParts = root.Length <= 0 ? emptyArray : root.TrimEnd('/').Split('/');
                    var rl = rootParts.Length;
                    foreach (var wf in wfs)
                    {
                        var webRoot = wf.Key;
                        var urlPaths = webRoot.Length <= 0 ? emptyArray : webRoot.TrimEnd('/').Split('/');
                        var ul = urlPaths.Length;
                        if (ul >= rl)
                        {
                            bool ok = true;
                            for (int i = 0; i < rl; ++i)
                            {
                                ok = rootParts[i] == urlPaths[i];
                                if (!ok)
                                    break;
                            }
                            if (ok)
                            {
                                if (ul > rl)
                                {
                                    yield return new HttpServerEndPoint(String.Join('/', urlPaths, 0, rl + 1), "[Virtual Folder] from [File System]", lwt, etag);
                                }
                                else
                                {
                                    folders.Add(wf);
                                }
                            }
                        }else
                        {
                            bool ok = true;
                            for (int i = 0; i < ul; ++i)
                            {
                                ok = rootParts[i] == urlPaths[i];
                                if (!ok)
                                    break;
                            }
                            if (ok)
                                folders.Add(wf);
                        }
                    }
                    wfs = folders;
                }
                var toDiscPath = ToDiscPath;
                var toUrlPath = ToUrlPath;
                HashSet<String> seen = new();
            //  Iterate over web folders
                foreach (var wf in wfs)
                {
                    var w = wf.Value;
                    String baseFolder = "";
                    if (root.StartsWith(w.Url, StringComparison.Ordinal))
                    {
                        baseFolder = toDiscPath(root.Substring(w.Url.Length)).Trim(Path.DirectorySeparatorChar);
                        if (baseFolder.Length > 0)
                            baseFolder = Path.DirectorySeparatorChar + baseFolder;
                        baseFolder += Path.DirectorySeparatorChar;
                    }
                //  Iterate over disc folders
                    foreach (var df in w.DiscFolders)
                    {
                        var ep = df.Path + baseFolder;
                        if (!Directory.Exists(ep))
                            continue;
                        var epl = ep.Length;
                        String[] files;
                    //  Add folders (if we're not enumerating recursively, since then we only want actual end points)
                        if (!opt.RecurseSubdirectories)
                        {
                            try
                            {
                                files = Directory.GetDirectories(ep, "*", opt);
                            }
                            catch
                            {
                                files = emptyArray;
                            }
                            foreach (var f in files)
                            {
                                HttpServerEndPoint eps = null;
                                try
                                {
                                    var url = uriPrefix + toUrlPath(f.Substring(epl));
                                    if (!seen.Add(url))
                                        continue;
                                    var di = new DirectoryInfo(f);
                                    var loc = String.Join(di.FullName, "[Folder] \"", '"');
                                    var lwt = di.LastWriteTimeUtc;
                                    eps = new HttpServerEndPoint(url, loc, lwt, HttpServerTools.ToEtag(lwt));
                                }
                                catch
                                {
                                }
                                if (eps != null)
                                    yield return eps;
                            }
                        }
                        try
                        {
                            files = Directory.GetFiles(ep, "*", opt);
                        }
                        catch
                        {
                            continue;
                        }
                    //  Add files
                        foreach (var f in files)
                        {
                            GetEndPointFromFile(out var fep, out var vfep, f, seen, df, epl, uriPrefix);
                            if (vfep != null)
                                yield return vfep;
                            if (fep != null)
                                yield return fep;
                        }
                    }
                }
            }
        }
    }


}
