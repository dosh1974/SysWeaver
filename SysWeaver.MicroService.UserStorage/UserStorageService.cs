using ExCSS;
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Compression;
using SysWeaver.Data;
using SysWeaver.Net;
using SysWeaver.Serialization;

namespace SysWeaver.MicroService
{


    /// <summary>
    /// Can be used to store user owned files with support for:
    /// - File distribution on multiple physical discs (load balancing).
    /// - Access scope (private, protected, public etc).
    /// - Files of suitable types are compressed on disc (and in transit).
    /// - Old data is automatically pruned (files are deleted if the time since last accees exceeds the policy).
    /// - Disc quota is maintained (the files that was least recently accessed is deleted when exceeded).
    /// - Access url's are in a random folder, no guessing.
    /// - File names are kept so Save as.. gives a nice name.
    /// </summary>
    [WebApiUrl("UserStorage")]
    [WebMenuEmbedded("User", "User/Storage", "My files", "userStorage/index.html", "Your stored files and links: usage, sharing, downloads", "IconFolderShared", 2, "")]
    public sealed partial class UserStorageService : IUserStorageService, IHttpServerModule, IDisposable, IPerfMonitored, IHaveStats
    {

        readonly ServiceManager Manager;
        /// <summary>
        /// Create the service
        /// </summary>
        /// <param name="manager">The service manager</param>
        /// <param name="p">Parameters, null uses defaults</param>
        public UserStorageService(ServiceManager manager, UserStorageParams p)
        {
            var fu = manager.TryGet<FileUploaderService>();
            FileUploader = fu;
            Manager = manager;
            p = p ?? new UserStorageParams();
            var folders = p.Folders;
            var fl = folders?.Length ?? 0;
            if (fl <= 0)
            {
                folders = Folders.Append(Folders.AllAppFolders, "UserStorage");
                fl = 1;
            }
            else
            {
                for (int i = 0; i < fl; ++i)
                {
                    var f = Path.GetFullPath(PathTemplate.Resolve(folders[i]));
                    PathExt.EnsureFolderExist(f);
                    folders[i] = f;
                }
            }
            BaseUrl = p.BaseUrl ?? "storage";
            BaseUrlPrefix = BaseUrl.Length <= 0 ? "" : (BaseUrl + '/');
            if (BaseUrlPrefix.Length > 0)
                OnlyForPrefixes = [BaseUrlPrefix];
            Paths = folders;
            if (!String.IsNullOrEmpty(p.Comp))
            {
                Comp = CompManager.GetFromHttp(p.Comp);
                CompExt = "." + (Comp.FileExtensions.FirstOrDefault() ?? Comp.HttpCode).TrimStart('.');
                Level = p.Level;
            }
            Ser = SerManager.Get(String.IsNullOrEmpty(p.Ser) ? "json" : p.Ser);
            Opt = new RequestOptions(30, 5, 1 << 20, "deflate:Balanced,gzip:Balanced", null);

            var t = typeof(UserStorageService);
            var td = t.Assembly.GetUncompressedResourceData(t.Namespace + ".data.embed.html");
            var et = Encoding.UTF8.GetString(td.Span);
            EmbeddTemplates = [
                GetTemplate("embed"),
                GetTemplate("img"),
            ];
            EmbedComp = HttpCompressionPriority.GetSupportedEncoders(WebDefaults.CachedCompression);
            PerUserHandler = manager.TryGet<IUserStoragePerUserHandler>();
            Retention = p.Retention ?? new UserStorageDataRetention();
        //  Add file repos
            if (fu != null)
            {
                var u = p.UploadPublic;
                if (u != null)
                {
                    var r = new UserStorageFileRepo("UserPublic", u, (c, n) => GetUploadPath(c, n, true, null), GetMaxSize, GetUploadDiscFile);
                    Repos.Add(r);
                    fu.AddRepo(r);
                }
                u = p.UploadProtected;
                if (u != null)
                {
                    var r = new UserStorageFileRepo("UserProtected", u, (c, n) => GetUploadPath(c, n, true, ""), GetMaxSize, GetUploadDiscFile);
                    Repos.Add(r);
                    fu.AddRepo(r);
                }
                u = p.UploadPrivate;
                if (u != null)
                {
                    var r = new UserStorageFileRepo("UserPrivate", u, (c, n) => GetUploadPath(c, n, false, null), GetMaxSize, GetUploadDiscFile);
                    Repos.Add(r);
                    fu.AddRepo(r);
                }
            }
            InitBrowser(p);
            PruneTask = new PeriodicTask(Prune, 15000);
        }

        static TextTemplate GetTemplate(String name)
        {
            var t = typeof(UserStorageService);
            var td = t.Assembly.GetUncompressedResourceData(String.Concat(t.Namespace, ".data.", name, ".html"));
            var et = Encoding.UTF8.GetString(td.Span);
            return new TextTemplate(et, "${", "}");
        }

        /// <inheritdoc />
        public String[] OnlyForPrefixes { get; init; }


        readonly List<UserStorageFileRepo> Repos = new List<UserStorageFileRepo>();




        readonly FileUploaderService FileUploader;

        /// <inheritdoc />
        public Task<String> GetBaseUrlPrefix() => Task.FromResult(BaseUrlPrefix);

        /// <inheritdoc />
        public bool IsLinkUrl(String url)
        {
            if (String.IsNullOrEmpty(url))
                return false;
            var end = url.AsSpan().IndexOfAny('?', '#');
            if (end >= 0)
                url = url.Substring(0, end);
            while (url.FastStartsWith("../"))
                url = url.Substring(3);
            var bp = BaseUrlPrefix;
            if (!url.StartsWith(bp, StringComparison.OrdinalIgnoreCase))
                return false;
            //  "user/scope/l/shard/name.html" (see Validate)
            var parts = url.Substring(bp.Length).Split('/');
            return (parts.Length == 5) && parts[2].FastEquals("l") && uint.TryParse(parts[3], out var _);
        }


        readonly HttpCompressionPriority EmbedComp;

        readonly TextTemplate[] EmbeddTemplates;

        /// <inheritdoc />
        public override string ToString() =>
            String.IsNullOrEmpty(BaseUrl) ?
                String.Join("; ", Paths.Select(x => x.ToQuoted()))
                :
                String.Join(" @ ", BaseUrlPrefix, String.Join("; ", Paths.Select(x => x.ToQuoted())));

        int PrunePos;

        const String Base64SpecialChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_+";

        readonly ExceptionTracker DeleteExceptions = new ExceptionTracker();
        readonly ISerializerType Ser;

        bool DeleteFileAndEmptyPath(String file, int stopAtPathLen, bool isLink)
        {
            using var perf = PerfMon.Track(nameof(DeleteFileAndEmptyPath));
            try
            {
                File.Delete(file);
                for (; ; )
                {
                    file = Path.GetDirectoryName(file);
                    if (file.Length <= stopAtPathLen)
                        return true;
                    if (PathExt.HaveEntries(file))
                        return true;
                    Directory.Delete(file);
                }
            }
            catch (Exception ex)
            {
                DeleteExceptions.OnException(ex);
                return false;
            }
        }

        long CalcDiscSize(int shardIndex, long fileSize)
        {
            //  TODO actually get from shard path?
            const long sectorSize = 4096;
            const long dirEntrySize = 4096;
            var size = (fileSize + sectorSize - 1) & ~(sectorSize - 1);
            size += dirEntrySize * 2;
            return size;
        }


        async Task<long> GetMaxSize(string userGuid)
        {
            var puh = PerUserHandler;
            var defRetention = Retention;
            var retention = defRetention;
            if (puh != null)
                retention = (await puh.GetUserDataRetention(userGuid).ConfigureAwait(false)) ?? retention;
            return retention.GetMaxDiscBytes(defRetention.DiscQuotaMb);
        }

        async Task<bool> Prune()
        {
            using var perf = PerfMon.Track(nameof(Prune));
            StoredFileCache.Prune();
            var paths = Paths;
            var pathCount = paths.Length;
            var chars = Base64SpecialChars;
            var puh = PerUserHandler;
            var now = DateTime.UtcNow;
            var defRetention = Retention;
            for (int i = 0; i < 32; ++i)
            {
                var pi = Interlocked.Increment(ref PrunePos) & 63;
                var key = chars[pi & 0x3f];
                HashSet<String> users = new HashSet<string>(StringComparer.Ordinal);
                foreach (var path in paths)
                {
                    var pl = path.Length + 1;
                    var dirs = Directory.GetDirectories(path, key.ToString() + '*');
                    foreach (var y in dirs)
                    {
                        if (y[pl] == key)
                            users.Add(Path.GetFileName(y));
                    }
                }
                if (users.Count <= 0)
                    continue;
                foreach (var userPath in users)
                {
                    var retention = defRetention;
                    if (puh != null)
                    {
                        var userGuid = UserPathToGuid(userPath);
                        retention = (await puh.GetUserDataRetention(userGuid).ConfigureAwait(false)) ?? retention;
                    }
                    var times = retention.Get(defRetention);
                    var maxDiscBytes = retention.GetMaxDiscBytes(defRetention.DiscQuotaMb);
                    List<Tuple<DateTime, String, long, int, bool>> userFiles = new();
                    long sum = 0;
                    for (int pathIndex = 0; pathIndex < pathCount; ++pathIndex)
                    {
                        var path = paths[pathIndex];
                        var folder = Path.Combine(path, userPath);
                        if (!Directory.Exists(folder))
                            continue;
                        var maxRemove = path.Length + 1;
                        var pl = folder.Length + 1;
                        //  The sizes and times are from the enumeration, the time is read again for a file to delete (it may have been used since)
                        foreach (var fi in new DirectoryInfo(folder).GetFiles("*", SearchOption.AllDirectories))
                        {
                            var filename = fi.FullName;
                            var local = filename.Substring(pl);
                            var parts = local.Split(Path.DirectorySeparatorChar);
                            if (parts.Length != 3)
                            {
                                DeleteFileAndEmptyPath(filename, maxRemove, false);
                                continue;
                            }
                            //  Get retention time from scope
                            var scope = parts[0];
                            var time = times[(int)UserStorageScopes.Private];
                            if (!scope.FastEquals("private"))
                            {
                                time = times[(int)UserStorageScopes.Protected];
                                if (scope.FastEquals("public"))
                                    time = times[(int)UserStorageScopes.Public];
                            }
                            //  Check if it's time to delete
                            var rng = parts[1];
                            bool isLink = rng.Length == 1 && rng.FastEquals("l");
                            var lastAcc = fi.LastAccessTimeUtc;
                            if (now >= lastAcc.Add(time))
                            {
                                fi.Refresh();
                                if (!fi.Exists)
                                    continue;
                                lastAcc = fi.LastAccessTimeUtc;
                            }
                            var exp = lastAcc.Add(time);
                            if (now < exp)
                            {
                                var size = CalcDiscSize(pathIndex, fi.Length);
                                sum += size;
                                userFiles.Add(Tuple.Create(lastAcc, filename, size, maxRemove, isLink));
                                continue;
                            }
                            //  Delete file
                            DeleteFileAndEmptyPath(filename, maxRemove, isLink);
                        }
                    }
                    if (sum <= maxDiscBytes)
                        continue;
                    //  Keep at least one file
                    var fileCount = userFiles.Count;
                    if (fileCount < 2)
                        continue;
                    //  Need to remove files
                    userFiles.Sort((a, b) => a.Item1.CompareTo(b.Item1));
                    foreach (var x in userFiles)
                    {
                        DeleteFileAndEmptyPath(x.Item2, x.Item4, x.Item5);
                        sum -= x.Item3;
                        if (sum <= maxDiscBytes)
                            break;
                        --fileCount;
                        //  Keep at least one file
                        if (fileCount < 2)
                            break;
                    }
                }
                break;
            }
            return true;
        }

        PeriodicTask PruneTask;

        /// <summary>
        /// Stops pruning and removes the upload repositories
        /// </summary>
        public void Dispose()
        {
            Interlocked.Exchange(ref PruneTask, null)?.Dispose();
            var p = FileUploader;
            if (p != null)
            {
                foreach (var x in Repos)
                    p.RemoveRepo(x);
            }
        }

        readonly IUserStoragePerUserHandler PerUserHandler;
        readonly UserStorageDataRetention Retention;
        readonly ICompType Comp;
        readonly String CompExt;

        readonly IReadOnlyDictionary<String, ICompType> CompTypes = CompManager.ExtensionHandlers.Select(x => new KeyValuePair<String, ICompType>("." + x.Key.TrimStart('.'), CompManager.GetFromHttp(x.Value.HttpCode))).WithUniqueKeys(StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal).Freeze();


        readonly CompEncoderLevels Level;
        readonly String BaseUrl;
        readonly String BaseUrlPrefix;
        readonly String[] Paths;
        readonly RequestOptions Opt;


        String ToSafeString(Span<Char> buffer, int size)
        {
            for (int i = 0; i < size; ++i)
            {
                var t = buffer[i];
                if (t == '/')
                    t = '_';
                if (t == '=')
                    t = '-';
                if (t == '+')
                    t = '.';
                buffer[i] = t;
            }
            return new String(buffer.Slice(0, size));
        }

        static void WriteSafeString(Span<char> to, String from)
        {
            var size = to.Length;
            for (int i = 0; i < size; ++i)
            {
                var t = from[i];
                if (t == '/')
                    t = '_';
                if (t == '=')
                    t = '-';
                if (t == '+')
                    t = '.';
                to[i] = t;
            }
        }

        static readonly SpanAction<char, String> WriteSafeStringAction = WriteSafeString;


        String ToSafeString(String x)
            => String.Create(x.Length, x, WriteSafeStringAction);

        void FromSafeString(Span<Char> dest, ReadOnlySpan<Char> src, int size)
        {
            for (int i = 0; i < size; ++i)
            {
                var t = src[i];
                if (t == '_')
                    t = '/';
                if (t == '-')
                    t = '=';
                if (t == '.')
                    t = '+';
                dest[i] = t;
            }
        }

        /// <summary>
        /// Get the (url and file system safe) storage path of a user
        /// </summary>
        /// <param name="userGuid">The guid of the user</param>
        /// <returns>The path element for the user</returns>
        public String GetUserPath(String userGuid)
        {
            var data = Encoding.UTF8.GetBytes(userGuid);
            var dl = data.Length;
            var size = ((dl << 2) + 2 / 3) + 8;
            Span<Char> bc = stackalloc char[size];
            if (!Convert.TryToBase64Chars(data.AsSpan(), bc, out var ww))
                throw new Exception("Internal error");
            return ToSafeString(bc, ww);
        }

        String UserPathToGuid(String userPath)
        {
            var size = userPath.Length;
            Span<Char> t = stackalloc char[size];
            FromSafeString(t, userPath.AsSpan(), size);
            Span<Byte> dest = stackalloc Byte[size];
            if (!Convert.TryFromBase64Chars(t, dest, out size))
                throw new Exception("Internal error");
            return Encoding.UTF8.GetString(dest.Slice(0, size));
        }

        String GetBasePath(bool isPublic, HttpServerRequest context, String requireAuthTokens = null)
        {
            var user = GetUserPath(context.Session.Auth?.Guid);
            String scope = "private";
            if (isPublic)
            {
                scope = "public";
                var tokens = Authorization.GetRequiredTokens(requireAuthTokens);
                if (tokens != null)
                {
                    scope = "protected";
                    if (tokens.Count > 0)
                        scope = "_" + String.Join("_", tokens.OrderBy(x => x));
                }
            }
            return String.Join("/", user, scope);
        }


        ValueTuple<String, String> GetUploadPath(HttpServerRequest context, String filename, bool isPublic, String auth)
        {
            var bp = GetBasePath(isPublic, context, auth);
            var r = new Random((int)QuickHash.Hash(filename));
            var folders = Paths;
            int shard = r.Next(folders.Length);
            bp = String.Join('/', bp, 'u');
            var path = Path.Combine(folders[shard], bp);
            PathExt.EnsureFolderExist(path);
            filename = PathExt.SafeFilename(filename);
            var url = String.Join("/", BaseUrl, bp, shard, filename);
            return ValueTuple.Create(Path.Combine(path, filename), url);
        }

        String GetRandomPath(out int shard, int shardCount, bool userDeletable, String metaData)
        {
            Span<Byte> bytes = stackalloc Byte[18];
            using (var r = SecureRng.Get())
            {
                shard = (int)r.GetUInt32Max((uint)shardCount);
                if (metaData != null)
                    return metaData;
                r.GetBytes(bytes);
            }
            Span<Char> bc = stackalloc char[25];
            if (!Convert.TryToBase64Chars(bytes, bc, out var ww))
                throw new Exception("Internal error");
            UserStorageFileFlags flags = userDeletable ? UserStorageFileFlags.UserDeletable : 0;
            bc[ww] = (Char)('a' + flags);
            return ToSafeString(bc, ww + 1);
        }

        /// <summary>
        /// Store some private data, only accessible by the user who stored it
        /// </summary>
        /// <param name="context">The request context that triggered this store</param>
        /// <param name="filename">The desired filename and extension (no path)</param>
        /// <param name="data">The data to store</param>
        /// <param name="userDeletable">If true, the user can delete this file</param>
        /// <returns>The url to the file</returns>
        public Task<String> StorePrivateFile(HttpServerRequest context, String filename, ReadOnlyMemory<Byte> data, bool userDeletable = true)
            => StoreAndInvalidate(context, InternalStoreFile(filename, data, GetBasePath(false, context), userDeletable));

        /// <summary>
        /// Store some public data, accessible to anyone that have the specified auth
        /// </summary>
        /// <param name="context">The request context that triggered this store</param>
        /// <param name="filename">The desired filename and extension (no path)</param>
        /// <param name="data">The data to store</param>
        /// <param name="requireAuthTokens">null = Anyone can access the data, even if they are not logged in.
        /// "" = Any logged in user can access the data.
        /// One or more tokens that is accepted to read the data.
        /// </param>
        /// <param name="userDeletable">If true, the user can delete this file</param>
        /// <returns>The url to the file</returns>
        public Task<String> StorePublicFile(HttpServerRequest context, String filename, ReadOnlyMemory<Byte> data, String requireAuthTokens = null, bool userDeletable = true)
            => StoreAndInvalidate(context, InternalStoreFile(filename, data, GetBasePath(true, context, requireAuthTokens), userDeletable));

        /// <summary>
        /// Wait for a store, then invalidate the session's cached lists (a file or link stored a moment ago is listed and can be deleted at once)
        /// </summary>
        static async Task<String> StoreAndInvalidate(HttpServerRequest context, Task<String> store)
        {
            var url = await store.ConfigureAwait(false);
            context?.Session?.InvalidateCache();
            return url;
        }


        /// <summary>
        /// Store a link to something as private, only accessible by the user who stored it
        /// </summary>
        /// <param name="context">The request context that triggered this store</param>
        /// <param name="url">The link (url) to store</param>
        /// <param name="storedFiles">The url's to any stored files that are required to display the link correctly, they should not be user deletable</param>
        /// <returns>The url that can be used to view the stored link</returns>
        public Task<string> StorePrivateLink(HttpServerRequest context, string url, params String[] storedFiles)
            => InternalStoreLink(context, url, GetBasePath(false, context), storedFiles);

        /// <summary>
        /// Store a link to something as public or protected, accessible to anyone that have the specified auth
        /// </summary>
        /// <param name="context">The request context that triggered this store</param>
        /// <param name="url">The link (url) to store</param>
        /// <param name="requireAuthTokens">
        /// null or "-" = Anyone can access the data, even if they are not logged in.
        /// "" = Any logged in user can access the data.
        /// One or more tokens that is accepted to read the data.
        /// </param>
        /// <param name="storedFiles">The url's to any stored files that are required to display the link correctly (must be stored with the same auth), they should not be user deletable</param>
        /// <returns>The url that can be used to view the stored link</returns>
        public Task<string> StorePublicLink(HttpServerRequest context, string url, string requireAuthTokens, params String[] storedFiles)
            => InternalStoreLink(context, url, GetBasePath(true, context, requireAuthTokens), storedFiles);

        async Task<String> InternalStoreLink(HttpServerRequest context, string url, string basePath, String[] storedFiles)
        {
            var link = new UserStorageLink
            {
                Url = url,
                Files = storedFiles
            };
            var ser = Ser;
            var data = ser.Serialize(link);
            Byte[] bytes;
            using (var r = SecureRng.Get())
                bytes = r.GetBytes(18);
            var bc = Convert.ToBase64String(bytes);
            var filename = String.Join(".", ToSafeString(bc), ser.Extension);
            filename = await StoreAndInvalidate(context, InternalStoreFile(filename, data, basePath, false, "l")).ConfigureAwait(false);
            return filename.Substring(0, filename.Length - ser.Extension.Length - 1) + ".html";
        }


        async Task<String> InternalStoreFile(String filename, ReadOnlyMemory<Byte> data, String bp, bool userDeletable, String metaData = null)
        {
            using var _ = PerfMon.Track(nameof(InternalStoreFile));
            var folders = Paths;
            bp = String.Join("/", bp, GetRandomPath(out var shard, folders.Length, userDeletable, metaData));
            var path = Path.Combine(folders[shard], bp);
            PathExt.EnsureFolderExist(path);
            filename = PathExt.SafeFilename(filename);
            var t = MimeTypeMap.GetMimeType(Path.GetExtension(filename));
            var url = String.Join("/", BaseUrl, bp, shard, filename);
            var cmp = Comp;
            if (t.Item2 && (cmp != null))
            {
                data = cmp.GetCompressed(data.Span, Level);
                filename += CompExt;
            }
            var filePath = Path.Combine(path, filename);
            await data.WriteToFileAsync(filePath).ConfigureAwait(false);
            return url;
        }


        /// <summary>
        /// Read a file from the store
        /// </summary>
        /// <param name="context">The request context that triggered this read</param>
        /// <param name="url">Url to the file</param>
        /// <param name="markAsAccessed">If true the file is marked as accessed and expiration time is moved forward</param>
        /// <returns>The uncompressed content of the file</returns>
        public async Task<IUnmanagedReadOnlyMemory<Byte>> ReadFile(HttpServerRequest context, string url, bool markAsAccessed = true)
        {
            if (!Validate(out var fi, out var mime, out var compType, out var isLink, out var scope, context, url, markAsAccessed))
                return null;
            var data = await FileReadOnlyMemory.ReadAsync(fi.FullName).ConfigureAwait(false);
            if (compType != null)
            {
                using (var _ = data)
                    data = compType.GetUnmanagedDecompressed(data.Memory.Span);
            }
            return data;                
        }


        /// <summary>
        /// Get the scope of a link or a file
        /// </summary>
        /// <param name="context">The request context</param>
        /// <param name="url">Url to the file or link</param>
        /// <returns>The scope</returns>
        public Task<UserStorageScopes?> GetScope(HttpServerRequest context, string url)
        {
            UserStorageScopes? sc = null;
            if (Validate(out var fi, out var mime, out var compType, out var isLink, out var scope, context, url, false))
                sc = scope;
            return Task.FromResult(sc);
        }


        static String TrimLinkFilename(String filename)
        {
            var extPos = filename.LastIndexOf('.');
            if (extPos < 0)
                return filename;
            var extl = filename.FastToLower(extPos + 1);
            if (!HtmlExtensions.Contains(extl))
                return null;
            return filename.Substring(0, extPos);
        }

        ValueTuple<FileInfo, ICompType> GetUploadDiscFile(String filename)
        {
            GetDiscFile(out var ext, out var comp, out var fi, filename);
            return ValueTuple.Create(fi, comp);
        }

        /// <summary>
        /// True if a url segment can be used as a single file or folder name: not empty, not "." or "..", no path separators ('/', '\'),
        /// no ':' (drive letters, alternate data streams), no control chars and no trailing '.' or ' ' (Windows drops them).
        /// </summary>
        /// <param name="s">The segment</param>
        /// <returns>True if the segment is a plain name</returns>
        static bool IsPlainSegment(String s)
        {
            if (String.IsNullOrEmpty(s))
                return false;
            if ((s == ".") || (s == ".."))
                return false;
            foreach (var c in s)
            {
                if ((c < ' ') || (c == '/') || (c == '\\') || (c == ':') || (c == 0x7f))
                    return false;
            }
            var l = s[s.Length - 1];
            return (l != '.') && (l != ' ');
        }

        /// <summary>
        /// Combine a storage root with url segments, refusing anything that could leave the root (path traversal): every segment must be a plain name
        /// (<see cref="IsPlainSegment(string)"/>) and the full path must be inside the root.
        /// </summary>
        /// <param name="path">The combined path, null if refused</param>
        /// <param name="root">The storage root (a shard folder)</param>
        /// <param name="segments">The url segments (already decoded)</param>
        /// <returns>True if the path is safe</returns>
        static bool TryCombineSafe(out String path, String root, params String[] segments)
        {
            path = null;
            foreach (var x in segments)
                if (!IsPlainSegment(x))
                    return false;
            var r = Path.GetFullPath(root);
            if (!Path.EndsInDirectorySeparator(r))
                r += Path.DirectorySeparatorChar;
            var p = Path.GetFullPath(Path.Combine(r, Path.Combine(segments)));
            if (!p.StartsWith(r, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return false;
            path = p;
            return true;
        }

        bool GetDiscFile(out String ext, out ICompType comp, out FileInfo fi, String filename)
        {
            fi = new FileInfo(filename);
            ext = fi.Extension;
            comp = null;
            if (fi.Exists)
                return true;
            foreach (var x in CompTypes)
            {
                fi = new FileInfo(filename + x.Key);
                if (fi.Exists)
                {
                    comp = x.Value;
                    return true;
                }
            }
            return false;
        }


        static readonly IReadOnlySet<String> HtmlExtensions = ReadOnlyData.Set(StringComparer.Ordinal, "html", "htm");

        bool Validate(out FileInfo fi, out Tuple<String, bool> mime, out ICompType compType, out bool isLink, out UserStorageScopes scope, HttpServerRequest context, string l, bool markAsAccessed)
        {
            fi = null;
            mime = null;
            compType = null;
            isLink = false;
            scope = UserStorageScopes.Public;
            var bp = BaseUrlPrefix;
            int r = 0;
            if (bp.Length > 0)
            {
                if (!l.FastStartsWith(bp))
                    return false;
                r = 1;
            }
            var parts = l.Split('/');
            /*
                "storage" (optional) see bp
                "U0k6N21ldGFlN204c2dkYmdqNzN5dm5ucDVrb2E-"
                "private"
                "d7NeNdZE9w02uDgOitzBYX9R"
                "0"
                "Happy%20Mushroom%20Jumping.png"
            */
            if (parts.Length != (5 + r))
                return false;
            if (!uint.TryParse(parts[3 + r], out var shardIndex))
                return false;
            var paths = Paths;
            if (shardIndex >= (uint)paths.Length)
                return false;
            var userPath = parts[0 + r];
            var scopeS = parts[1 + r];
            var rngFlags = parts[2 + r];
            var filename = Uri.UnescapeDataString(parts[4 + r]);
            isLink = rngFlags.FastEquals("l");
            if (isLink)
            {
                filename = TrimLinkFilename(filename);
                if (filename == null)
                    return false;
                //  The name on the disc: the random name of a link can end with a "."
                filename = String.Concat(filename, ".", Ser.Extension);
            }
            //  The url segments must be plain names inside the shard (no path traversal, the file name was decoded)
            if (!TryCombineSafe(out var fname, paths[shardIndex], userPath, scopeS, rngFlags, filename))
                return false;
            if (!GetDiscFile(out var ext, out compType, out fi, fname))
                return false;
            if (scopeS != "public")
            {
                scope = UserStorageScopes.Protected;
                var session = context.Session;
                var a = session?.Auth;
                if (a == null)
                    throw new NoUserLoggedInException();
                if (scopeS == "private")
                {
                    scope = UserStorageScopes.Private;
                    if (GetUserPath(a.Guid) != userPath)
                        if (!session.IsValid(ForceAllow))
                            throw new UserNotAllowedException();
                }
                else
                {
                    if (scopeS != "protected")
                    {
                        var tokens = scopeS.Split('_', StringSplitOptions.RemoveEmptyEntries);
                        if (!a.IsValid(tokens))
                            if (!session.IsValid(ForceAllow))
                                throw new UserNotAllowedException();
                    }
                }
            }
            mime = MimeTypeMap.GetMimeType((ext ?? fi.Extension).FastToLower());
            if (markAsAccessed)
                PathExt.TouchAccess(fi);
            return true;
        }


        /// <inheritdoc />
        public IHttpRequestHandler Handler(HttpServerRequest context)
        {
            var l = context.LocalUrl;
            //  A zip download of several files (a one time ticket from PrepareZipDownload)
            if (l.FastStartsWith(ZipUrlPrefix))
                return GetZipHandler(context, l);
            if (!Validate(out var fi, out var mime, out var compType, out var isLink, out var scope, context, l, false))
                return null;
            var qs = context.QueryStringStart;
            if ((qs <= 0) || (!context.Url.AsSpan(qs).SequenceEqual("peak")))
                PathExt.TouchAccess(fi);
            //  Validated everything, return file data
            if (isLink)
            {
                bool supportTheme = false;
                var baseUrl = "../../../../../";
                var linkInfo = InternalLoadLink(fi.FullName);
                int type = 0;
                String newUrl = linkInfo.Url;
                String title = "embed";
                //  A link without an url groups its files: the file list page of the link (userStorage/link.html, CreateStoredLink)
                bool isGroup = newUrl == null;
                if (isGroup)
                {
                    newUrl = String.Concat(GroupPage, "?l=", Uri.EscapeDataString(l));
                    title = "files";
                }
                else if (newUrl.FastStartsWith(BaseUrlPrefix))
                    title = newUrl.Substring(newUrl.LastIndexOf('/') + 1);

                mime = MimeTypeMap.GetMimeFromUrl(isGroup ? GroupPage : newUrl);
                if (isGroup)
                {
                    supportTheme = true;
                }
                else if (mime.Item1.FastStartsWith("image/"))
                {
                //  Handle images specially
                    type = 1;
                    supportTheme = true;
                }
                else if (!newUrl.FastStartsWith(BaseUrlPrefix) && IsActiveContent(mime.Item1))
                {
                    //  A page of this site (ex: explore/table.html, chart/chart.html of the table and chart exporters) is framed as is:
                    //  the html extension viewer (view/html.html) frames it in a sandbox without allow-same-origin (meant for stored html),
                    //  where the site's own scripts fail (no storage, Locks API denied) and the page never starts.
                    supportTheme = true;
                }
                else
                {
                    var view = Manager.GetExtensionViewer("../" + newUrl);
                    if (view != null)
                    {
                        //  Use the extension viewer
                        newUrl = view;
                        supportTheme = true;
                        //  A stored page: the html viewer frames it without a sandbox of its own ("sandbox=0"), as the response of the file
                        //  decides (this site's origin for the user who stored it, the CSP sandbox for anyone else, see SandboxPolicy)
                        if (IsActiveContent(mime.Item1))
                            newUrl += (newUrl.Contains('?') ? "&" : "?") + "sandbox=0";
                    }
                }
                newUrl = baseUrl + newUrl;
                var x = context.GetQuery(null);
                if (x != null)
                    newUrl = String.Concat(newUrl, newUrl.Contains('?') ? '&' : '?', x);

                Dictionary<String, String> ps = new Dictionary<string, string>(8, StringComparer.Ordinal);
                ps["Base Url"] = baseUrl;
                ps["Url Name"] = newUrl;
                ps["Title Text"] = title;
                ps["Extre Themes"] = supportTheme ? "T" : "";
                var res = EmbeddTemplates[type].Get(ps);
                var mem = Encoding.UTF8.GetBytes(res);
                var t = fi.LastAccessTimeUtc;
                return new StaticMemoryHttpRequestHandler(l, "Embedded", mem, HttpServerTools.HtmlMime, EmbedComp, 30, 60, t, HttpServerTools.ToEtag(t));
                //context.SetResStatusCode(302);
                //context.SetResHeader("Location", newUrl);
                //return HttpServerTools.AlreadyHandled;
            }
            if (IsActiveContent(mime.Item1))
            {
                //  (a stored page, ex: one an AI made, is often a single file: its scripts are inline)
                context.AllowInlineScripts();
                if (!IsOwnFile(context, l))
                    SetSandbox(context);
            }
            return new FileHttpRequestHandler(mime, fi, Opt, true, compType);
        }

        /// <summary>
        /// True if a stored file (a validated site root relative url) is in the folder of the signed in user of a request: the reader is the one who stored it.
        /// </summary>
        /// <param name="context">The request</param>
        /// <param name="l">The site root relative url of the file</param>
        /// <returns>True if the session's user stored the file</returns>
        bool IsOwnFile(HttpServerRequest context, String l)
        {
            var guid = context.Session?.Auth?.Guid;
            if (String.IsNullOrEmpty(guid))
                return false;
            var bp = BaseUrlPrefix;
            if (bp.Length > 0)
            {
                if (!l.FastStartsWith(bp))
                    return false;
                l = l.Substring(bp.Length);
            }
            var e = l.IndexOf('/');
            return (e > 0) && l.AsSpan(0, e).SequenceEqual(GetUserPath(guid));
        }

        /// <summary>
        /// The Content-Security-Policy sandbox of stored files that can run scripts (html, svg, xml, see <see cref="IsActiveContent"/>) when someone else than the
        /// user who stored them reads them. Stored files are user content (uploads) or generated content (ex: html written by an LLM, which writes what its user
        /// asks for), so for other readers they run in a sandbox WITHOUT "allow-same-origin": scripts, forms, popups and downloads still work, but the document gets
        /// a unique (opaque) origin, so it can't read the cookies, storage or pages of this site, can't call its APIs as the reader and can't reach the page that
        /// shows it. Their requests to this site are cross site (no session cookie), so they only get public resources.
        /// The user who stored a file reads it with this site's origin (a page the AI made for the user, opened in the chat or in a tab, uses the apis of the site
        /// as the user): a stored page can't act as anyone but the one who stored it.
        /// </summary>
        public const String SandboxPolicy = "sandbox allow-scripts allow-forms allow-popups allow-popups-to-escape-sandbox allow-modals allow-downloads allow-presentation";

        /// <summary>
        /// Test if a mime type can run scripts when it's opened as a document (html, xhtml, svg, xml).
        /// </summary>
        /// <param name="mime">The mime type</param>
        /// <returns>True if it's active content that should be sandboxed</returns>
        static bool IsActiveContent(String mime)
        {
            if (String.IsNullOrEmpty(mime))
                return false;
            var m = mime.AsSpan();
            var i = m.IndexOf(';');
            if (i >= 0)
                m = m.Slice(0, i);
            m = m.Trim();
            return m.Equals("text/html", StringComparison.OrdinalIgnoreCase)
                || m.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
                || m.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase)
                || m.Equals("text/xml", StringComparison.OrdinalIgnoreCase)
                || m.Equals("application/xml", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Add the <see cref="SandboxPolicy"/> to the Content-Security-Policy of a response (keeping any existing policy, ex: frame-ancestors).
        /// </summary>
        /// <param name="context">The request</param>
        static void SetSandbox(HttpServerRequest context)
        {
            var csp = context.GetResHeader("Content-Security-Policy");
            context.SetResHeader("Content-Security-Policy", String.IsNullOrEmpty(csp) ? SandboxPolicy : String.Concat(csp, "; ", SandboxPolicy));
        }

        /// <inheritdoc />
        public IEnumerable<IHttpServerEndPoint> EnumEndPoints(string root = null) => HttpServerTools.NoEndPoints;


        static readonly IReadOnlyList<String> ForceAllow = new String[]
        {
            "debug",
            "admin",
        };


        #region StoredFile


        /// <summary>
        /// <see cref="FetchStoredFiles"/> and <see cref="FetchStoredUrls"/> as delegates, made once (a method group is a new delegate per call)
        /// </summary>
        Func<String, Task<Tuple<IReadOnlyList<StoredFile>, String>>> FetchStoredFilesFunc;

        Func<String, Task<Tuple<IReadOnlyList<StoredUrl>, String>>> FetchStoredUrlsFunc;

        /// <summary>
        /// Read files from disc
        /// </summary>
        /// <param name="userGuid">Guid of the user</param>
        /// <returns>The files and the the user path</returns>
        async Task<Tuple<IReadOnlyList<StoredFile>, String>> FetchStoredFiles(String userGuid)
        {
            using var _ = PerfMon.Track(nameof(FetchStoredFiles));
            userGuid = userGuid.Split('\n')[0];
            List<StoredFile> files = new List<StoredFile>();
            var defRetention = Retention;
            var retention = defRetention;
            var puh = PerUserHandler;
            if (puh != null)
                retention = (await puh.GetUserDataRetention(userGuid).ConfigureAwait(false)) ?? retention;
            var times = retention.Get(defRetention);
            var paths = Paths;
            var pl = paths.Length;
            var userPath = GetUserPath(userGuid);
            for (int i = 0; i < pl; ++i)
            {
                var pc = Path.Combine(paths[i], userPath);
                if (!Directory.Exists(pc))
                    continue;
                //  The sizes and times are from the enumeration (no file system call per file)
                var discFiles = new DirectoryInfo(pc).GetFiles("*", SearchOption.AllDirectories);
                var pcl = pc.Length + 1;
                var dl = discFiles.Length;
                for (int di = 0; di < dl; ++di)
                {
                    var fi = discFiles[di];
                    var parts = fi.FullName.Substring(pcl).Split(Path.DirectorySeparatorChar);
                    if (parts.Length != 3)
                        continue;
                    var r = parts[1];
                    if (r.Length == 1)
                        if (r.FastEquals("l"))
                            continue;
                    var scope = parts[0];
                    var isPrivate = scope.FastEquals("private");
                    String auth = "";
                    var sc = UserStorageScopes.Private;
                    if (!isPrivate)
                    {
                        sc = UserStorageScopes.Protected;
                        if (scope.FastEquals("public"))
                        {
                            sc = UserStorageScopes.Public;
                            auth = null;
                        }
                        else
                        {
                            if (!scope.FastEquals("protected"))
                            {
                                if (scope[0] != '_')
                                    continue;
                                var tokens = scope.Split('_', StringSplitOptions.RemoveEmptyEntries);
                                auth = String.Join(',', tokens);
                            }
                        }
                    }
                    var filename = parts[2];
                    var ext = Path.GetExtension(filename).FastToLower();
                    if (CompTypes.TryGetValue(ext, out var comp))
                        filename = filename.Substring(0, filename.Length - ext.Length);
                    var url = BaseUrlPrefix + String.Join('/', userPath, scope, parts[1], i, filename);
                    var la = fi.LastAccessTimeUtc;
                    var exp = la.Add(times[(int)sc]);
                    files.Add(new StoredFile(url, CalcDiscSize(i, fi.Length), comp?.HttpCode, isPrivate, auth, fi.LastWriteTimeUtc, la, exp, i));
                }

            }
            return new Tuple<IReadOnlyList<StoredFile>, String>(files, userPath);
        }

        /// <summary>
        /// Delete a stored file
        /// </summary>
        /// <param name="url">The url of the file</param>
        /// <param name="context">The request context (the file must belong to the logged in user, unless the user has a Debug or Admin token)</param>
        /// <returns>True when the file was deleted (never false: a file that is not found is a 409 with the reason, so the client can show why nothing was done)</returns>
        /// <exception cref="HttpResponseException">409: the file was not found (it may already be deleted)</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit("UserStorage")]
        [WebApiSessionRateLimit(30, 10, 5, 5)]
        public bool DeleteStoredFile(String url, HttpServerRequest context)
            => LinkedDeleteStoredFile(url, context) ? true : throw HttpResponseException.Gone("The file was not found (it may already be deleted): refresh the list");
        
        bool LinkedDeleteStoredFile(String url, HttpServerRequest context, bool isLinked = false)
        {
            using var _ = PerfMon.Track(nameof(DeleteStoredFile));
            var session = context.Session;
            var a = session?.Auth;
            if (a == null)
                throw new NoUserLoggedInException();
            var bp = BaseUrlPrefix;
            int r = 0;
            if (bp.Length > 0)
            {
                if (!url.FastStartsWith(bp))
                    return false;
                r = 1;
            }
            var parts = url.Split('/');
            if (parts.Length != (5 + r))
                return false;
            var userPath = parts[0 + r];
            if (userPath != GetUserPath(a.Guid))
            {
                if (!context.Session.IsValid(ForceAllow))
                    throw new UserNotAllowedException();
            }
            if (!uint.TryParse(parts[3 + r], out var shardIndex))
                return false;
            var paths = Paths;
            if (shardIndex >= (uint)paths.Length)
                return false;
            var randomGuid = parts[2 + r];
            if (randomGuid.Length <= 0)
                return false;     //  (an empty segment: "a//b" was an IndexOutOfRangeException, a 500)
            if (!isLinked)
            {
                //  A file that is part of a link can't be deleted, the link must be deleted first (it would show a missing file).
                //  Checked against the links on disc (not the cached list): another session may just have created a link.
                if (IsFileInAnyLink(parts[0 + r], url))
                    throw HttpResponseException.Refused(FileInLinkMessage);
                if (!IsUserDeletableFolder(randomGuid))
                    throw new UserNotAllowedException();
            }
            var pathShard = paths[shardIndex];
            var scope = parts[1 + r];
            //  The url segments must be plain names inside the shard (no path traversal)
            if (!TryCombineSafe(out var fname, pathShard, userPath, scope, randomGuid, parts[4 + r]))
                return false;
            if (!GetDiscFile(out var ext, out var compType, out var fi, fname))
                return false;
            DeleteFileAndEmptyPath(fi.FullName, pathShard.Length, false);
            if (!isLinked)
                context.Session.InvalidateCache();
            return true;
        }


        /// <summary>
        /// Delete any stored file, no auth checking!
        /// </summary>
        /// <param name="url">The url of the file</param>
        /// <returns>True if file was deleted</returns>
        public bool InternalDeleteStoredFile(String url)
        {
            using var _ = PerfMon.Track(nameof(InternalDeleteStoredFile));
            var bp = BaseUrlPrefix;
            int r = 0;
            if (bp.Length > 0)
            {
                if (!url.FastStartsWith(bp))
                    return false;
                r = 1;
            }
            var parts = url.Split('/');
            if (parts.Length != (5 + r))
                return false;
            var userPath = parts[0 + r];
            if (!uint.TryParse(parts[3 + r], out var shardIndex))
                return false;
            var paths = Paths;
            if (shardIndex >= (uint)paths.Length)
                return false;
            var scope = parts[1 + r];
            var pathShard = paths[shardIndex];
            //  The url segments must be plain names inside the shard (no path traversal)
            if (!TryCombineSafe(out var fname, pathShard, userPath, scope, parts[2 + r], parts[4 + r]))
                return false;
            if (!GetDiscFile(out var ext, out var compType, out var fi, fname))
                return false;
            DeleteFileAndEmptyPath(fi.FullName, pathShard.Length, false);
            return true;
        }


        /// <summary>
        /// Get all stored files of the logged in user
        /// </summary>
        /// <param name="context">The request context</param>
        /// <returns>The stored files</returns>
        /// <exception cref="NoUserLoggedInException">No user is logged in</exception>
        [WebApi]
        [WebApiAuth]
        public async Task<StoredFile[]> GetStoredFiles(HttpServerRequest context)
            => (await InternalGetStoredFiles(context).ConfigureAwait(false)).Item1.ToArray();


        /// <summary>
        /// Get all stored files of the logged in user (without the storage details)
        /// </summary>
        /// <param name="context">The request context</param>
        /// <returns>The stored files</returns>
        /// <exception cref="NoUserLoggedInException">No user is logged in</exception>
        [WebApi]
        [WebApiAuth]
        public async Task<StoredFileInfo[]> GetAllStoredFiles(HttpServerRequest context)
            => (await InternalGetStoredFiles(context).ConfigureAwait(false)).Item1.Select(x => x.Clone()).ToArray();

        /// <summary>
        /// Get all stored files for the logged in user
        /// </summary>
        /// <param name="context">The request context</param>
        /// <returns>The files and the the user path</returns>
        /// <exception cref="NoUserLoggedInException">No user is logged in</exception>
        public ValueTask<Tuple<IReadOnlyList<StoredFile>, String>> InternalGetStoredFiles(HttpServerRequest context)
        {
            using var _ = PerfMon.Track(nameof(InternalGetStoredFiles));
            var session = context.Session;
            var a = session.Auth;
            if (a == null)
                throw new NoUserLoggedInException();
            var key = String.Join('\n', a.Guid, session.CacheTimeStamp);
            return StoredFileCache.GetOrUpdateAsync(key, FetchStoredFilesFunc ??= FetchStoredFiles);
        }

        //  (the MyStoredFiles / MyStoredUrls tables were replaced by the file browser page userStorage/index.html, see UserStorageService_Browser.cs)

        readonly FastMemCache<string, Tuple<IReadOnlyList<StoredFile>, String>> StoredFileCache = new FastMemCache<string, Tuple<IReadOnlyList<StoredFile>, String>>(TimeSpan.FromSeconds(14), StringComparer.Ordinal);

        #endregion // StoredFile


        #region StoredUrl


        /// <summary>
        /// Read urls from disc
        /// </summary>
        /// <param name="userGuid">Guid of the user</param>
        /// <returns>The urls and the the user path</returns>
        async Task<Tuple<IReadOnlyList<StoredUrl>, String>> FetchStoredUrls(String userGuid)
        {
            using var _ = PerfMon.Track(nameof(FetchStoredUrls));
            userGuid = userGuid.Split('\n')[0];
            List<StoredUrl> urls = new List<StoredUrl>();
            var defRetention = Retention;
            var retention = defRetention;
            var puh = PerUserHandler;
            if (puh != null)
                retention = (await puh.GetUserDataRetention(userGuid).ConfigureAwait(false)) ?? retention;
            var times = retention.Get(defRetention);
            var paths = Paths;
            var pl = paths.Length;
            var compExt = CompExt;
            var compExtL = compExt.Length;
            var userPath = GetUserPath(userGuid);
            for (int i = 0; i < pl; ++i)
            {
                var pc = Path.Combine(paths[i], userPath);
                if (!Directory.Exists(pc))
                    continue;
                //  The sizes and times are from the enumeration (no file system call per file)
                var discUrls = new DirectoryInfo(pc).GetFiles("*", SearchOption.AllDirectories);
                var pcl = pc.Length + 1;
                var dl = discUrls.Length;
                for (int di = 0; di < dl; ++di)
                {
                    var fi = discUrls[di];
                    var parts = fi.FullName.Substring(pcl).Split(Path.DirectorySeparatorChar);
                    if (parts.Length != 3)
                        continue;
                    var r = parts[1];
                    if (r.Length != 1)
                        continue;
                    if (!r.FastEquals("l"))
                        continue;
                    var scope = parts[0];
                    var isPrivate = scope.FastEquals("private");
                    String auth = "";
                    var sc = UserStorageScopes.Private;
                    if (!isPrivate)
                    {
                        sc = UserStorageScopes.Protected;
                        if (scope.FastEquals("public"))
                        {
                            sc = UserStorageScopes.Public;
                            auth = null;
                        }
                        else
                        {
                            if (!scope.FastEquals("protected"))
                            {
                                if (scope[0] != '_')
                                    continue;
                                var tokens = scope.Split('_', StringSplitOptions.RemoveEmptyEntries);
                                auth = String.Join(',', tokens);
                            }
                        }
                    }
                    var urlname = parts[2];
                    var isCompressed = (compExt != null) && urlname.EndsWith(compExt);
                    if (isCompressed)
                        urlname = urlname.Substring(0, urlname.Length - compExtL);
                    var url = BaseUrlPrefix + String.Join('/', userPath, scope, parts[1], i, urlname.Substring(0, urlname.Length - 1 - Ser.Extension.Length));
                    var la = fi.LastAccessTimeUtc;
                    var exp = la.Add(times[(int)sc]);
                    urls.Add(new StoredUrl(url, CalcDiscSize(i, fi.Length), isCompressed, isPrivate, auth, fi.LastWriteTimeUtc, la, exp, i));
                }

            }
            return new Tuple<IReadOnlyList<StoredUrl>, String>(urls, userPath);
        }


        /// <summary>
        /// Delete a stored url
        /// </summary>
        /// <param name="url">The url</param>
        /// <param name="context">The request context (the url must belong to the logged in user, unless the user has a Debug or Admin token)</param>
        /// <returns>True when the url was deleted (never false: a url that is not found is a 409 with the reason, so the client can show why nothing was done)</returns>
        /// <exception cref="HttpResponseException">409: the url was not found (it may already be deleted)</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit("UserStorage")]
        [WebApiSessionRateLimit(30, 10, 5, 5)]
        public bool DeleteStoredUrl(String url, HttpServerRequest context)
            => InternalDeleteStoredUrl(url, context) ? true : throw HttpResponseException.Gone("The url was not found (it may already be deleted): refresh the list");

        bool InternalDeleteStoredUrl(String url, HttpServerRequest context)
        {
            using var _ = PerfMon.Track(nameof(DeleteStoredUrl));
            var session = context.Session;
            var a = session?.Auth;
            if (a == null)
                throw new NoUserLoggedInException();
            var bp = BaseUrlPrefix;
            int r = 0;
            if (bp.Length > 0)
            {
                if (!url.FastStartsWith(bp))
                    return false;
                r = 1;
            }
            var parts = url.Split('/');
            if (parts.Length != (5 + r))
                return false;
            var userPath = parts[0 + r];
            if (userPath != GetUserPath(a.Guid))
            {
                if (!context.Session.IsValid(ForceAllow))
                    throw new UserNotAllowedException();
            }
            if (!uint.TryParse(parts[3 + r], out var shardIndex))
                return false;
            var paths = Paths;
            if (shardIndex >= (uint)paths.Length)
                return false;
            var randomGuid = parts[2 + r];
            if (!randomGuid.FastEquals("l"))
                throw new UserNotAllowedException();
            var scope = parts[1 + r];
            var pathShard = paths[shardIndex];
            var filename = TrimLinkFilename(parts[4 + r]);
            if (filename == null)
                return false;
            //  The url segments must be plain names inside the shard (no path traversal)
            if (!TryCombineSafe(out var fname, pathShard, userPath, scope, randomGuid, String.Concat(filename, '.', Ser.Extension)))
                return false;
            var fi = new FileInfo(fname);
            if (!fi.Exists)
            {
                var ce = CompExt;
                if (ce == null)
                    return false;
                fi = new FileInfo(fname + ce);
                if (!fi.Exists)
                    return false;
            }
            var link = InternalLoadLink(fi.FullName);
            var linkedFiles = link.Files;
            //  The link is deleted first: its files are then no longer part of it
            DeleteFileAndEmptyPath(fi.FullName, pathShard.Length, true);
            if (linkedFiles != null)
            {
                //  Only the files that belong to the link (stored for it, not user deletable, ex: the copies the chat made) are deleted with it,
                //  the user's own files that a link groups (CreateStoredLink) are kept.
                //  A file that another link of the user still uses is kept too.
                foreach (var x in linkedFiles)
                {
                    var rf = GetRandomFolder(x);
                    if ((rf == null) || IsUserDeletableFolder(rf))
                        continue;
                    if (IsFileInAnyLink(userPath, x))
                        continue;
                    LinkedDeleteStoredFile(x, context, true);
                }
            }
            context.Session.InvalidateCache();
            return true;
        }

        /// <summary>
        /// Get all stored urls
        /// </summary>
        /// <param name="context">The request context</param>
        /// <returns>The stored urls</returns>
        /// <exception cref="NoUserLoggedInException">No user is logged in</exception>
        [WebApi]
        [WebApiAuth]
        public async Task<StoredUrl[]> GetStoredUrls(HttpServerRequest context)
            => (await InternalGetStoredUrls(context).ConfigureAwait(false)).Item1.ToArray();


        /// <summary>
        /// Get all stored links
        /// </summary>
        /// <param name="context">The request context</param>
        /// <returns>The stored links (without the storage details)</returns>
        /// <exception cref="NoUserLoggedInException">No user is logged in</exception>
        [WebApi]
        [WebApiAuth]
        public async Task<StoredLinkInfo[]> GetAllStoredLinks(HttpServerRequest context)
            => (await InternalGetStoredUrls(context).ConfigureAwait(false)).Item1.Select(x => x.Clone()).ToArray();

        /// <inheritdoc/>
        Task<bool> IUserStorageService.DeleteStoredFile(HttpServerRequest context, String url)
            => Task.FromResult(LinkedDeleteStoredFile(url, context));

        /// <inheritdoc/>
        Task<bool> IUserStorageService.DeleteStoredLink(HttpServerRequest context, String url)
            => Task.FromResult(InternalDeleteStoredUrl(url, context));


        /// <summary>
        /// Get all stored urls for the logged in user
        /// </summary>
        /// <param name="context">The request context</param>
        /// <returns>The urls and the the user path</returns>
        /// <exception cref="NoUserLoggedInException">No user is logged in</exception>
        public ValueTask<Tuple<IReadOnlyList<StoredUrl>, String>> InternalGetStoredUrls(HttpServerRequest context)
        {
            using var _ = PerfMon.Track(nameof(InternalGetStoredUrls));
            var session = context.Session;
            var a = session.Auth;
            if (a == null)
                throw new NoUserLoggedInException();
            var key = String.Join('\n', a.Guid, session.CacheTimeStamp);
            return StoredUrlCache.GetOrUpdateAsync(key, FetchStoredUrlsFunc ??= FetchStoredUrls);
        }

        readonly FastMemCache<string, Tuple<IReadOnlyList<StoredUrl>, String>> StoredUrlCache = new FastMemCache<string, Tuple<IReadOnlyList<StoredUrl>, String>>(TimeSpan.FromSeconds(14), StringComparer.Ordinal);

        #endregion // StoredUrl



        /// <inheritdoc />
        public PerfMonitor PerfMon { get; } = new PerfMonitor(nameof(UserStorageService));

        /// <inheritdoc />
        public IEnumerable<Stats> GetStats()
        {
            foreach (var x in StoredFileCache.GetStats(nameof(UserStorageService), "FileCache."))
                yield return x;
            foreach (var x in DeleteExceptions.GetStats(nameof(UserStorageService), "Delete."))
                yield return x;
        }

        UserStorageLink InternalLoadLink(String filename)
        {
            using var _ = PerfMon.Track(nameof(InternalLoadLink));
            using var d = FileReadOnlyMemory.Read(filename);
            if (!filename.FastEndsWith(CompExt))
                return Ser.Create<UserStorageLink>(d.Memory);
            using var e = Comp.GetUnmanagedDecompressed(d.Memory.Span);
            return Ser.Create<UserStorageLink>(e.Memory);
        }

    }

    sealed class UserStorageLink
    {
        public string Url;
        public String[] Files;
    }

}
