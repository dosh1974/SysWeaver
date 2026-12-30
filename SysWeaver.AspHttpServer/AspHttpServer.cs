using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Security;


using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using System.Diagnostics.Metrics;
using SysWeaver.Translation;
using System.Collections.Concurrent;

namespace SysWeaver.Net
{


    //https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.server.kestrel.core.kestrelserver?view=aspnetcore-8.0

    /// <summary>
    /// An HTTP server based on Kestrel (ASP.NET Core), see <see cref="AspHttpServerParams"/> for the configuration.
    /// </summary>
    public class AspHttpServer : HttpServerBase, IDisposable, IHttpApplication<HttpContext>
    {
        sealed class Log : ILoggerProvider, ILogger
        {
            public Log(IMessageHost msg)
            {
                Msg = msg;
            }

            readonly IMessageHost Msg;

            public ILogger CreateLogger(string categoryName) => this;

            public void Dispose()
            {
            }

            public IDisposable BeginScope<TState>(TState state) => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            static readonly MessageLevels[] Levels =
            [
                MessageLevels.Debug, // LogLevel.Trace
                MessageLevels.Debug, // LogLevel.Debug
                MessageLevels.Info, // LogLevel.Information
                MessageLevels.Warning, // LogLevel.Warning
                MessageLevels.Error, // LogLevel.Error
                MessageLevels.Error, // LogLevel.Critical
                MessageLevels.All, // LogLevel.None
            ];

            void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                var msg = Msg;
                if (msg == null)
                    return;
                var t = "[Kestrel] " + formatter(state, exception);
                var l = Levels[(int)logLevel];
                if (exception != null)
                    msg.AddMessage(t, exception, l);
                else
                    msg.AddMessage(t, l);
            }
        }


        static Exception ValidatePrefix(out int port, out string scheme, out bool isLocalHost, out string ip, String p)
        {
            var th = "sys_weaver_temp_hostname";
            var t = p.Replace("*", th);
            var uri = new Uri(t);
            scheme = uri.Scheme;
            port = uri.Port;
            isLocalHost = false;
            ip = null;
            if (scheme != "http")
                if (scheme != "https")
                    return new Exception("Invalid uri scheme \"" + scheme + "\"");
            var ap = uri.AbsolutePath;
            if (ap != "/")
                return new Exception("Kestrel doesn't support a path in a prefix! Found \"" + ap + "\"");
            var h = uri.Host;
            if (h == th)
                return null;
            isLocalHost = uri.IsLoopback;
            if (isLocalHost)
                return null;
            IPAddress address;
            if (!IPAddress.TryParse(h, out address))
                return new Exception("Can't use a hostname! Found \"" + h + "\"");
            ip = h;
            switch (address.AddressFamily)
            {
                case System.Net.Sockets.AddressFamily.InterNetwork:
                case System.Net.Sockets.AddressFamily.InterNetworkV6:
                    return null;
            }
            return new Exception("Can't use a hostname! Found \"" + h + "\"");
        }


        /// <summary>
        /// Create a server (the server is not started until <see cref="Start"/> is called).
        /// Prefixes that can't be used are ignored (with a warning) if <see cref="AspHttpServerParams.IgnoreBadPrefixes"/> is set, else an exception is thrown.
        /// </summary>
        /// <param name="msg">Optional message host used for logging.</param>
        /// <param name="translator">The translator used to translate responses.</param>
        /// <param name="audit">The API audit service.</param>
        /// <param name="certProviders">The available certificate providers by name (required for prefixes that specify a certificate).</param>
        /// <param name="auth">The authentication manager.</param>
        /// <param name="firewallHandler">Handler used to add the prefixes to the firewall.</param>
        /// <param name="p">Optional parameters, null to use the defaults.</param>
        public AspHttpServer(IMessageHost msg, ITranslator translator, IApiAuditService audit, IReadOnlyDictionary<String, ICertificateProvider> certProviders, AuthManager auth, IFirewallHandler firewallHandler, AspHttpServerParams p = null)
            : base(msg, translator, audit, auth, firewallHandler, p, null)
        {
            p = p ?? new AspHttpServerParams();
            PerfMon.Enabled = p.PerMon;
            var listenOn = p.ListenOn;
            if ((listenOn == null) || (listenOn.Length <= 0) || (listenOn[0] == null))
                listenOn = [HttpServerPrefix.DefaultExternalHttps];
            var services = new ServiceCollection();
            //ServiceList = services;
            var duration = TimeSpan.FromMinutes(5);
            services.AddLogging(b =>
            {
                b.AddProvider(new Log(msg));
#if DEBUG
                b.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Information);
#else//DEBUG
                b.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Warning);
#endif//DEBUG
            });
            services.Configure<KestrelServerOptions>(options =>
            {
                options.ApplicationServices = Prov;
                options.AllowSynchronousIO = true;
                options.Limits.MaxConcurrentConnections = 5000;           // Default ~1k
                options.Limits.MaxConcurrentUpgradedConnections = 500;    // Keep lower
                options.Limits.MaxRequestBodySize = 104857600;            // 100 MB
                options.Limits.MinRequestBodyDataRate = new MinDataRate(
                    bytesPerSecond: 240,                                   // 240 bytes/sec minimum
                    gracePeriod: TimeSpan.FromSeconds(5));
                options.Limits.MinResponseDataRate = new MinDataRate(
                    bytesPerSecond: 240,
                    gracePeriod: TimeSpan.FromSeconds(5));


                options.ConfigureEndpointDefaults(def =>
                {
                    def.KestrelServerOptions.Limits.KeepAliveTimeout = duration;
                    def.KestrelServerOptions.Limits.RequestHeadersTimeout = duration;
                });
                options.ConfigureHttpsDefaults(def =>
                {
                    //def.SslProtocols = System.Security.Authentication.SslProtocols.Tls13;
                });

                //  This runs again on every (re)start: drop the subscriptions of the previous run (else they pile up on pause / continue)
                var before = BeforeCertChanged;
                while (before.TryPop(out var unsubscribe))
                    unsubscribe();
                //  One subscription per provider (a renewal restarts the whole server, once is enough)
                var subscribed = new HashSet<ICertificateProvider>();
                var prefixes = new List<HttpServerPrefix>();
                bool haveFirewall = false;
                var seen = new HashSet<string>();
                var certs = new Dictionary<int, Tuple<ICertificateProvider, HttpServerPrefix>>();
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
                    var ex = ValidatePrefix(out var port, out var scheme, out var isLocal, out var ip, pre);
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
                    X509Certificate2 cert = null;
                    if (scheme == "https")
                    {
                        if (cp == null)
                        {
                            if (p.IgnoreBadPrefixes)
                            {
                                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Can't listen on prefix \"{pre}\" without a certificate provider!");
                                continue;
                            }
                            throw new Exception(Prefix + "Can't listen on prefix \"" + pre + "\" without a certificate provider!");
                        }
                        try
                        {
                            cert = cp.GetCert().RunAsync();
                        }
                        catch (Exception ex2)
                        {
                            if (p.StartWithoutCert)
                            {
                                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Can't listen on prefix \"{pre}\" failed to read certificate (will retry): {ex2.Message}", ex2);
                                ScheduleFirstCertRetry(cp, pre);
                                continue;
                            }
                            throw new Exception(Prefix + "Can't listen on prefix \"" + pre + "\" failed to read certificate: " + ex2.Message, ex2);
                        }
                        //  Kestrel keeps using the certificate for every handshake, the provider disposes its own when a renewal is due
                        cert = OwnCopy(cert, pre);
                    }
                    msg?.AddMessage(MessageLevels.Info, $"{Prefix}Listening on prefix \"{pre}\"");
                    Action<ListenOptions> onOptions = opt =>
                    {
                        opt.Protocols = HttpProtocols.Http1;
                        if (cert != null)
                        {
                            opt.Protocols = HttpProtocols.Http1AndHttp2;
                            CurrentCertThumbPrint = cert.Thumbprint;
                            if (p.EnableHttp3)
                            {
                                opt.Protocols = HttpProtocols.Http1AndHttp2AndHttp3;
                                using (msg?.Tab())
                                    msg?.AddMessage(Prefix + "Enabled http3");
                            }
                            opt.UseHttps(cert);
                        }
                    };
                    if (isLocal)
                    {
                        localPrefix = localPrefix ?? String.Concat(scheme, "://localhost:", port, '/');
                        options.ListenLocalhost(port, onOptions);
                    }
                    else
                    {
                        if (ip != null)
                            options.Listen(IPAddress.Parse(ip), port, onOptions);
                        else
                        {
                            localPrefix = localPrefix ?? String.Concat(scheme, "://localhost:", port, '/');
                            options.ListenAnyIP(port, onOptions);
                        }
                    }
                    if (ExternalRootUri == null)
                        ExternalRootUri = localPrefix;
                    var pc = prefix.Clone();
                    pc.Prefix = pre;
                    prefixes.Add(pc);
                    haveFirewall |= prefix.AddToFirewall;
                    if ((cert != null) && subscribed.Add(cp))
                    {
                        //  Stays subscribed until the next (re)start: if the provider returns the same certificate (ex: a still valid cached one, when
                        //  a new one couldn't be ordered) there is no restart, and the provider raises OnChanged again when it's time to retry
                        void onChange(X509Certificate2 _) => OnCertChanged(cp, pre);
                        BeforeCertChanged.Push(() => cp.OnChanged -= onChange);
                        cp.OnChanged += onChange;
                    }
                }
                LocalUri = localPrefix;
                options.AddServerHeader = false;
                SetPrefixes(prefixes, haveFirewall);
            });
            services.AddSingleton<IHostEnvironment> (new MyEnv());
            var asm = typeof(Http3Limits).Assembly;
            var mt = Type.GetType("Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Infrastructure.KestrelMetrics, " + asm.FullName);
            services.AddSingleton(mt);
            var it = Type.GetType("Microsoft.AspNetCore.Server.Kestrel.Core.IHttpsConfigurationService, " + asm.FullName);
            var ot = Type.GetType("Microsoft.AspNetCore.Server.Kestrel.Core.HttpsConfigurationService, " + asm.FullName);
            services.AddSingleton(it, ot);
            services.AddSingleton<IMeterFactory, MyMeter>();
            services.AddSingleton<IServer, KestrelServer>();
            services.AddSingleton<IConnectionListenerFactory, SocketTransportFactory>();
            services.AddTransient<IHttpContextFactory, DefaultHttpContextFactory>();
            services.AddSingleton(this);
            ServiceList = services;

            SecondsToWait = Math.Max(1, p.SecondsToWait);
            FirewallHandler = firewallHandler;
        }

        readonly ServiceCollection ServiceList;

        IHttpContextFactory Factory;
        IServer Server;
        IServiceProvider Prov;


        sealed class MyMeter : IMeterFactory
        {
            public Meter Create(MeterOptions options)
            {
                return new Meter(options);
            }

            public void Dispose()
            {
            }
        }

        sealed class MyEnv : IHostEnvironment
        {
            public string ApplicationName
            {
                get => EnvInfo.AppName;
                set => throw new NotImplementedException();
            }

            public IFileProvider ContentRootFileProvider { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
            public string ContentRootPath { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
            public string EnvironmentName { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        }

        readonly Stack<Action> BeforeCertChanged = new Stack<Action>();

        /// <summary>
        /// The certificate copies used by the running Kestrel server, disposed when it's stopped.
        /// </summary>
        readonly List<X509Certificate2> OwnedCerts = new List<X509Certificate2>();

        /// <summary>
        /// Get an own copy of a certificate (the provider owns its certificate and may dispose it while Kestrel still uses it, breaking every new handshake).
        /// </summary>
        /// <param name="cert">The certificate of the provider.</param>
        /// <param name="pre">The prefix (for messages).</param>
        /// <returns>The copy, or the certificate itself if it can't be copied (the private key isn't exportable).</returns>
        X509Certificate2 OwnCopy(X509Certificate2 cert, String pre)
        {
            X509Certificate2 copy;
            try
            {
                copy = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null, CertificateTools.InMemoryKeyStorageFlags);
            }
            catch (Exception ex)
            {
                Msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Can't copy the certificate for prefix \"{pre}\", using the provider's (it must not be disposed while the server runs)", ex);
                return cert;
            }
            lock (OwnedCerts)
                OwnedCerts.Add(copy);
            return copy;
        }

        void DisposeOwnedCerts()
        {
            X509Certificate2[] certs;
            lock (OwnedCerts)
            {
                certs = OwnedCerts.ToArray();
                OwnedCerts.Clear();
            }
            foreach (var c in certs)
                c.Dispose();
        }

        readonly HashSet<String> PendingFirstCertRetries = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// A certificate couldn't be read when (re)starting, so the prefix was skipped: try again later (a successful retry restarts the server, which then listens on the prefix).
        /// </summary>
        void ScheduleFirstCertRetry(ICertificateProvider cp, String pre)
        {
            lock (PendingFirstCertRetries)
            {
                if (!PendingFirstCertRetries.Add(pre))
                    return;
            }
            var retry = DateTime.UtcNow.AddMinutes(FirstCertRetryMinutes);
            Msg?.AddMessage(MessageLevels.Info, $"{Prefix}Will try to get the certificate for prefix \"{pre}\" at {retry.ToString("o")}");
            Scheduler.AddTask(retry, () =>
            {
                lock (PendingFirstCertRetries)
                    PendingFirstCertRetries.Remove(pre);
                return SwitchCert(cp, pre);
            }, "Retry first cert " + pre.ToQuoted());
        }

            
        /// <summary>
        /// Part of <see cref="IHttpApplication{TContext}"/>, creates the http context for a request.
        /// </summary>
        /// <param name="contextFeatures">The features of the request.</param>
        /// <returns>A new context.</returns>
        /// <remarks>
        /// Kestrel keeps a context per connection (<see cref="Microsoft.AspNetCore.Hosting.Server.Abstractions.IHostContextContainer{TContext}"/>, as the ASP.NET Core hosting uses it):
        /// the context of the previous request of the connection is initialized again (no new DefaultHttpContext, request and response objects per request).
        /// The features are the connection's (Kestrel reuses them per connection anyway).
        /// </remarks>
        public HttpContext CreateContext(IFeatureCollection contextFeatures)
        {
            if (contextFeatures is Microsoft.AspNetCore.Hosting.Server.Abstractions.IHostContextContainer<HttpContext> container)
            {
                if (container.HostContext is DefaultHttpContext reused)
                {
                    reused.Initialize(contextFeatures);
                    return reused;
                }
                var c = Factory.Create(contextFeatures);
                if (c is DefaultHttpContext)
                    container.HostContext = c;
                return c;
            }
            return Factory.Create(contextFeatures);
        }

        /// <summary>
        /// Part of <see cref="IHttpApplication{TContext}"/>, disposes the http context of a request.
        /// </summary>
        /// <param name="context">The context to dispose.</param>
        /// <param name="exception">The exception that terminated the request (ignored).</param>
        public void DisposeContext(HttpContext context, Exception exception)
        {
            Factory.Dispose(context);
            //  The features are released (as DefaultHttpContextFactory does for the ASP.NET Core hosting), the context may be initialized again for the next request (see CreateContext)
            if (context is DefaultHttpContext d)
                d.Uninitialize();
        }


        readonly IFirewallHandler FirewallHandler;
        /// <summary>
        /// The number of seconds to wait for pending requests when shutting down (see <see cref="AspHttpServerParams.SecondsToWait"/>).
        /// Not used yet: <see cref="Stop"/> gives ongoing requests about 3 seconds.
        /// </summary>
        public readonly int SecondsToWait;


        volatile bool IsRunning;

        readonly Object Lock = new object();

        /// <summary>
        /// A completed task that returns a null string.
        /// </summary>
        public static readonly Task<String> NullStringTask = Task.FromResult<String>(null);

        /// <summary>
        /// Start the Kestrel server and listen for requests.
        /// </summary>
        /// <returns>False if the server was already started.</returns>
        public bool Start()
        {
            lock (Lock)
            {
                if (IsRunning)
                    return false;
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Starting");
                var serviceProvider = ServiceList.BuildServiceProvider();
                Prov = serviceProvider;
                try
                {
                    Factory = serviceProvider.GetRequiredService<IHttpContextFactory>();
                    //  Creating the server runs the Kestrel options configuration (gets the certificates)
                    Server = serviceProvider.GetRequiredService<IServer>() as KestrelServer;
                }
                catch
                {
                    Factory = null;
                    Prov = null;
                    serviceProvider.Dispose();
                    DisposeOwnedCerts();
                    throw;
                }
                TryStart().RunAsync();
                IsRunning = true;
                IsPaused = false;
            }
            return true;
        }



        /// <inheritdoc/>
        protected override Task<bool> OnNewCert(ICertificateProvider cert, String pre)
        {
            lock (Lock)
            {
                if (IsDisposed)
                    return TaskExt.FalseTask;
                var c = BeforeCertChanged;
                while (c.TryPop(out var cc))
                    cc();
                bool isPaused = IsPaused;
                Stop();
                if (!isPaused)
                    Start();
                return TaskExt.TrueTask;
            }
        }

        async Task TryStart()
        {
            try
            {
                await Server.StartAsync(this, default).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Msg?.AddMessage(Prefix + "Failed to start Kestrel server", ex, MessageLevels.Warning);
            }
        }

        async Task TryStop()
        {
            try
            {
                await Server.StopAsync(default).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Msg?.AddMessage(Prefix + "Failed to stop Kestrel server", ex, MessageLevels.Warning);
            }
        }


        /// <summary>
        /// Stop listening for requests. Ongoing requests are asked to cancel and given about 3 seconds to complete.
        /// </summary>
        /// <returns>False if the server wasn't started.</returns>
        public bool Stop()
        {
            lock (Lock)
            {
                if (!IsRunning)
                    return false;
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Stopping");
                //  No new requests accepeted
                IsPaused = true;
                //  Telling ongoing requests that they should stop ASAP
                InvokeCancel();
                //  Give pending request a change to complete (around 3 seconds at most)
                var end = Environment.TickCount64 + 3000;
                while ((ReqCounter.Value != 0) && (Environment.TickCount64 < end))
                {
                    //  Sleep a bit if there are any ongoing requests (short: an open page always has one, that completes at once)
                    Thread.Sleep(1);
                }
                //  Stop listening
                TryStop().RunAsync();
                Server = null;
                Factory = null;
                (Interlocked.Exchange(ref Prov, null) as IDisposable)?.Dispose();
                DisposeOwnedCerts();
                IsRunning = false;
            }
            Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Stopped");
            return true;
        }


        /// <inheritdoc/>
        public override void Pause()
        {
            lock (Lock)
            {
                if (IsPaused)
                    return;
                if (!IsRunning)
                    return;
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Pausing");
                RunBeforePause();
                Stop();
            }
        }

        /// <inheritdoc/>
        public override void Continue()
        {
            lock (Lock)
            {
                if (!IsPaused)
                    return;
                Start();
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Resuming");
                IsPaused = false;
                RunAfterContinue();
            }
        }

        /// <summary>
        /// An empty list of end points.
        /// </summary>
        public static readonly IReadOnlyList<IHttpServerEndPoint> NoEndPoints = new List<IHttpServerEndPoint>();

        Task WriteResponseString(HttpResponse res, String text, String mime = HttpServerTools.TextMime)
        {
            res.Headers["Content-Type"] = mime;
            return res.WriteAsync(text);
        }

        readonly StripedCounter ReqCounter = new StripedCounter();     //  (every request changes it: per processor cells)

        async Task HandlePause(HttpRequest req, HttpResponse res)
        {
            res.StatusCode = 503;
            var text = await GetListenerText(req.Headers["Accept-Language"], true).ConfigureAwait(false);
            await WriteResponseString(res, text).ConfigureAwait(false);
        }

        async Task HandleInvalidPrefix(HttpRequest req, HttpResponse res)
        {
            res.StatusCode = 404;
            var text = await GetListenerText(req.Headers["Accept-Language"], false).ConfigureAwait(false);
            await WriteResponseString(res, text).ConfigureAwait(false);
        }

        /// <summary>
        /// Same result as req.GetDisplayUrl() but with a single allocation (GetDisplayUrl uses a StringBuilder)
        /// </summary>
        /// <param name="req">The request</param>
        /// <param name="pathBase">The path base to use (decoded <see cref="HttpRequest.PathBase"/> value, or the escaped <see cref="PathString.ToUriComponent"/>)</param>
        /// <param name="path">The path to use (decoded <see cref="HttpRequest.Path"/> value, or the escaped <see cref="PathString.ToUriComponent"/>)</param>
        static String GetDisplayUrl(HttpRequest req, String pathBase, String path)
        {
            var scheme = req.Scheme ?? String.Empty;
            var host = req.Host.Value ?? String.Empty;
            var query = req.QueryString.Value ?? String.Empty;
            var len = scheme.Length + 3 + host.Length + pathBase.Length + path.Length + query.Length;
            return String.Create(len, (scheme, host, pathBase, path, query), static (span, s) =>
            {
                s.scheme.CopyTo(span);
                var p = s.scheme.Length;
                "://".CopyTo(span.Slice(p));
                p += 3;
                s.host.CopyTo(span.Slice(p));
                p += s.host.Length;
                s.pathBase.CopyTo(span.Slice(p));
                p += s.pathBase.Length;
                s.path.CopyTo(span.Slice(p));
                p += s.path.Length;
                s.query.CopyTo(span.Slice(p));
            });
        }

        /// <summary>
        /// The display urls (scheme://host/path?query) of the requests: most requests are for a limited set of urls, so that the same url doesn't allocate a new string for every request.
        /// Bounded (4096 urls of at most 256 chars, the urls are controlled by the clients), a url is cached the second time it's seen.
        /// </summary>
        static readonly SpanStringCacheTable DisplayUrlCache = new SpanStringCacheTable(4096, MaxStackUrl);

        /// <summary>
        /// Urls up to this length are built on the stack
        /// </summary>
        const int MaxStackUrl = 256;

        /// <summary>
        /// The longer display urls (257 to 4096 chars, ex: GET api calls with a json value in the query string): fewer slots, so the memory stays bounded (at most 2 MB).
        /// A url is cached the second time it's seen.
        /// </summary>
        static readonly SpanStringCacheTable LongDisplayUrlCache = new SpanStringCacheTable(256, 4096);

        /// <summary>
        /// The same text as <see cref="GetDisplayUrl(HttpRequest, string, string)"/> with an empty path base, from the cache if the url was seen before
        /// </summary>
        static String GetDisplayUrl(HttpRequest req, ReadOnlySpan<Char> path)
        {
            var scheme = req.Scheme ?? String.Empty;
            var host = req.Host.Value ?? String.Empty;
            var query = req.QueryString.Value ?? String.Empty;
            var len = scheme.Length + 3 + host.Length + path.Length + query.Length;
            if (len > DisplayUrlCache.MaxLength)
            {
                //  A long url (a new string above LongDisplayUrlCache.MaxLength)
                var rented = ArrayPool<Char>.Shared.Rent(len);
                try
                {
                    WriteDisplayUrl(rented, scheme, host, path, query);
                    return LongDisplayUrlCache.Get(rented.AsSpan(0, len));
                }
                finally
                {
                    ArrayPool<Char>.Shared.Return(rented);
                }
            }
            Span<Char> b = stackalloc Char[MaxStackUrl];
            WriteDisplayUrl(b, scheme, host, path, query);
            return DisplayUrlCache.Get(b.Slice(0, len));
        }

        static void WriteDisplayUrl(Span<Char> span, String scheme, String host, ReadOnlySpan<Char> path, String query)
        {
            scheme.CopyTo(span);
            var p = scheme.Length;
            "://".CopyTo(span.Slice(p));
            p += 3;
            host.CopyTo(span.Slice(p));
            p += host.Length;
            path.CopyTo(span.Slice(p));
            p += path.Length;
            query.CopyTo(span.Slice(p));
        }

        PerfTracker TrackProcessRequest;

        /// <summary>
        /// Handles a single incoming request
        /// </summary>
        /// <param name="c"></param>
        /// <returns></returns>
        public async Task ProcessRequestAsync(HttpContext c)
        {
            using var _ = (TrackProcessRequest ??= PerfMon.GetTracker(nameof(ProcessRequestAsync))).Track();     //  (a cached tracker: no name look up per request)
            ReqCounter.Increment();
            try
            {
                var res = c.Response;
                var req = c.Request;
                if (IsPaused)
                {
                    await HandlePause(req, res).ConfigureAwait(false);
                    return;
                }
                //  Kestrel decodes the path (except "%2F"), and GetHost decodes the url: the path is taken from the raw request target (dot segments removed,
                //  escapes kept), so it's decoded exactly once (same as NetHttpServer). Else "%256E" would be "n" after the second decoding: a proxy or
                //  firewall in front would see another url than the handlers.
                //  The raw url keeps the escapes, so that encoded '?', '#', '%', space etc stay encoded.
                String url;
                String rawUrl;
                var rawTarget = c.Features.Get<IHttpRequestFeature>()?.RawTarget;
                if (HttpServerTools.TryGetRawPathSpan(rawTarget, out var rawPathSpan))
                {
                    //  The usual path (no dot segments): no path string, and a url that was seen before is a cached string
                    url = GetDisplayUrl(req, rawPathSpan);
                    rawUrl = url;
                }
                else if (HttpServerTools.TryGetRawPath(rawTarget, out var rawPath))
                {
                    url = GetDisplayUrl(req, String.Empty, rawPath);
                    rawUrl = url;
                }
                else
                {
                    var pathBase = req.PathBase.Value ?? String.Empty;
                    var path = req.Path.Value ?? String.Empty;
                    url = GetDisplayUrl(req, pathBase, path);
                    var escPathBase = req.PathBase.ToUriComponent();
                    var escPath = req.Path.ToUriComponent();
                    rawUrl = (String.Equals(escPathBase, pathBase, StringComparison.Ordinal) && String.Equals(escPath, path, StringComparison.Ordinal))
                        ? url
                        : GetDisplayUrl(req, escPathBase, escPath);
                }
                var host = GetHost(out var prefix, out var queryStart, out var didIndex, ref url);
                if (prefix == null)
                {
                    await HandleInvalidPrefix(req, res).ConfigureAwait(false);
                    return;
                }
                //  The raw url (undecoded query string) is used for parsing the query parameters, so that escaped '&', '=', '+', '#' and '%' are only decoded once (same as NetHttpServer)
                using var data = new AspHttpServerRequest(c, rawUrl, url, prefix, this, host, queryStart, didIndex);
                await Handle(data).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsClientGone(ex))
            {
                //  The client closed the connection: not a problem of the server (counted as ClientGone, a debug line)
                OnClientGone(ex, c.Request?.Path.Value);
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
                    c.Response.StatusCode = 500;
                }
                catch
                {
                }
            }
            finally
            {
                ReqCounter.Decrement();
            }
        }

        /// <inheritdoc/>
        protected override void OnDispose()
        {
            lock (Lock)
            {
                IsDisposed = true;
                var c = BeforeCertChanged;
                while (c.TryPop(out var cc))
                    cc();
            }
            Stop();
        }

        /// <summary>
        /// Set when disposed: certificate changes (and scheduled certificate retries) must not restart the server.
        /// </summary>
        volatile bool IsDisposed;


    }

}


