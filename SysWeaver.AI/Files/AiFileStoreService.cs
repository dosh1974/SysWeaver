using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Chat;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The temporary file stores of the AI chats (one per chat with all of its agents) and of services without a chat (ex: MCP), and the http
    /// module that serves their files at "aifiles/...":
    /// - "aifiles/c/{chat}/{name}": a file of a chat, only the http session that owns the chat can read it.
    /// - "aifiles/s/{id}/{name}": a copy that every user of a shared chat can read (GetVisibleUrl), the server checks the join auth of the chat.
    /// - "aifiles/x/{store}/{random}_{name}": a file of an expiring store (<see cref="IAiFileStores.CreateExpiringStore"/>), anyone with the url can read it.
    /// There is one instance per service manager: the first <see cref="AiServiceBase"/> that is registered registers it, it is unregistered when the
    /// last one is unregistered (reference counted). It also registers the json and xml validators and beautifiers and the svg validator.
    /// </summary>
    /// <remarks>
    /// The disc folders are "AiFiles" in the app folders (<see cref="Folders.AllAppFolders"/>, a store's folder is selected by hashing its name),
    /// they are emptied when the service starts and when it's disposed.
    /// </remarks>
    public sealed class AiFileStoreService : IHttpServerModule, IAiFileStores, IHaveValidators, IHaveBeautifiers, IHaveStats, IChatContentStore, IDisposable
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Stores.Count.ToString(), " AI file stores");

        /// <summary>
        /// The url path of all files (relative to the site root)
        /// </summary>
        public const String UrlRoot = "aifiles/";

        /// <summary>
        /// The name of the folder in the app folders
        /// </summary>
        public const String FolderName = "AiFiles";

        /// <summary>
        /// The key of the random id of an http session (a value of the session, the session token is never used: it changes when a user logs in)
        /// </summary>
        const String SessionIdKey = "AiFileStore.SessionId";

        /// <summary>
        /// How often expiring stores remove old files
        /// </summary>
        static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(1);

        AiFileStoreService(ServiceManager sm)
        {
            Manager = sm;
            Roots = Folders.AllAppFolders.Select(x => Path.Combine(x, FolderName)).ToArray();
            ClearRoots();
            AsyncHandler = GetHandler;
            PruneTimer = new Timer(_ => Prune(), null, PruneInterval, PruneInterval);
        }

        readonly ServiceManager Manager;

        /// <summary>
        /// The disc folders of the stores
        /// </summary>
        readonly IReadOnlyList<String> Roots;

        readonly Timer PruneTimer;

        /// <summary>
        /// The stores, key is <see cref="AiFileStore.Key"/> (lower case)
        /// </summary>
        readonly ConcurrentDictionary<String, AiFileStore> Stores = new(StringComparer.Ordinal);

        long RemovedExpired;

        void ClearRoots()
        {
            foreach (var r in Roots)
            {
                try
                {
                    if (Directory.Exists(r))
                        Directory.Delete(r, true);
                }
                catch (Exception ex)
                {
                    Manager?.AddMessage("AI file stores: can't empty the folder " + r.ToQuoted(), ex, MessageLevels.Warning);
                }
            }
        }

        void Prune()
        {
            try
            {
                long count = 0;
                foreach (var s in Stores.Values)
                    if (s.Lifetime.HasValue)
                        count += s.RemoveExpired();
                if (count > 0)
                    Interlocked.Add(ref RemovedExpired, count);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Dispose all stores and empty the disc folders
        /// </summary>
        public void Dispose()
        {
            PruneTimer.Dispose();
            foreach (var s in Stores.Values.ToArray())
                s.Dispose();
            ClearRoots();
        }

        #region Instances

        static readonly Dictionary<ServiceManager, (AiFileStoreService Service, List<AiServiceBase> Users)> Instances = new();

        /// <summary>
        /// Add an AI service, the instance is created and registered with the first one
        /// </summary>
        internal static void Add(ServiceManager sm, AiServiceBase service)
        {
            if ((sm == null) || (service == null))
                return;
            AiFileStoreService created = null;
            lock (Instances)
            {
                if (!Instances.TryGetValue(sm, out var i))
                {
                    created = new AiFileStoreService(sm);
                    i = (created, new List<AiServiceBase>());
                    Instances.Add(sm, i);
                }
                if (i.Users.Contains(service))
                    return;
                i.Users.Add(service);
            }
            if (created != null)
                sm.Register(created, null, false);
        }

        /// <summary>
        /// Remove an AI service, the instance is unregistered and disposed with the last one
        /// </summary>
        internal static void Remove(ServiceManager sm, AiServiceBase service)
        {
            if ((sm == null) || (service == null))
                return;
            AiFileStoreService removed = null;
            lock (Instances)
            {
                if (!Instances.TryGetValue(sm, out var i) || !i.Users.Remove(service) || (i.Users.Count > 0))
                    return;
                Instances.Remove(sm);
                removed = i.Service;
            }
            try
            {
                sm.Unregister(removed);
            }
            catch
            {
                //  The service manager unregisters everything when it's disposed, it may have done so already
            }
            removed.Dispose();
        }

        /// <summary>
        /// Get the instance of a service manager
        /// </summary>
        /// <param name="sm">The service manager, null for the only instance (null if there are none or several)</param>
        /// <returns>The instance, null if there is none</returns>
        public static AiFileStoreService Get(ServiceManager sm)
        {
            lock (Instances)
            {
                if (sm != null)
                    return Instances.TryGetValue(sm, out var i) ? i.Service : null;
                return Instances.Count == 1 ? Instances.Values.First().Service : null;
            }
        }

        #endregion//Instances

        #region Stores

        /// <summary>
        /// A random lower case id (128 bits, hex)
        /// </summary>
        static String RandomId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        /// <summary>
        /// A part of a url and a folder name: letters, digits, '-' and '_'
        /// </summary>
        static String Token(String s, String def)
        {
            if (String.IsNullOrWhiteSpace(s))
                return def;
            var sb = new StringBuilder(s.Length);
            foreach (var c in s.Trim())
                sb.Append(((c < 128) && Char.IsLetterOrDigit(c)) || (c == '-') || (c == '_') ? c : '_');
            var t = sb.ToString().Trim('_');
            if (t.Length > 48)
                t = t.Substring(0, 48);
            return t.Length > 0 ? t : def;
        }

        /// <summary>
        /// Get the random id of an http session that its stores are kept under
        /// </summary>
        static String GetSessionId(HttpSession s, bool create)
        {
            if (s == null)
                return null;
            if (s.TryGet<String>(SessionIdKey, out var id) && !String.IsNullOrEmpty(id))
                return id;
            if (!create)
                return null;
            id = RandomId();
            if (s.TryAdd(SessionIdKey, id))
                return id;
            return s.TryGet(SessionIdKey, out id) ? id : null;
        }

        String DiscFolderOf(String folderName)
            => Path.Combine(Folders.SelectFolder(Roots, folderName), folderName);

        AiFileStore AddStore(AiFileStore s)
        {
            if (!Stores.TryAdd(s.Key, s))
                return null;
            s.OnDisposed += x => Stores.TryRemove(new KeyValuePair<String, AiFileStore>(x.Key, x));
            return s;
        }

        /// <summary>
        /// Create the store of a chat (and its agents), disposed when the http session closes (and by the chat when it's disposed)
        /// </summary>
        /// <param name="chatId">The id of the chat (a readable part of the urls), may be null</param>
        /// <param name="hs">The http session of the chat, null if it has none (then the files can only be read by tools, not over http)</param>
        /// <param name="limits">The limits</param>
        /// <returns>The store</returns>
        public AiFileStore CreateChatStore(String chatId, HttpSession hs, AiFileStoreLimits limits)
        {
            var sid = GetSessionId(hs, true) ?? ("n" + RandomId());
            var seg = Token(chatId, "chat");
            for (int i = 1; ; ++i)
            {
                var s = i == 1 ? seg : String.Concat(seg, "_", i.ToString());
                var lower = s.ToLowerInvariant();
                var store = AddStore(new AiFileStore(this, sid + "/" + lower, UrlRoot + "c/" + s + "/", "../", DiscFolderOf(sid + "_" + lower), limits, null, false, null));
                if (store == null)
                    continue;
                if (hs != null)
                {
                    Action<HttpSession> onClose = _ => store.Dispose();
                    hs.OnClose += onClose;
                    store.OnDisposed += _ => hs.OnClose -= onClose;
                }
                return store;
            }
        }

        /// <summary>
        /// Create the store of the shared copies of a chat store (disposed with it)
        /// </summary>
        internal AiFileStore CreateSharedStore(AiFileStore owner, IReadOnlyList<String> auth)
        {
            auth ??= [];
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(String.Concat(owner.Key, "|", String.Join(',', auth), "|", RandomId())))).Substring(0, 24);
            var key = "s/" + hash;
            var limits = owner.Limits.Clone();
            return AddStore(new AiFileStore(this, key, UrlRoot + "s/" + hash + "/", "../", DiscFolderOf("s_" + hash), limits, null, false, auth))
                ?? throw new InvalidOperationException("Can't create the shared copies of the file store");
        }

        /// <inheritdoc />
        public IAiExpiringFileStore CreateExpiringStore(String name, TimeSpan lifetime, long maxDiscBytes)
        {
            var t = Token(name, null);
            if ((t == null) || (t != name?.Trim()))
                throw new ArgumentException("The name of a store may only contain the letters a-z, A-Z, the digits 0-9, '-' and '_'", nameof(name));
            var lower = t.ToLowerInvariant();
            var limits = new AiFileStoreLimits
            {
                AlwaysDisc = true,
                MaxDiscBytes = Math.Max(1L << 20, maxDiscBytes),
                MaxMemoryBytes = 1L << 20,
                DiscThresholdBytes = 0,
                DocumentVersions = 0,
            };
            if (lifetime <= TimeSpan.Zero)
                lifetime = TimeSpan.FromMinutes(1);
            return AddStore(new AiFileStore(this, "x/" + lower, UrlRoot + "x/" + t + "/", "", DiscFolderOf("x_" + lower), limits, lifetime, true, null))
                ?? throw new ArgumentException("A file store named " + t.ToQuoted() + " exists", nameof(name));
        }

        /// <summary>
        /// Get the url path (relative to the site root, unescaped, without a query) of an url: "../", "./", "/", the server prefix and the
        /// scheme and host of an absolute url are removed
        /// </summary>
        /// <param name="url">The url</param>
        /// <returns>The path, null if the url is empty</returns>
        public static String GetLocalPath(String url)
        {
            if (String.IsNullOrWhiteSpace(url))
                return null;
            var s = url.Trim();
            var q = s.IndexOfAny(['?', '#']);
            if (q >= 0)
                s = s.Substring(0, q);
            var sch = s.IndexOf("://", StringComparison.Ordinal);
            if (sch > 0)
            {
                var p = s.IndexOf('/', sch + 3);
                s = p < 0 ? "" : s.Substring(p + 1);
            }
            for (; ; )
            {
                if (s.StartsWith("../", StringComparison.Ordinal))
                    s = s.Substring(3);
                else if (s.StartsWith("./", StringComparison.Ordinal))
                    s = s.Substring(2);
                else if (s.StartsWith('/'))
                    s = s.Substring(1);
                else
                    break;
            }
            //  The server may run below a path (ex: "https://host/app/aifiles/..."), the store urls start at "aifiles/"
            var r = s.IndexOf(UrlRoot, StringComparison.OrdinalIgnoreCase);
            if ((r > 0) && (s[r - 1] == '/'))
                s = s.Substring(r);
            try
            {
                return Uri.UnescapeDataString(s);
            }
            catch
            {
                return s;
            }
        }

        /// <summary>
        /// Find the store of an url path (as <see cref="GetLocalPath(string)"/> gives it)
        /// </summary>
        /// <param name="path">The url path</param>
        /// <param name="session">The http session that asks: a chat store is only found for the session that owns it, a shared copy only for a
        /// session with the auth of the chat</param>
        /// <returns>The store, null if not found (or not allowed)</returns>
        internal AiFileStore FindStore(String path, HttpSession session)
        {
            if ((path == null) || !path.StartsWith(UrlRoot, StringComparison.OrdinalIgnoreCase))
                return null;
            var a = path.IndexOf('/', UrlRoot.Length);
            if (a < 0)
                return null;
            var b = path.IndexOf('/', a + 1);
            if (b < 0)
                return null;
            var kind = path.Substring(UrlRoot.Length, a - UrlRoot.Length);
            var seg = path.Substring(a + 1, b - a - 1).ToLowerInvariant();
            String key;
            if (String.Equals(kind, "c", StringComparison.OrdinalIgnoreCase))
            {
                var sid = GetSessionId(session, false);
                if (sid == null)
                    return null;
                key = sid + "/" + seg;
            }
            else if (String.Equals(kind, "s", StringComparison.OrdinalIgnoreCase))
            {
                key = "s/" + seg;
            }
            else if (String.Equals(kind, "x", StringComparison.OrdinalIgnoreCase))
            {
                key = "x/" + seg;
            }
            else
            {
                return null;
            }
            if (!Stores.TryGetValue(key, out var s))
                return null;
            var auth = s.Auth;
            if ((auth != null) && ((session == null) || !session.IsValid(auth)))
                return null;
            return s;
        }

        /// <summary>
        /// Read a file of any store that the http session of a request may read
        /// </summary>
        /// <param name="url">The url of the file</param>
        /// <param name="request">The request (its http session)</param>
        /// <returns>The file, null if the url isn't a file of a store (or the session may not read it)</returns>
        public Task<MemoryFile> TryRead(String url, HttpServerRequest request)
        {
            var store = FindStore(GetLocalPath(url), request?.Session);
            return store == null ? Task.FromResult<MemoryFile>(null) : store.TryRead(url);
        }

        /// <summary>
        /// Read a file of any store of the service manager of a request (see <see cref="TryRead(string, HttpServerRequest)"/>)
        /// </summary>
        /// <param name="url">The url of the file</param>
        /// <param name="request">The request (its http session)</param>
        /// <param name="sm">The service manager, null for the only instance</param>
        /// <returns>The file, null if the url isn't a file of a store</returns>
        public static Task<MemoryFile> TryReadAny(String url, HttpServerRequest request, ServiceManager sm = null)
        {
            var p = GetLocalPath(url);
            if ((p == null) || !p.StartsWith(UrlRoot, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<MemoryFile>(null);
            var s = Get(sm);
            return s == null ? Task.FromResult<MemoryFile>(null) : s.TryRead(url, request);
        }

        /// <summary>
        /// Find a document by its file name in the store that has another file, ex: a script that names another one (see <see cref="AiFileStore.FindDocument"/>)
        /// </summary>
        /// <param name="url">The url of a file of the store</param>
        /// <param name="name">The file name of the document</param>
        /// <param name="request">The request (its http session)</param>
        /// <param name="sm">The service manager, null for the only instance</param>
        /// <returns>The url of the document, null if there is none (or the session may not read the store)</returns>
        public static String FindBeside(String url, String name, HttpServerRequest request, ServiceManager sm = null)
            => Get(sm)?.FindStore(GetLocalPath(url), request?.Session)?.FindDocument(name);

        #endregion//Stores

        #region IHttpServerModule

        /// <inheritdoc />
        public String[] OnlyForPrefixes { get; } = [UrlRoot];

        /// <inheritdoc />
        public IReadOnlyList<String> ChatContentPrefixes { get; } = [UrlRoot];

        /// <inheritdoc />
        public Func<HttpServerRequest, ValueTask<IHttpRequestHandler>> AsyncHandler { get; }

        /// <inheritdoc />
        public IEnumerable<IHttpServerEndPoint> EnumEndPoints(String root = null) => HttpServerTools.NoEndPoints;

        static readonly HttpCompressionPriority Comp = HttpCompressionPriority.GetSupportedEncoders(WebDefaults.CachedCompression);

        /// <summary>
        /// The request options of disc files that the server checks no auth for (the lookup checks the session), and of each shared store
        /// </summary>
        readonly ConcurrentDictionary<String, RequestOptions> DiscOptions = new(StringComparer.Ordinal);

        RequestOptions GetDiscOptions(IReadOnlyList<String> auth)
        {
            var a = auth == null ? null : String.Join(',', auth);
            return DiscOptions.GetOrAdd(a ?? "\0", _ => new RequestOptions(0, 0, 1 << 20, WebDefaults.CachedCompression, a));
        }

        ValueTask<IHttpRequestHandler> GetHandler(HttpServerRequest r)
        {
            var path = GetLocalPath(r.LocalUrl);
            var store = FindStore(path, r.Session);
            if (store == null)
                return ValueTask.FromResult<IHttpRequestHandler>(null);
            var key = path.Substring(store.UrlPath.Length).TrimEnd('/').ToLowerInvariant();
            var e = key.Length > 0 ? store.FindKey(key) : null;
            if ((e == null) || (e.Location == AiFileLocations.Folder))
                return ValueTask.FromResult<IHttpRequestHandler>(null);
            if (IsActiveContent(e.Mime))
            {
                //  (a page the AI made is a single file: its scripts are inline)
                r.AllowInlineScripts();
                if (!IsSessionStore(store))
                    SetSandbox(r);
            }
            if (e.Location == AiFileLocations.Disc)
            {
                var path2 = e.DiscPath;
                if (path2 == null)
                    return ValueTask.FromResult<IHttpRequestHandler>(null);
                var fi = new FileInfo(path2);
                if (!fi.Exists)
                    return ValueTask.FromResult<IHttpRequestHandler>(null);
                return ValueTask.FromResult<IHttpRequestHandler>(new FileHttpRequestHandler(MimeTypeMap.GetMimeType(fi.Extension), fi, GetDiscOptions(store.Auth), true, null, false, true));
            }
            IHttpRequestHandler h;
            lock (e.Lock)
            {
                h = e.Handler;
                if ((h == null) || (e.HandlerVersion != e.Version))
                {
                    var data = e.GetMemoryBytes();
                    if (data == null)
                        return ValueTask.FromResult<IHttpRequestHandler>(null);
                    h = new StaticMemoryHttpRequestHandler(r.LocalUrl, "AI file store", data, e.Mime, IsTextMime(e.Mime) ? Comp : null, 0, 0, e.Modified, null, null, store.Auth, 0, true);
                    e.Handler = h;
                    e.HandlerVersion = e.Version;
                }
            }
            return ValueTask.FromResult(h);
        }

        static bool IsTextMime(String mime) => AiFileStore.IsTextMime(mime);

        /// <summary>
        /// True if a store is the store of a chat of an http session ("c" urls): only that session can read it (<see cref="FindStore"/>), so the
        /// one who reads a file is the one whose chat made it. Its active content runs with this site's origin: a page the AI made uses the apis
        /// of the site as the user, in the chat and in a tab of its own. The shared copies ("s") and the external stores ("x") are read by others,
        /// so their active content gets the <see cref="SandboxPolicy"/> (whoever can write to a chat could otherwise run scripts as the reader).
        /// </summary>
        static bool IsSessionStore(AiFileStore store)
        {
            var k = store.Key;
            return !(k.StartsWith("s/", StringComparison.Ordinal) || k.StartsWith("x/", StringComparison.Ordinal));
        }

        /// <summary>
        /// The Content-Security-Policy sandbox of the files that can run scripts of the stores that others than the owning session read (see
        /// <see cref="IsSessionStore"/>): scripts, forms and popups work, but the document gets a unique origin, so it can't read the cookies,
        /// storage or pages of this site or call its APIs as the reader (the same policy as the user storage).
        /// </summary>
        public const String SandboxPolicy = "sandbox allow-scripts allow-forms allow-popups allow-popups-to-escape-sandbox allow-modals allow-downloads allow-presentation";

        /// <summary>
        /// Test if a mime type can run scripts when it's opened as a document (html, xhtml, svg, xml)
        /// </summary>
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

        static void SetSandbox(HttpServerRequest r)
        {
            var csp = r.GetResHeader("Content-Security-Policy");
            r.SetResHeader("Content-Security-Policy", String.IsNullOrEmpty(csp) ? SandboxPolicy : String.Concat(csp, "; ", SandboxPolicy));
        }

        #endregion//IHttpServerModule

        #region Validators and beautifiers

        /// <inheritdoc />
        public IEnumerable<IValidator> Validators => [JsonTextFormat.Instance, XmlTextFormat.Instance, SvgValidator.Instance];

        /// <inheritdoc />
        public IEnumerable<IBeautifier> Beautifiers => [JsonTextFormat.Instance, XmlTextFormat.Instance];

        #endregion//Validators and beautifiers

        #region Stats

        /// <inheritdoc />
        public IEnumerable<Stats> GetStats()
        {
            const String sys = "AI file stores";
            var all = Stores.Values.ToArray();
            yield return new Stats(sys, "Stores", all.Length, "The number of file stores (chats with files, shared copies, MCP)");
            yield return new Stats(sys, "Files", all.Sum(x => (long)x.Count), "The number of files in all stores");
            yield return new Stats(sys, "Memory", all.Sum(x => x.MemoryBytes), "The bytes the files use in memory", SysWeaver.Data.TableDataByteSizeAttribute.Instance);
            yield return new Stats(sys, "Disc", all.Sum(x => x.DiscBytes), "The bytes the files use on disc", SysWeaver.Data.TableDataByteSizeAttribute.Instance);
            yield return new Stats(sys, "Expired", Interlocked.Read(ref RemovedExpired), "The number of files of expiring stores (MCP) that were removed because they weren't used");
        }

        #endregion//Stats
    }
}
