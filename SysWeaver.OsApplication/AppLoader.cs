using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// A snapshot of the state of an <see cref="AppLoader"/>.
    /// </summary>
    public sealed class AppLoadStatus
    {
        /// <summary>
        /// The last message (info or above) of the service manager, null if none yet
        /// </summary>
        public String Text { get; init; }

        /// <summary>
        /// The level of <see cref="Text"/>
        /// </summary>
        public MessageLevels Level { get; init; }

        /// <summary>
        /// The number of manifest entries that are loaded
        /// </summary>
        public int Done { get; init; }

        /// <summary>
        /// The number of entries in the manifest (0 if unknown)
        /// </summary>
        public int Total { get; init; }

        /// <summary>
        /// True when all services are loaded and <see cref="Url"/> is set
        /// </summary>
        public bool Loaded { get; init; }

        /// <summary>
        /// The url to show (when <see cref="Loaded"/>)
        /// </summary>
        public String Url { get; init; }

        /// <summary>
        /// Why loading failed, null if it didn't (yet)
        /// </summary>
        public String Error { get; init; }

        /// <summary>
        /// The last warnings and errors (newest last), helps explaining <see cref="Error"/>
        /// </summary>
        public IReadOnlyList<String> Problems { get; init; } = [];
    }

    /// <summary>
    /// Loads the services of the manifest (a <see cref="ServiceManager"/>) on a background thread, reports the progress and finds the url of the web UI.
    /// Platform independent, used by the OS specific <see cref="IAppHost"/> implementations.
    /// </summary>
    public sealed class AppLoader
    {
        /// <summary>
        /// Create a loader (call <see cref="Start"/> to load)
        /// </summary>
        /// <param name="p">The application parameters</param>
        /// <param name="onStart">Optional callback to execute after all services in the manifest file have been created (on the loading thread)</param>
        public AppLoader(AppParams p, Action<ServiceManager> onStart)
        {
            Params = p;
            OnStart = onStart;
        }

        /// <summary>
        /// The application parameters
        /// </summary>
        public readonly AppParams Params;
        readonly Action<ServiceManager> OnStart;

        /// <summary>
        /// Raised (on any thread) when <see cref="Status"/> changes, the handler should be fast (ex: post to the UI thread)
        /// </summary>
        public event Action StatusChanged;

        /// <summary>
        /// Raised (on any thread) when a service asks for a restart of the process (<see cref="ServiceManager.RestartProcess"/>).
        /// The host should stop the loader and start the application again.
        /// </summary>
        public event Action RestartRequested;

        /// <summary>
        /// The current state
        /// </summary>
        public AppLoadStatus Status => CurrentStatus;
        volatile AppLoadStatus CurrentStatus = new AppLoadStatus();

        /// <summary>
        /// The service manager, null until it's created (it's created when all services are loaded)
        /// </summary>
        public ServiceManager Manager { get; private set; }

        /// <summary>
        /// The in process http server that serves the web UI, null if the web UI is served by a http server that listens on a port (from the manifest), or until the services are loaded.
        /// The host must hand every request of the embedded browser for its <see cref="AppHttpServer.Origin"/> to <see cref="AppHttpServer.Process"/>.
        /// </summary>
        public AppHttpServer InProcessServer { get; private set; }

        /// <summary>
        /// Set by an OS back-end whose browser can't be served in process (before <see cref="Start"/>): creates (and registers) the http server
        /// that serves the web UI when the manifest has no http server, instead of an <see cref="AppHttpServer"/> (ex: a server on a loopback prefix, the Linux back-end).
        /// </summary>
        public Action<ServiceManager> CreateDefaultServer { get; set; }

        Task LoadTask;
        readonly Object Lock = new Object();
        readonly Queue<String> Problems = new Queue<String>();
        String[] ManifestTypes = [];
        int Done;
        String LastText;
        MessageLevels LastLevel;

        /// <summary>
        /// Start loading the services on a background thread
        /// </summary>
        public void Start()
        {
            lock (Lock)
            {
                if (LoadTask != null)
                    return;
                var t = new Task(Load, TaskCreationOptions.LongRunning);
                LoadTask = t;
                t.Start(TaskScheduler.Default);
            }
        }

        /// <summary>
        /// Dispose the services: waits for the loading to complete (or fail) first
        /// </summary>
        public async Task Stop()
        {
            Task t;
            lock (Lock)
            {
                t = LoadTask;
                LoadTask = Task.CompletedTask;
            }
            if (t != null)
            {
                try
                {
                    await t.ConfigureAwait(false);
                }
                catch
                {
                }
            }
            var m = Manager;
            Manager = null;
            if (m == null)
                return;
            try
            {
                m.Dispose();
            }
            catch (Exception ex)
            {
                AppHost.WriteError("Failed to dispose the services", ex);
            }
        }

        void Update(Func<AppLoadStatus, AppLoadStatus> change)
        {
            lock (Lock)
                CurrentStatus = change(CurrentStatus);
            try
            {
                StatusChanged?.Invoke();
            }
            catch
            {
            }
        }

        AppLoadStatus With(AppLoadStatus s, bool? loaded = null, String url = null, String error = null)
            => new AppLoadStatus
            {
                Text = LastText,
                Level = LastLevel,
                Done = Done,
                Total = ManifestTypes.Length,
                Loaded = loaded ?? s.Loaded,
                Url = url ?? s.Url,
                Error = error ?? s.Error,
                Problems = Problems.ToArray(),
            };

        /// <summary>
        /// Receives the messages of the service manager (on the thread that adds them)
        /// </summary>
        sealed class StatusMessageHandler : MessageHandler
        {
            public StatusMessageHandler(AppLoader l) : base(Modes.NativeSync)
            {
                L = l;
            }
            readonly AppLoader L;

            protected override Task Add(Message message)
            {
                L.OnMessage(message);
                return CompletedTask;
            }
        }

        /// <summary>
        /// The most problems (warnings and errors) to remember
        /// </summary>
        const int MaxProblems = 6;

        void OnMessage(Message m)
        {
            var level = m.Level;
            if (level < MessageLevels.Info)
                return;
            var text = m.Text?.Trim();
            if (String.IsNullOrEmpty(text))
                return;
            var ex = m.Exception;
            if ((ex != null) && (level >= MessageLevels.Warning))
                text = String.Concat(text, " (", ex.GetType().Name, ": ", ex.Message, ")");
            Update(s =>
            {
                LastText = text;
                LastLevel = level;
                if (level >= MessageLevels.Warning)
                {
                    Problems.Enqueue(text);
                    while (Problems.Count > MaxProblems)
                        Problems.Dequeue();
                }
                return With(s);
            });
        }

        void OnServiceAdded(Object instance, ServiceInfo info)
        {
            //  The manifest entries are created in order: advance to the entry of this type (instances that aren't in the manifest are ignored)
            var n = instance?.GetType().FullName;
            if (n == null)
                return;
            var types = ManifestTypes;
            var l = types.Length;
            for (int i = Done; i < l; ++i)
            {
                if (!String.Equals(types[i], n, StringComparison.Ordinal))
                    continue;
                Update(s =>
                {
                    Done = i + 1;
                    return With(s);
                });
                return;
            }
        }

        /// <summary>
        /// Get the type names (no assembly) of the entries in the manifest file (for the progress)
        /// </summary>
        static String[] ReadManifestTypes()
        {
            try
            {
                var fn = ServiceManager.GetManifestFileName();
                if (fn == null)
                    return [];
                using var doc = JsonDocument.Parse(File.ReadAllText(fn), new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return [];
                List<String> types = new List<String>();
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    String t = null;
                    if ((e.ValueKind == JsonValueKind.Object) && e.TryGetProperty("Type", out var tp) && (tp.ValueKind == JsonValueKind.String))
                        t = tp.GetString();
                    var c = t?.IndexOf(',') ?? -1;
                    types.Add((c < 0 ? t : t.Substring(0, c))?.Trim() ?? "");
                }
                return types.ToArray();
            }
            catch
            {
                return [];
            }
        }

        void Load()
        {
            ManifestTypes = ReadManifestTypes();
            Update(s => With(s));
            ServiceManager man = null;
            var handler = new StatusMessageHandler(this);
            try
            {
                man = new ServiceManager(true, sm =>
                {
                    sm.AddMessageHandler(handler);
                    sm.OnServiceAdded += OnServiceAdded;
                }, sm => RestartRequested?.Invoke());
                Manager = man;
                man.OnServiceAdded -= OnServiceAdded;
                InProcessServer = GetInProcessServer(man);
                OnStart?.Invoke(man);
                var url = GetUrl(man, Params, out var error);
                if (url == null)
                {
                    man.AddMessage(error, MessageLevels.Error);
                    Update(s => With(s, false, null, error));
                    return;
                }
                if ((!(InProcessServer?.IsOwnUrl(url) ?? false)) && !WaitForServer(url))
                {
                    error = "The web server doesn't answer on " + url.ToQuoted() + " (is the port used by another application?)";
                    man.AddMessage(error, MessageLevels.Error);
                    Update(s => With(s, false, null, error));
                    return;
                }
                man.AddMessage("Showing " + url.ToQuoted(), MessageLevels.Info);
                Done = ManifestTypes.Length;
                Update(s => With(s, true, url));
            }
            catch (Exception ex)
            {
                AppHost.WriteError("Failed to load the services", ex);
                var error = "Failed to load the services: " + ex.Message;
                Update(s => With(s, false, null, error));
            }
            finally
            {
                if (man != null)
                    man.RemoveMessageHandler(handler);
            }
        }

        /// <summary>
        /// The in process server: the one in the manifest (an <see cref="AppHttpServerService"/> entry), or a new one if the manifest has no http server at all.
        /// Null if the manifest has a http server that listens on a port (it serves the web UI), or the OS back-end creates its own (<see cref="CreateDefaultServer"/>).
        /// </summary>
        AppHttpServer GetInProcessServer(ServiceManager man)
        {
            var servers = man.GetAll<HttpServerBase>(ServiceInstanceTypes.LocalOnly, ServiceInstanceOrders.Oldest).ToList();
            var own = servers.OfType<AppHttpServer>().FirstOrDefault();
            if (own != null)
                return own;
            if (servers.Count > 0)
                return null;
            var create = CreateDefaultServer;
            if (create != null)
            {
                create(man);
                return null;
            }
            var p = Params.InProcessServer ?? new AppHttpServerParams();
            if (String.IsNullOrWhiteSpace(p.Origin))
                p.Origin = AppHttpServerParams.DefaultOrigin(Params.Name);
            var service = new AppHttpServerService(man, p);
            man.Register(service, p.InstanceName, true, typeof(AppHttpServerParams));
            return service.AppServer;
        }

        /// <summary>
        /// Wait (at most a few seconds) until something accepts connections on the port of the url
        /// </summary>
        static bool WaitForServer(String url)
        {
            Uri u;
            try
            {
                u = new Uri(url);
            }
            catch
            {
                return false;
            }
            for (int i = 0; i < 20; ++i)
            {
                try
                {
                    using var c = new TcpClient();
                    if (c.ConnectAsync(u.DnsSafeHost, u.Port).Wait(1000) && c.Connected)
                        return true;
                }
                catch
                {
                }
                Thread.Sleep(250);
            }
            return false;
        }

        static bool IsLoopback(String host)
            => host.FastEquals("localhost") || host.FastEquals("127.0.0.1") || host.FastEquals("[::1]") || host.FastEquals("::1");

        /// <summary>
        /// Find the url of the web UI: <see cref="AppParams.StartUrl"/>, or the best prefix of the http servers followed by <see cref="AppParams.StartPage"/>.
        /// Prefixes are ranked: a loopback host, a wildcard host with http, a wildcard host with https, anything else.
        /// </summary>
        /// <param name="man">The service manager</param>
        /// <param name="p">The application parameters</param>
        /// <param name="error">Why no url was found</param>
        /// <returns>The url, null if none was found</returns>
        public static String GetUrl(ServiceManager man, AppParams p, out String error)
        {
            error = null;
            var s = p.StartUrl?.Trim();
            if (!String.IsNullOrEmpty(s))
                return s;
            String best = null;
            int bestRank = int.MaxValue;
            bool haveServer = false;
            var servers = man.GetAll<HttpServerBase>(ServiceInstanceTypes.LocalOnly, ServiceInstanceOrders.Oldest).ToList();
            //  The in process server (if any) serves the web UI
            var own = servers.OfType<AppHttpServer>().FirstOrDefault();
            if (own != null)
                servers = [own];
            foreach (var server in servers)
            {
                haveServer = true;
                foreach (var prefix in server.AllPrefixes)
                {
                    if (String.IsNullOrEmpty(prefix))
                        continue;
                    var isHttps = prefix.FastStartsWith("https://");
                    var hs = prefix.IndexOf("://") + 3;
                    var he = prefix.IndexOfAny([':', '/'], hs);
                    if (he < 0)
                        he = prefix.Length;
                    var host = prefix.Substring(hs, he - hs);
                    var wild = (host == "*") || (host == "+");
                    int rank = (IsLoopback(host) || (server is AppHttpServer)) ? 0 : (wild ? (isHttps ? 2 : 1) : 3);
                    if (rank >= bestRank)
                        continue;
                    bestRank = rank;
                    best = wild ? String.Concat(prefix.AsSpan(0, hs), "localhost", prefix.AsSpan(he)) : prefix;
                }
            }
            if (best == null)
            {
                if (haveServer)
                {
                    error = "The web server couldn't listen on any of its prefixes (is the port used by another application?)";
                    return null;
                }
                error = "No http server serves the web UI";
                return null;
            }
            if (!best.EndsWith('/'))
                best += '/';
            try
            {
                return new Uri(new Uri(best), p.StartPage ?? "").AbsoluteUri;
            }
            catch (Exception ex)
            {
                error = "Invalid start page " + p.StartPage.ToQuoted() + " for prefix " + best.ToQuoted() + ": " + ex.Message;
                return null;
            }
        }
    }
}
