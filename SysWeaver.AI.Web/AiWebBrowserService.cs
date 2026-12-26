using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.MicroService;
using SysWeaver.Net;
using SysWeaver.WebBrowser;

namespace SysWeaver.AI
{
    /// <summary>
    /// AI tools that browse the web with a browser of the service manager (<see cref="IBrowserService"/>, typically a PlaywrightBrowser): open
    /// windows, navigate, read a page as text with refs of its elements, click, type, press keys, use the mouse, take screenshots, look at a
    /// page, run javascript and download files. Every file (screenshots, downloads) goes to the file store of the AI chat, the tools answer urls.
    /// <para>
    /// Windows belong to a user's http session (the chat and its agents share them), have short ids ("w1a2b"), and are closed when unused for
    /// <see cref="AiWebBrowserParams.IdleCloseMinutes"/>. With a browser that can automate a window (<see cref="IBrowserWindowAutomation"/>):
    /// a window that a page opens (a popup) becomes a window of its own, a download of a page is saved to the chat's file store, and dialogs are
    /// answered (accepted by default); the next tool call on the window reports each of these as an event.
    /// </para>
    /// <para>
    /// Also registers the web browser agent (<see cref="WebBrowserAgent"/>) on the AI services (<see cref="AiWebBrowserParams.Agent"/>).
    /// </para>
    /// </summary>
    [AiToolPrefix("Browser")]
    public sealed partial class AiWebBrowserService : IHaveAiTools, IRunTimeWebApiAuth, IDisposable
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat("Web browser tools, ", Windows.Count.ToString(CultureInfo.InvariantCulture), " windows open");

        /// <summary>
        /// Create the service
        /// </summary>
        /// <param name="manager">The service manager (with a browser service)</param>
        /// <param name="p">The parameters, null for the defaults</param>
        public AiWebBrowserService(ServiceManager manager, AiWebBrowserParams p = null)
        {
            ArgumentNullException.ThrowIfNull(manager);
            p ??= new AiWebBrowserParams();
            Params = p;
            Manager = manager;
            Auth = p.Auth;
            MethodAuths = new Dictionary<String, String>(StringComparer.Ordinal)
            {
                ["*"] = p.Auth,
                [nameof(RunScript)] = p.ScriptAuth,
            }.Freeze();
            MaxWindowsPerUser = Math.Max(1, p.MaxWindowsPerUser);
            MaxWindows = Math.Max(1, p.MaxWindows);
            IdleClose = TimeSpan.FromMinutes(Math.Max(1, p.IdleCloseMinutes));
            DownloadWait = TimeSpan.FromSeconds(Math.Max(0, p.DownloadWaitSeconds));
            SnapshotJs = ReadScript("snapshot.js");
            ElementJs = ReadScript("element.js");
            if (p.Agent)
            {
                foreach (var x in manager.UniqueInstances)
                    if (x is IAiService ai)
                        AddAgent(ai);
                manager.OnServiceAdded += Manager_OnServiceAdded;
            }
            if (GetBrowser(false) == null)
                manager.AddMessage("AiWebBrowser: there is no browser service (ex: a PlaywrightBrowser) yet, the tools fail until there is one", MessageLevels.Warning);
            IdleTask = new PeriodicTask(CloseIdle, 30000, true, true, true);
        }

        /// <summary>
        /// Close all windows
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref IsDisposed, 1) != 0)
                return;
            Manager.OnServiceAdded -= Manager_OnServiceAdded;
            IdleTask.Dispose();
            foreach (var x in AgentServices.ToArray())
                x.RemoveAgentTemplate(WebBrowserAgentTemplate.DefaultId);
            foreach (var w in Windows.Values.ToArray())
                Close(w, false);
            TryDeleteFolder(TempRoot);
        }

        int IsDisposed;
        readonly ServiceManager Manager;
        internal readonly AiWebBrowserParams Params;
        readonly PeriodicTask IdleTask;
        readonly int MaxWindowsPerUser;
        readonly int MaxWindows;
        readonly TimeSpan IdleClose;
        readonly TimeSpan DownloadWait;
        readonly String SnapshotJs;
        readonly String ElementJs;

        /// <summary>
        /// The auth of the tools (<see cref="AiWebBrowserParams.Auth"/>)
        /// </summary>
        public readonly String Auth;

        /// <inheritdoc/>
        public IReadOnlyDictionary<String, String> MethodAuths { get; init; }

        #region Agent

        readonly List<IAiService> AgentServices = new List<IAiService>();

        void Manager_OnServiceAdded(Object instance, ServiceInfo info)
        {
            if (instance is IAiService ai)
                AddAgent(ai);
        }

        void AddAgent(IAiService ai)
        {
            lock (AgentServices)
            {
                if (AgentServices.Contains(ai))
                    return;
                if (ai.AddAgentTemplate<WebBrowserAgent>(new WebBrowserAgentTemplate(this)))
                    AgentServices.Add(ai);
            }
        }

        #endregion//Agent

        #region Browser

        /// <summary>
        /// The browser service to open windows with
        /// </summary>
        IBrowserService GetBrowser(bool throwIfNone = true)
        {
            var name = Params.BrowserInstance;
            var b = String.IsNullOrEmpty(name) ? Manager.TryGet<IBrowserService>() : Manager.TryGet<IBrowserService>(name);
            if ((b == null) && throwIfNone)
                throw new Exception("There is no web browser service (add a PlaywrightBrowser to the services)");
            return b;
        }

        static String ReadScript(String name)
        {
            using var s = typeof(AiWebBrowserService).Assembly.GetManifestResourceStream("SysWeaver.AI.Web." + name)
                ?? throw new Exception("The embedded script " + name.ToQuoted() + " is missing");
            using var r = new StreamReader(s, Encoding.UTF8);
            return r.ReadToEnd().Trim();
        }

        #endregion//Browser

        #region Windows

        /// <summary>
        /// An open window
        /// </summary>
        internal sealed class Win
        {
            public Win(String id, String owner, IBrowserWindow window, String openerId, IAiFileStore store)
            {
                Id = id;
                Owner = owner;
                W = window;
                A = window as IBrowserWindowAutomation;
                I = window as IBrowserWindowInput;
                OpenerId = openerId;
                Store = store;
                LastUsed = Environment.TickCount64;
            }

            public readonly String Id;
            public readonly String Owner;
            public readonly IBrowserWindow W;
            /// <summary>Null if the browser can't automate its windows</summary>
            public readonly IBrowserWindowAutomation A;
            /// <summary>Null if the browser can't send input</summary>
            public readonly IBrowserWindowInput I;
            public readonly String OpenerId;
            public readonly SemaphoreSlim Lock = new SemaphoreSlim(1, 1);
            public long LastUsed;
            /// <summary>Where downloads go: the file store of the last call</summary>
            public IAiFileStore Store;
            public bool DialogAccept = true;
            public String PromptText;
            public volatile bool Closed;
            public int DownloadCount;
            readonly List<String> Events = new List<String>();
            public readonly List<BrowserDownloadInfo> Downloads = new List<BrowserDownloadInfo>();
            public readonly List<Task> PendingDownloads = new List<Task>();

            public String Url => A?.CurrentUrl ?? W.Url;

            public void AddEvent(String e)
            {
                lock (Events)
                {
                    //  (a page that loops dialogs or popups)
                    if (Events.Count >= 50)
                        Events.RemoveAt(0);
                    Events.Add(e);
                }
            }

            public String[] PeekEvents()
            {
                lock (Events)
                    return Events.Count == 0 ? null : Events.ToArray();
            }

            public String[] TakeEvents()
            {
                lock (Events)
                {
                    if (Events.Count == 0)
                        return null;
                    var e = Events.ToArray();
                    Events.Clear();
                    return e;
                }
            }

            public Task[] Pending()
            {
                lock (PendingDownloads)
                    return PendingDownloads.ToArray();
            }
        }

        readonly ConcurrentDictionary<String, Win> Windows = new ConcurrentDictionary<String, Win>(StringComparer.Ordinal);

        const String OwnerKey = "AiWebBrowser.Owner";

        static String NewId(int bytes) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));

        /// <summary>
        /// The owner of the windows of a request: its http session (a chat and its agents)
        /// </summary>
        static String OwnerOf(HttpServerRequest request)
        {
            var s = request?.Session ?? throw new UnauthorizedAccessException("The web browser tools need a session");
            return s.GetOrCreate(OwnerKey, () => NewId(12));
        }

        static IAiToolContext ToolContext(HttpServerRequest request)
            => (request?.Properties != null) && request.Properties.TryGetValue(OpenAiToolExt.RequestAiToolContext, out var o) ? o as IAiToolContext : null;

        int CountOf(String owner) => Windows.Values.Count(x => x.Owner == owner);

        /// <summary>
        /// Throws if a user can't open one more window
        /// </summary>
        void CheckLimits(String owner)
        {
            if (CountOf(owner) >= MaxWindowsPerUser)
                throw new InvalidOperationException(String.Concat("You have ", MaxWindowsPerUser.ToString(CultureInfo.InvariantCulture), " windows open, the most there can be: close one (BrowserCloseWindow) or use one of them (BrowserListWindows)"));
            if (Windows.Count >= MaxWindows)
                throw new InvalidOperationException("The browser has too many windows open, try again later");
        }

        /// <summary>
        /// Add a window and get its events
        /// </summary>
        Win Register(IBrowserWindow window, String owner, String openerId, IAiFileStore store)
        {
            Win w;
            for (; ; )
            {
                w = new Win("w" + NewId(3), owner, window, openerId, store);
                if (Windows.TryAdd(w.Id, w))
                    break;
            }
            var a = w.A;
            if (a != null)
            {
                a.Popup += (_, e) => OnPopup(w, e);
                a.Download += (_, d) => OnDownload(w, d);
                a.Dialog += (_, d) => OnDialog(w, d);
                a.Closed += (_, _) => OnClosed(w);
            }
            return w;
        }

        /// <summary>
        /// Get a window of the user of a request
        /// </summary>
        Win GetWin(String windowId, HttpServerRequest request)
        {
            var owner = OwnerOf(request);
            windowId = windowId?.Trim();
            if (String.IsNullOrEmpty(windowId))
                throw AiTool.MissingArgument("WindowId");
            if (!Windows.TryGetValue(windowId, out var w) || (w.Owner != owner) || w.Closed)
                throw new ArgumentException(String.Concat("There is no window ", windowId.ToQuoted(), " (it was closed, or closed itself): list the windows with BrowserListWindows or open one with BrowserOpenWindow"));
            return w;
        }

        /// <summary>
        /// Use a window (one call at a time per window)
        /// </summary>
        async Task<T> Use<T>(String windowId, HttpServerRequest request, Func<Win, Task<T>> f)
        {
            var w = GetWin(windowId, request);
            await w.Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (w.Closed)
                    throw new ArgumentException(String.Concat("The window ", w.Id, " was closed"));
                Volatile.Write(ref w.LastUsed, Environment.TickCount64);
                var store = ToolContext(request)?.FileStore;
                if (store != null)
                    w.Store = store;
                return await f(w).ConfigureAwait(false);
            }
            finally
            {
                w.Lock.Release();
            }
        }

        /// <summary>
        /// Close a window and the windows it opened
        /// </summary>
        /// <param name="w">The window</param>
        /// <param name="tellOpener">True to tell the window that opened it (it closed itself)</param>
        /// <returns>The ids of the closed windows</returns>
        List<String> Close(Win w, bool tellOpener)
        {
            List<String> closed = new();
            if (!Windows.TryRemove(w.Id, out _))
                return closed;
            w.Closed = true;
            //  The popups first: they're closed with the context of their opener anyway
            foreach (var x in Windows.Values.Where(x => x.OpenerId == w.Id).ToArray())
                closed.AddRange(Close(x, false));
            closed.Add(w.Id);
            if (tellOpener && (w.OpenerId != null) && Windows.TryGetValue(w.OpenerId, out var opener))
                opener.AddEvent(String.Concat("The window ", w.Id, " (a popup) closed itself"));
            try
            {
                w.W.Dispose();
            }
            catch
            {
            }
            return closed;
        }

        bool CloseIdle()
        {
            var now = Environment.TickCount64;
            var max = (long)IdleClose.TotalMilliseconds;
            foreach (var w in Windows.Values.ToArray())
            {
                //  (a popup lives as long as its opener is used)
                var last = Volatile.Read(ref w.LastUsed);
                if ((w.OpenerId != null) && Windows.TryGetValue(w.OpenerId, out var o))
                    last = Math.Max(last, Volatile.Read(ref o.LastUsed));
                if ((now - last) > max)
                {
                    Manager.AddMessage(String.Concat("AiWebBrowser: closing the idle window ", w.Id, " (", w.Url, ")"), MessageLevels.Debug);
                    Close(w, false);
                }
            }
            PruneFolder(Path.Combine(TempRoot, "uploads"), TimeSpan.FromDays(1));
            return true;
        }

        #endregion//Windows

        #region Page events

        void OnPopup(Win opener, BrowserPopupEventArgs e)
        {
            if ((Volatile.Read(ref IsDisposed) != 0) || opener.Closed)
                return;
            var url = e.Window.Url;
            if ((CountOf(opener.Owner) >= MaxWindowsPerUser) || (Windows.Count >= MaxWindows))
            {
                opener.AddEvent(String.Concat("The page opened a new window (", url, ") that was closed: too many windows are open (close some with BrowserCloseWindow)"));
                return;
            }
            var w = Register(e.Window, opener.Owner, opener.Id, opener.Store);
            Volatile.Write(ref w.LastUsed, Environment.TickCount64);
            w.DialogAccept = opener.DialogAccept;
            w.PromptText = opener.PromptText;
            e.Handled = true;
            opener.AddEvent(String.Concat("The page opened a new window (a popup) with the WindowId ", w.Id, String.IsNullOrEmpty(url) || url == "about:blank" ? "" : ": " + url, ", use it with the WindowId"));
        }

        void OnDownload(Win w, IBrowserDownload d)
        {
            d.Handled = true;
            Interlocked.Increment(ref w.DownloadCount);
            var t = SaveDownload(w, d);
            lock (w.PendingDownloads)
                w.PendingDownloads.Add(t);
            _ = t.ContinueWith(x =>
            {
                lock (w.PendingDownloads)
                    w.PendingDownloads.Remove(x);
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// Save a download of a page to the chat's file store (with the window's events)
        /// </summary>
        async Task SaveDownload(Win w, IBrowserDownload d)
        {
            var name = SafeFileName(d.SuggestedFileName, d.Url, null);
            var info = new BrowserDownloadInfo
            {
                Name = name,
                Source = d.Url,
            };
            var folder = Path.Combine(TempRoot, "downloads", NewId(8));
            try
            {
                PathExt.EnsureFolderExist(folder);
                var path = Path.Combine(folder, name);
                await d.SaveAs(path).WaitAsync(TimeSpan.FromMinutes(15)).ConfigureAwait(false);
                var len = new FileInfo(path).Length;
                info.Size = len;
                if (len > Params.MaxDownloadBytes)
                    throw new Exception(String.Concat("it's larger than ", (Params.MaxDownloadBytes >> 20).ToString(CultureInfo.InvariantCulture), " MB"));
                var store = w.Store ?? throw new Exception("there is no file store to put it in (not called from an AI chat)");
                info.Url = await store.AddDiscFile(name, path, true, false, "WebBrowser").ConfigureAwait(false);
                w.AddEvent(String.Concat("Downloaded ", name, " (", len.ToString(CultureInfo.InvariantCulture), " bytes) from ", d.Url, ": ", info.Url));
            }
            catch (Exception ex)
            {
                info.Error = ex.Message;
                w.AddEvent(String.Concat("The download of ", name, " from ", d.Url, " failed: ", ex.Message));
                await d.Cancel().ConfigureAwait(false);
            }
            finally
            {
                TryDeleteFolder(folder);
                lock (w.Downloads)
                {
                    if (w.Downloads.Count >= 100)
                        w.Downloads.RemoveAt(0);
                    w.Downloads.Add(info);
                }
            }
        }

        static void OnDialog(Win w, IBrowserDialog d)
        {
            d.Handled = true;
            var type = d.Type ?? "alert";
            //  (leaving a page that asks if it may be left: always)
            var accept = w.DialogAccept || (type == "beforeunload");
            var prompt = type == "prompt";
            var text = prompt ? (w.PromptText ?? d.DefaultValue ?? "") : null;
            _ = accept ? d.Accept(text) : d.Dismiss();
            var sb = new StringBuilder("The page showed ");
            sb.Append(type == "alert" ? "an alert" : "a " + type).Append(" dialog");
            if (!String.IsNullOrWhiteSpace(d.Message))
                sb.Append(' ').Append(Clip(d.Message, 300).ToQuoted());
            sb.Append(": ").Append(accept ? "accepted (OK)" : "dismissed (Cancel)");
            if (prompt && accept)
                sb.Append(" with ").Append(text.ToQuoted());
            if (type != "alert" && type != "beforeunload")
                sb.Append(" (change how with BrowserDialogs)");
            w.AddEvent(sb.ToString());
        }

        void OnClosed(Win w)
        {
            if (w.Closed)
                return;
            Close(w, true);
        }

        #endregion//Page events

        #region Helpers

        /// <summary>
        /// The folder of the downloads (while they're written) and of the files given to file inputs
        /// </summary>
        static readonly String TempRoot = Path.Combine(Path.GetTempPath(), "SysWeaverAiWeb", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

        static String Clip(String s, int max)
        {
            s = (s ?? "").Trim();
            return s.Length <= max ? s : String.Concat(s.AsSpan(0, max - 1), "…");
        }

        /// <summary>
        /// A safe file name: the suggested name, else the last segment of the url, else "download" (with an extension of the mime type)
        /// </summary>
        internal static String SafeFileName(String suggested, String url, String mime)
        {
            var n = suggested;
            if (String.IsNullOrWhiteSpace(n) && !String.IsNullOrEmpty(url))
            {
                var last = url.Split('?', '#')[0].TrimEnd('/');
                last = last.Substring(last.LastIndexOf('/') + 1);
                try
                {
                    n = Uri.UnescapeDataString(last);
                }
                catch
                {
                    n = last;
                }
            }
            var sb = new StringBuilder();
            foreach (var ch in n ?? "")
            {
                if (Char.IsControl(ch) || (Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0) || (ch == '/') || (ch == '\\') || (ch == ':'))
                    sb.Append('_');
                else
                    sb.Append(ch);
            }
            var s = sb.ToString().Trim().Trim('.');
            if (s.Length > 100)
            {
                var ext = Path.GetExtension(s);
                s = String.Concat(s.AsSpan(0, Math.Max(1, 100 - ext.Length)), ext);
            }
            if (s.Length == 0)
                s = "download";
            if ((Path.GetExtension(s).Length == 0) && !String.IsNullOrEmpty(mime))
            {
                if (MimeTypeMap.TryGetExtensions(mime, out var exts) && (exts.Count > 0) && !String.IsNullOrEmpty(exts[0]))
                    s += exts[0].StartsWith('.') ? exts[0] : "." + exts[0];
            }
            return s;
        }

        /// <summary>
        /// Check an url that a tool loads: http or https, and not on a private network unless allowed
        /// </summary>
        /// <returns>The url</returns>
        async Task<String> CheckUrl(String url)
        {
            url = url?.Trim().Trim('"');
            if (String.IsNullOrEmpty(url))
                throw AiTool.MissingArgument("Url");
            if (String.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase))
                return url;
            //  ("example.com" is meant as a web site)
            if (!url.Contains("://", StringComparison.Ordinal))
                url = "https://" + url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || ((u.Scheme != Uri.UriSchemeHttp) && (u.Scheme != Uri.UriSchemeHttps)))
                throw new ArgumentException(String.Concat("Only http and https urls can be opened, not ", url.ToQuoted()));
            if (!Params.AllowPrivateNetworks)
                await CheckHost(u.DnsSafeHost).ConfigureAwait(false);
            return u.AbsoluteUri;
        }

        static async Task CheckHost(String host)
        {
            IPAddress[] ips;
            if (IPAddress.TryParse(host, out var ip))
                ips = [ip];
            else if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
                ips = [IPAddress.Loopback];
            else
            {
                try
                {
                    ips = await Dns.GetHostAddressesAsync(host).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    throw new ArgumentException(String.Concat("The host ", host.ToQuoted(), " can't be found: ", ex.Message));
                }
            }
            foreach (var x in ips)
                if (IsPrivate(x))
                    throw new UnauthorizedAccessException(String.Concat("The host ", host.ToQuoted(), " is on the local machine or a private network, which the browser tools may not open"));
        }

        static bool IsPrivate(IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
                return true;
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                return (b[0] == 10) || (b[0] == 127) || (b[0] == 0)
                    || ((b[0] == 172) && (b[1] >= 16) && (b[1] <= 31))
                    || ((b[0] == 192) && (b[1] == 168))
                    || ((b[0] == 169) && (b[1] == 254))
                    || ((b[0] == 100) && (b[1] >= 64) && (b[1] <= 127));
            }
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var b = ip.GetAddressBytes();
                return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ((b[0] & 0xfe) == 0xfc);
            }
            return false;
        }

        static void TryDeleteFolder(String folder)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);
            }
            catch
            {
            }
        }

        static void PruneFolder(String folder, TimeSpan maxAge)
        {
            try
            {
                var di = new DirectoryInfo(folder);
                if (!di.Exists)
                    return;
                var old = DateTime.UtcNow - maxAge;
                foreach (var d in di.GetDirectories())
                    if (d.CreationTimeUtc < old)
                        TryDeleteFolder(d.FullName);
            }
            catch
            {
            }
        }

        #endregion//Helpers
    }
}
