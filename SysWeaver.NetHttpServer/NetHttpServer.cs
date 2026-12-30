using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Security;
using SysWeaver.Translation;

namespace SysWeaver.Net
{

    /// <summary>
    /// An HTTP server based on <see cref="HttpListener"/> (http.sys on Windows), see <see cref="NetHttpServerParams"/> for the configuration.
    /// </summary>
    public class NetHttpServer : HttpServerBase, IDisposable
    {

        static Exception ValidatePrefix(String p)
        {
            try
            {
                var l = new HttpListener();
                l.Prefixes.Add(p);
                l.Start();
                l.Stop();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Create a server (the server is not started until <see cref="Start"/> is called).
        /// Prefixes that can't be used are ignored (with a warning) if <see cref="NetHttpServerParams.IgnoreBadPrefixes"/> is set, else an exception is thrown.
        /// </summary>
        /// <param name="msg">Optional message host used for logging.</param>
        /// <param name="translator">The translator used to translate responses.</param>
        /// <param name="audit">The API audit service.</param>
        /// <param name="certProviders">The available certificate providers by name (required for prefixes that specify a certificate).</param>
        /// <param name="auth">The authentication manager.</param>
        /// <param name="firewallHandler">Handler used to add the prefixes to the firewall.</param>
        /// <param name="p">Optional parameters, null to use the defaults.</param>
        /// <exception cref="Exception">Thrown if <see cref="HttpListener"/> isn't supported, or a prefix or certificate provider is invalid and bad prefixes are not ignored.</exception>
        public NetHttpServer(IMessageHost msg, ITranslator translator, IApiAuditService audit, IReadOnlyDictionary<String, ICertificateProvider> certProviders, AuthManager auth, IFirewallHandler firewallHandler, NetHttpServerParams p = null)
            : base(msg, translator, audit, auth, firewallHandler, p, typeof(HttpListenerException))
        {
            if (!HttpListener.IsSupported)
                throw new Exception(Prefix + "Windows XP SP2 or Server 2003 is required to use the HttpListener class.");
            p = p ?? new NetHttpServerParams();
            PerfMon.Enabled = p.PerMon;
            var listenOn = p.ListenOn;
            if ((listenOn == null) || (listenOn.Length <= 0) || (listenOn[0] == null))
                listenOn = [HttpServerPrefix.DefaultExternalHttps];
            HttpListener l = new HttpListener();
            var duration = TimeSpan.FromMinutes(5);
            var timeOut = l.TimeoutManager;
            timeOut.DrainEntityBody = duration;
            timeOut.IdleConnection = duration;
            l.IgnoreWriteExceptions = true;
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
#pragma warning disable CA1416
                timeOut.EntityBody = duration;
                timeOut.HeaderWait = duration;
                timeOut.MinSendBytesPerSecond = 1;
                timeOut.RequestQueue = duration;
#pragma warning restore
            }
            var prefixes = new List<HttpServerPrefix>();
            var seen = new HashSet<string>();
            //var certs = new Dictionary<int, Tuple<ICertificateProvider, HttpServerPrefix>>();
            var certs = new List<Tuple<int, ICertificateProvider, HttpServerPrefix>>();

            //ServicePointManager.CheckCertificateRevocationList = true;
            /*            ServicePointManager.UseNagleAlgorithm = true;
                        ServicePointManager.Expect100Continue = true;
                        ServicePointManager.DefaultConnectionLimit = 100000;
              */
            bool haveFirewall = false;
            String localPrefix = null;
            foreach (var prefix in listenOn)
            {
                if (prefix == null)
                    continue;
                var pre = prefix.Prefix?.Trim();
                if (String.IsNullOrEmpty(pre))
                    continue;
                var certName = prefix.Certificate?.Trim();
                ICertificateProvider cp = null;
                if (!String.IsNullOrEmpty(certName))
                {
                    if (certProviders == null)
                        throw new Exception(Prefix + "No certificate providers supplied!");
                    if (certName == "*")
                    {
                        certName = pre;
                        var pi = certName.FastIndexOf("://");
                        if (pi >= 0)
                            certName = certName.Substring(pi + 3);
                        pi = certName.LastIndexOf(':');
                        if (pi >= 0)
                            certName = certName.Substring(0, pi);
                        if (!certProviders.TryGetValue(certName, out cp))
                        {
                            var ff = certProviders.FirstOrDefault();
                            cp = ff.Value;
                            if (cp == null)
                                throw new Exception(Prefix + "No certificate provider found, disable certificates or add a certificate provider!");
                            certName = ff.Key;
                        }
                    }
                    else
                    {
                        certProviders.TryGetValue(certName, out cp);
                        if (cp == null)
                            throw new Exception(Prefix + "The certificate provider named " + certName.ToQuoted() + " isn't found!");
                    }
                }
                pre = HttpServerPrefix.FixPrefix(pre);
                if (String.IsNullOrEmpty(pre))
                    continue;
                if (!seen.Add(pre))
                    continue;
                if ((cp == null) && pre.FastStartsWith("https://"))
                {
                    if (p.IgnoreBadPrefixes)
                    {
                        msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Can't listen on prefix \"{pre}\" without a certificate");
                        continue;
                    }
                    else
                    {
                        throw new Exception(Prefix + "Can't listen on prefix \"" + pre + "\" without a certificate");
                    }
                }
                var ex = ValidatePrefix(pre);
                if (ex != null)
                {
                    if (p.IgnoreBadPrefixes)
                    {
                        msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Can't listen on prefix \"{pre}\", exception: {ex.Message}");
                        continue;
                    }
                    else
                    {
                        throw new Exception(Prefix + "Can't listen on prefix \"" + pre + "\", exception: " + ex.Message, ex);
                    }
                }
                if (certName != null)
                    msg?.AddMessage(MessageLevels.Info, $"{Prefix}Listening on prefix \"{pre}\", using certificate {certName.ToQuoted()} [{cp}]");
                else
                    msg?.AddMessage(MessageLevels.Info, $"{Prefix}Listening on prefix \"{pre}\"");
                l.Prefixes.Add(pre);
                var pc = prefix.Clone();
                pc.Prefix = pre;
                prefixes.Add(pc);
                haveFirewall |= prefix.AddToFirewall;
                var uri = new Uri(pre.Replace("*", "localhost"));
                localPrefix = localPrefix ?? uri.ToString();
                if (ExternalRootUri == null)
                    ExternalRootUri = localPrefix;
                if (cp != null)
                {
                    var port = uri.Port;
                    certs.Add(Tuple.Create(port, cp, prefix));

                    /*                    if (certs.TryGetValue(port, out var e))
                                        {
                                            if (e.Item1 != cp)
                                                msg?.AddMessage(Prefix + "Prefix " + prefix.Prefix.ToQuoted() + " is assigned a different certificate provider than the previously seen prefix " + e.Item2.Prefix.ToQuoted() + ".\nThey are using the same port, this won't work on all platform, using the provider for the latter.", MessageLevels.Warning);
                                        }
                                        else
                                        {
                                            certs[port] = Tuple.Create(cp, prefix);
                                        }*/
                }
#pragma warning disable SYSLIB0014
                var sp = ServicePointManager.FindServicePoint(uri);
                sp.ConnectionLimit = 100000;
                sp.UseNagleAlgorithm = true;
                sp.Expect100Continue = true;
#pragma warning restore
            }
            LocalUri = localPrefix;


            //  Get and bind certificates
            if (certs.Count > 0)
            {
                msg?.AddMessage(Prefix + "Binding certificates to ports");
                using var t = msg?.Tab();
                {
                    foreach (var x in certs)
                    {
                        var port = x.Item1;
                        var provider = x.Item2;
                        var pre = x.Item3.Prefix;
                        provider.OnChanged += newCert => OnCertChanged(provider, pre);
                        System.Security.Cryptography.X509Certificates.X509Certificate2 cert;
                        try
                        {
                            cert = provider.GetCert().RunAsync();
                        }
                        catch (Exception ex)
                        {
                            if (!p.StartWithoutCert)
                                throw;
                            msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to get the certificate for prefix \"{pre}\", starting without it", ex);
                            cert = null;
                        }
                        if (cert == null || (!CertificateBinder.BindHttps(pre, cert, msg, Prefix).RunAsync()))
                        {
                            var retry = DateTime.UtcNow.AddMinutes(FirstCertRetryMinutes);
                            msg?.AddMessage(MessageLevels.Info, $"{Prefix}Will try to get new certificate at {retry.ToString("o")}");
                            Scheduler.AddTask(retry, () => SwitchCert(provider, pre), "Retry get cert");
                        }else
                        {
                            CurrentCertThumbPrint = cert.Thumbprint;
                        }
                    }
                }
            }
            SetPrefixes(prefixes, haveFirewall);
            Listener = l;
            SecondsToWait = Math.Max(1, p.SecondsToWait);
            HighTimerResolution = p.HighTimerResolution && OperatingSystem.IsWindows();
        }


        /// <summary>
        /// The number of seconds to wait for pending requests when shutting down (see <see cref="NetHttpServerParams.SecondsToWait"/>).
        /// </summary>
        public readonly int SecondsToWait;

        /// <summary>
        /// True if a 1 ms timer resolution is asked for while listening (see <see cref="NetHttpServerParams.HighTimerResolution"/>, Windows only)
        /// </summary>
        public readonly bool HighTimerResolution;

        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        static extern uint timeBeginPeriod(uint period);

        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        static extern uint timeEndPeriod(uint period);

        /// <summary>
        /// Ask for (or release) the 1 ms timer resolution; Windows counts the calls, so every begin is paired with one end
        /// </summary>
        void SetTimerResolution(bool high)
        {
            if (!HighTimerResolution)
                return;
            try
            {
                if (high)
                    timeBeginPeriod(1);
                else
                    timeEndPeriod(1);
            }
            catch
            {
            }
        }





        readonly HttpListener Listener;
        SemaphoreSlim IsListening;

        /// <summary>
        /// True if the server isn't listening (not started, or stopped).
        /// </summary>
        public bool IsStopped
        {
            get
            {
                lock (Listener)
                    return IsListening == null;
            }
        }

        /// <inheritdoc/>
        protected override Task<bool> OnNewCert(ICertificateProvider certProvider, String pre)
        {
            lock (Listener)
            {
                var cert = certProvider.GetCert().RunAsync();
                if (cert == null)
                    return TaskExt.FalseTask;
                var res = CertificateBinder.BindHttps(pre, cert, Msg, Prefix).RunAsync();
                CurrentCertThumbPrint = cert.Thumbprint;
                if (res && (!IsPaused))
                {
                    Stop();
                    Start();
                }
                return TaskExt.TrueTask;
            }
        }

        /// <summary>
        /// Start listening for requests.
        /// </summary>
        /// <returns>False if the server was already started.</returns>
        public bool Start()
        {
            lock (Listener)
            {
                if (IsListening != null)
                    return false;
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Starting");
                IsListening = new SemaphoreSlim(0, 1);
                Listener.Start();
                SetTimerResolution(true);
                IsPaused = false;
                Task.Run(() => Dispatcher().ConfigureAwait(false)).ConfigureAwait(false);
            }
            return true;
        }

        /// <summary>
        /// Stop listening for requests. Ongoing requests are asked to cancel and given about 3 seconds before the listener stops,
        /// then this waits until the request handlers completed, at most <see cref="SecondsToWait"/> seconds.
        /// </summary>
        /// <returns>False if the server wasn't started.</returns>
        public bool Stop()
        {
            lock (Listener)
            {
                var l = IsListening;
                if (l == null)
                    return false;
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Stopping");
                //  No new reuests accepeted
                IsPaused = true;
                //  Telling ongoing requests that they should stop ASAP
                InvokeCancel();
                //  Given pending request a change to complete (around 3 seconds at most)
                var end = Environment.TickCount64 + 3000;
                while ((Interlocked.Read(ref ReqCounter) != 0) && (Environment.TickCount64 < end))
                {
                    //  Sleep a bit if there are any ongoing requests (short: an open page always has one, that completes at once)
                    Thread.Sleep(1);
                }
                //  Stop listening
                Listener.Stop();
                l.Wait();
                IsListening = null;
                SetTimerResolution(false);
            }
            Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Stopped");
            return true;
        }


        /// <inheritdoc/>
        public override void Pause()
        {
            lock (Listener)
            {
                if (IsPaused)
                    return;
                if (IsListening == null)
                    return;
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Pausing");
                RunBeforePause();
                IsPaused = true;
                InvokeCancel();
                if (Interlocked.Read(ref ReqCounter) == 0)
                    Stop();
            }
        }

        /// <inheritdoc/>
        public override void Continue()
        {
            lock (Listener)
            {
                if (!IsPaused)
                    return;
                Start();
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Resuming");
                IsPaused = false;
                RunAfterContinue();
            }
        }


        long ReqCounter;


        readonly ExceptionTracker DispatchErrors = new ExceptionTracker();

        /// <summary>
        /// Remote requests refused because they reached a local only prefix (see <see cref="IsLocalOnlyPrefix"/>).
        /// </summary>
        readonly ExceptionTracker LocalOnlyRefused = new ExceptionTracker();

        /// <inheritdoc/>
        public override IEnumerable<Stats> GetStats()
        {
            foreach (var x in base.GetStats())
                yield return x;
            foreach (var x in DispatchErrors.GetStats(nameof(NetHttpServer), "DispatchEx."))
                yield return x;
            foreach (var x in LocalOnlyRefused.GetStats(nameof(NetHttpServer), "LocalOnlyRefused."))
                yield return x;
        }

        readonly System.Collections.Concurrent.ConcurrentDictionary<String, bool> LocalOnlyPrefixes = new(StringComparer.Ordinal);

        /// <summary>
        /// True if the prefix only listens on this machine: its host is "localhost" (or a sub domain of it) or a loopback address (ex: "http://localhost:8080/", "http://127.0.0.1:8080/", "http://[::1]:8080/").
        /// </summary>
        /// <param name="prefix">The prefix of the request</param>
        /// <returns>True if only local connections are allowed</returns>
        bool IsLocalOnlyPrefix(String prefix)
            => LocalOnlyPrefixes.GetOrAdd(prefix, static p =>
            {
                if (!Uri.TryCreate(p.Replace("*", "wildcard").Replace("+", "wildcard"), UriKind.Absolute, out var uri))
                    return false;
                var h = uri.Host.TrimStart('[').TrimEnd(']');
                if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase) || h.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
                    return true;
                return IPAddress.TryParse(h, out var a) && IPAddress.IsLoopback(a);
            });

        /// <summary>
        /// True if the address is a loopback address (incl. IPv4 loopback mapped to IPv6).
        /// </summary>
        static bool IsLoopback(IPAddress a)
        {
            if (a == null)
                return false;
            if (a.IsIPv4MappedToIPv6)
                a = a.MapToIPv4();
            return IPAddress.IsLoopback(a);
        }

        /// <summary>
        /// Listens for incoming request, tries to dispatch the request to a separate thread as quickly as possible.
        /// This is a long running task, maybe it should be moved to a separate thread.
        /// </summary>
        /// <returns></returns>
        async Task Dispatcher()
        {
            Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Started");
            var l = Listener;
            while (l.IsListening)
            {
                if (IsPaused)
                {
                    await Task.Delay(10).ConfigureAwait(false);
                    continue;
                }
                try
                {
                    var c = await l.GetContextAsync().ConfigureAwait(false);
                    Interlocked.Increment(ref ReqCounter);
                    //  On the thread pool (the execution context flows, as with Task.Run), one small work item instead of a closure, a delegate and a task per request.
                    //  HandleRequest is async: its exceptions stay in its task (never thrown on the pool thread).
                    ThreadPool.QueueUserWorkItem(StartHandleRequest, (this, c), false);
                    continue;
                }
                catch (Exception ex)
                {
                    DispatchErrors.OnException(ex);
                }
                await Task.Yield();
            }
            //  Wait for all pending requests handlers to complete
            var now = DateTime.UtcNow;
            var waitDuration = SecondsToWait;
            long pending = 0;
            for (; ; )
            {
                pending = Interlocked.Read(ref ReqCounter);
                if (pending == 0)
                    break;
                if ((DateTime.UtcNow - now).TotalSeconds >= waitDuration)
                {
                    Msg?.AddMessage(MessageLevels.Warning, $"{Prefix}{pending} request failed to complete within {waitDuration} seconds");
                    break;
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
            IsListening?.Release();
        }

        async Task WriteResponseString(HttpListenerResponse res, String text, String mime = HttpServerTools.TextMime)
        {
            var e = Encoding.UTF8;
            var data = e.GetBytes(text);
            var rheaders = res.Headers;
            rheaders[HttpResponseHeader.ContentType] = mime;
            await res.OutputStream.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
        }


        async Task HandlePaused(HttpListenerRequest req, HttpListenerResponse res)
        {
            res.StatusCode = 503;
            var text = await GetListenerText(req.Headers["Accept-Language"], true).ConfigureAwait(false);
            await WriteResponseString(res, text).ConfigureAwait(false);
        }

        async Task Handle404(HttpListenerRequest req, HttpListenerResponse res)
        {
            res.StatusCode = 404;
            var text = await GetListenerText(req.Headers["Accept-Language"], false).ConfigureAwait(false);
            await WriteResponseString(res, text).ConfigureAwait(false);
        }


        static readonly Action<(NetHttpServer Server, HttpListenerContext Context)> StartHandleRequest = static s => _ = s.Server.HandleRequest(s.Context);

        PerfTracker TrackHandleRequest;

        /// <summary>
        /// Handles a single incoming request
        /// </summary>
        /// <param name="c"></param>
        /// <returns></returns>
        async Task HandleRequest(HttpListenerContext c)
        {
            using var _ = (TrackHandleRequest ??= PerfMon.GetTracker(nameof(HandleRequest))).Track();     //  (a cached tracker: no name look up per request)
            String url = "";
            HttpListenerResponse res = null;
            try
            {
                res = c.Response;
                var req = c.Request;
                if (IsPaused)
                {
                    await HandlePaused(req, res).ConfigureAwait(false);
                    return;
                }
                var rawUrl = ListenerUrl.Get(req);     //  (the same text as req.Url.AbsoluteUri, without the Uri for the usual request)
                url = rawUrl;
                var host = GetHost(out var prefix, out var queryStart, out var didIndex, ref url);
                if (prefix == null)
                {
                    await Handle404(req, res).ConfigureAwait(false);
                    return;
                }
                //  http.sys accepts a request on any interface when its Host header names a local only prefix (ex: "Host: localhost"),
                //  so a local only prefix must also check that the connection really comes from this machine
                if (IsLocalOnlyPrefix(prefix) && !IsLoopback(req.RemoteEndPoint?.Address))
                {
                    LocalOnlyRefused.OnException(new Exception("Refused a remote request to a local only prefix"));
                    res.StatusCode = 400;
                    await WriteResponseString(res, "Bad Request - Invalid Hostname").ConfigureAwait(false);
                    return;
                }
                using var data = new NetHttpServerRequest(c, rawUrl, url, prefix, this, host, queryStart, didIndex);
                data.SetResHeader("Server", "");
                await Handle(data).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsClientGone(ex))
            {
                //  The client closed the connection: not a problem of the server (counted as ClientGone, a debug line)
                OnClientGone(ex, url);
            }
            catch (HttpListenerException ex)
            {
                ListenerExceptions.OnException(ex);
            }
            catch (Exception ex)
            {
                RequestExceptions.OnException(ex);
#if DEBUG
                    Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Request failed!", ex);
#endif//DEBUG
                try
                {
                    if (res != null)
                        res.StatusCode = 500;
                }
                catch
                {
                }
            }
            finally
            {
                try
                {
                    if (res != null)
                    {
                        res.OutputStream.Close();
                        //res.Headers["Server"] = "";
                        res.Close();
                    }
                }
                catch (Exception ex) when (IsClientGone(ex))
                {
                    OnClientGone(ex, url);
                }
                catch (Exception ex)
                {
                    RequestExceptions.OnException(ex);
#if DEBUG
                        Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Closing the response for \"{url}\" failed!", ex);
#endif//DEBUG
                }
                if (Interlocked.Decrement(ref ReqCounter) == 0)
                {
                    if (IsPaused)
                    {
                        lock (Listener)
                        {
                            if (IsPaused)
                            {
                                if (IsListening != null)
                                    Stop();
                            }
                        }
                    }
                }
            }
        }

        /// <inheritdoc/>
        protected override void OnDispose()
        {
            Stop();
            var msg = Msg;
            try
            {
                Listener.Close();
            }
            catch (Exception ex)
            {
                msg?.AddMessage(Prefix + "Failed to close listener", ex, MessageLevels.Warning);
            }
        }






    }



}
