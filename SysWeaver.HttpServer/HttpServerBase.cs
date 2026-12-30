using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using SysWeaver.Auth;
using SysWeaver.Compression;
using SysWeaver.Data;
using SysWeaver.IsoData;
using SysWeaver.MicroService;
using SysWeaver.Security;
using SysWeaver.Translation;

[assembly: SysWeaver.ResourceOrder(-100)]

namespace SysWeaver.Net
{

    /// <summary>
    /// The listener independent http server: request pipeline, module routing, sessions, authentication, redirects, caching, compression,
    /// text templates, transformers, translation and push messages.
    /// Concrete servers (HttpListener or Kestrel based) adapt their requests to <see cref="HttpServerRequest"/> and call <see cref="Handle"/>.
    /// </summary>
    /// <remarks>
    /// Request pipeline (see <see cref="Handle"/>): server rate limit, raw modules, session (cookie), session rate limit, forced end points
    /// ("logout", "auth/redirect", "auth/logout_user", "auth/external", "serverTime"), folder redirects, module handlers (prefix modules first, then the other modules in order),
    /// optional end points (generated favicons, logo, "login" etc), handler rate limits, auth, 304 handling, request cache, templates, transformers,
    /// compression and range handling.
    /// Thread safe, all members may be used concurrently.
    /// </remarks>
    [WebMenuEmbedded(null, "Welcome", "Welcome", "app/Welcome.html", "Show the welcome page", "IconHome", -100, null, true)]
    [WebMenuEmbedded(null, "Home", "Home", "app/Home.html", "Show the home page", "IconHome", -100, "")]
    [WebMenuPath("Theme", "Theme", "Theme", "Color themes", "IconTheme")]
    //  The main menu folders (see _docs/Web.md "Main menu structure"); the user pages of an application are root items (order below 200).
    //  A folder is only shown when the user may see at least one item in it.
    [WebMenuPath(null, MenuMonitoring, "Monitoring", "Logs, performance, statistics and other run time information", "icons/chart.svg", 200)]
    [WebMenuPath(null, MenuOperations, "Operations", "Sessions, caches, folder sync, reverse proxy and other operational tools", "icons/settings.svg", 300)]
    [WebMenuPath(null, MenuAdministration, "Administration", "Users, API keys and passwords", "icons/protect.svg", 400)]
    [WebMenuPath(null, MenuData, "Data", "Reference data: countries, currencies, languages, MIME types, exchange rates, AI models, compression formats, serializers etc", "icons/book.svg", 1000)]
    [WebMenuPath(null, MenuDevelopment, "Development", "Tools for the developers of the service: explore end points, APIs, icons, demos and tests", "icons/ext/compile.svg", 900)]
    [WebMenuPath(null, "Debug/Http Server", "Web server", "Web server internals (the folder of MenuPath, kept for other services)", "icons/server.svg", 100)]
    [WebMenuPath(null, "Debug/Data", "Static data", "Misc static data (legacy folder, kept for other services)", "icons/book.svg", 110)]
    [WebMenuJs("Theme", "Theme/Auto", "(Automatic)", "if(resetTheme());false", "Automatically select (from browser / OS settings)", "IconThemeAuto", 0)]
    [WebMenuJs("Theme", "Theme/Light", "Light", "if(setTheme('light'));false", "Use the bright mode color scheme", "IconThemeLight", 1)]
    [WebMenuJs("Theme", "Theme/Dark", "Dark", "if(setTheme('dark'));false", "Use the dark mode color scheme", "IconThemeDark", 2)]
    [WebMenuJs("Theme", "Theme/Application", "Application", "if(setTheme('application'));false", "Use the colors of this application (unique per application, tells many open applications apart)", "IconLogo", 3)]
    [WebMenuJs("Theme", "Theme/Pro", "Pro", "if(setTheme('pro'));false", "Use a compact, mid dark theme with smaller text, for desktop work", "IconThemePro", 4)]
    [WebMenuJs("Theme", "Theme/Hacker", "Hacker", "if(setTheme('hacker'));false", "Use a retro terminal theme, easy on the eyes in a very dark room", "IconThemeHacker", 10, "Debug")]
    public abstract partial class HttpServerBase : IPerfMonitored, IHaveStats, IServicePausable, IDisposable
    {

        /// <summary>
        /// The prefix used for the messages that the server adds to the message host.
        /// </summary>
        protected const String Prefix = "[HttpServer] ";

        /// <summary>
        /// A prefix that can be used to reach the server from this computer (set by the implementation when it starts listening), ex: "http://localhost:8080/".
        /// </summary>
        public String LocalUri { get; protected set; }


        /// <summary>
        /// The external root uri, used for building absolute links outside of a request (ex: in emails).
        /// Initialized from <see cref="HttpServerBaseParams.ExternalRootUri"/> (or the local prefix by the implementation).
        /// </summary>
        /// <remarks>If no value is set, the prefix of the first request that is handled is used
        /// (with a wildcard listener prefix that prefix contains the client supplied Host header).</remarks>
        public String ExternalRootUri { get; protected set; }

        /// <summary>
        /// True once <see cref="ExternalRootUri"/> has been set from a request prefix (the first handled request sets it if no value was set).
        /// </summary>
        protected bool ExternalRootUriFromRequest;

        readonly StripedCounter CacheHit = new StripedCounter();       //  (every cached request changes these: per processor cells)
        readonly StripedCounter CacheTotal = new StripedCounter();

        /// <inheritdoc/>
        public override string ToString() => BaseParams.ToString();

        /// <summary>
        /// The translator used for automatic translations, null if <see cref="HttpServerBaseParams.AutoTranslate"/> is false or no translator was supplied.
        /// </summary>
        public readonly ITranslator Translator;

        /// <summary>
        /// Create the server base.
        /// </summary>
        /// <param name="msg">Optional message handler</param>
        /// <param name="translator">Optional translator (only used if <see cref="HttpServerBaseParams.AutoTranslate"/> is true)</param>
        /// <param name="audit">Optional API audit service (used for the "auth/redirect" end point)</param>
        /// <param name="auth">Optional auth manager, without it end points requiring auth are inaccessible</param>
        /// <param name="firewallHandler">Optional firewall handler, used for prefixes that should be added to the firewall</param>
        /// <param name="p">The parameters, null for defaults</param>
        /// <param name="listenerExceptionType">The exception type that the listener throws for connection problems (counted as listener exceptions instead of handler errors), may be null</param>
        /// <remarks>May block for up to 60 seconds waiting for a LAN ip if the machine has no IPv4 address at all (no wait if it only has public IPv4 addresses).</remarks>
        /// <exception cref="Exception">Thrown if the allowed languages are invalid or contain duplicates, or the rate limit parameters are invalid</exception>
        protected HttpServerBase(IMessageHost msg, ITranslator translator, IApiAuditService audit, AuthManager auth, IFirewallHandler firewallHandler, HttpServerBaseParams p, Type listenerExceptionType)
        {
            p = p ?? new HttpServerBaseParams();
            var pm = PerfMon;
            HandleTrackers = new PerfTrackers(pm, nameof(Handle) + ".");
            HandleRawTrackers = new PerfTrackers(pm, nameof(HandleRaw) + ".");
            TrackGetHandler = pm.GetTracker(nameof(GetHandler));
            TrackHandleRaw = pm.GetTracker(nameof(HandleRaw));
            TrackHandleAuth = pm.GetTracker(nameof(HandleAuth));
            TrackSendCached = pm.GetTracker(nameof(HttpCacheEntry.SendCached));
            TrackDecompress = pm.GetTracker(nameof(Decompress));
            TrackCompress = pm.GetTracker(nameof(Compress));
            TrackGetSession = pm.GetTracker(nameof(GetSession));
            TrackApplyTemplate = pm.GetTracker(nameof(ApplyTemplate));
            TrackGetTranslationVars = pm.GetTracker(nameof(GetTranslationVars));
            TranslationVarsTrackers = new PerfTrackers(pm, nameof(GetTranslationVars) + ".");
            Msg = msg;
            Auth = auth;
            BaseParams = p;
            MinCompressSize = Math.Max(0, p.MinCompressSize);
            Translator = p.AutoTranslate ? translator : null;
            FirewallHandler = firewallHandler;
            ExternalRootUri = p.ExternalRootUri;
            TrustedProxyNets = ParseTrustedProxies(p.TrustedProxies);
            var probeTrap = p.ProbeTrap;
            if (probeTrap != null)
                ProbeTrap = new ProbeTrapState(this, probeTrap);
            var envVars =new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in EnvInfo.TextVarsCaseInsensitive)
                envVars[String.Join(k.Key, '[', ']')] = k.Value;
            Audit = audit;
            var s = p.SessionCookieName;
            SessionCookieName = (s == null ? null : TextTemplate.SearchAndReplace(String.IsNullOrEmpty(s) ? "SysWeaver.Session.[AppName]" : s, envVars, true, true)).EncodeNonAsciiCharacters();

            s = p.DeviceIdCookieName;
            DeviceIdCookieName = s == null ? null : TextTemplate.SearchAndReplace(String.IsNullOrEmpty(s) ? "SysWeaver.DeviceId" : s, envVars);
            DeviceIdCookieNameEquals = DeviceIdCookieName + "=";


            var mx = Math.Max(1, p.SessionExtendLifetime);
            SessionExtendLifetime = TimeSpan.TicksPerMinute * mx;
            SessionCookieLifetime = TimeSpan.TicksPerMinute * Math.Max(mx * 10 + 30, p.SessionCookieLifetime);
            MaxSignInTicks = p.MaxSignInHours > 0 ? TimeSpan.TicksPerHour * p.MaxSignInHours : 0;
            ConfirmSeconds = Math.Max(0, p.ConfirmSeconds);
            var pkr = p.PassKeyRoles?.Select(x => x?.Trim().ToLowerInvariant()).Where(x => !String.IsNullOrEmpty(x)).ToHashSet(StringComparer.Ordinal);
            PassKeyRoles = (pkr?.Count ?? 0) > 0 ? pkr.Freeze() : null;



            AuthRedirect = p.AuthRedirect;
            AllowAuthorizationAuth = p.AllowAuthorizationAuth;
            CsrfProtection = p.CsrfProtection;
            LogoutRedirect = p.LogoutRedirect;
            ListenerExceptionType = listenerExceptionType;
            FirstCertRetryMinutes = Math.Max(1, p.FirstCertRetryMinutes);
            CertRetryMinutes = Math.Max(1, p.CertRetryMinutes);

            Stack<String> remove = p.RemoveFirewallOnExit ? new Stack<string>() : null;
            FirewallRules = remove;

            //  Variables

            Dictionary<String, String> vars = new Dictionary<string, string>(StringComparer.Ordinal);
            var v = p.Variables;
            if (v != null)
            {
                foreach (var x in v)
                {
                    if (x == null)
                        continue;
                    var t = x.Trim();
                    var i = t.IndexOf('=');
                    if (i < 0)
                    {
                        msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Expected a \"Key=Value\" string, found \"{x}\", ignoring!");
                        continue;
                    }
                    var key = t.Substring(0, i).TrimEnd();
                    if (key.Length <= 0)
                    {
                        msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Expected a \"Key=Value\" string, found \"{x}\", ignoring!");
                        continue;
                    }
                    var value = t.Substring(i + 1).TrimStart();
                    vars[key] = value;
                }
            }
            var cols = HashColors.AppColors;
            vars["Color.Background"] = cols.Background;
            vars["Color.Color"] = cols.Acc1;
            vars["Color.Acc1"] = cols.Acc3;
            vars["Color.Acc2"] = cols.Acc4;
            //  Web client options (published in the templated app/manifest.json), see HttpServerBaseParams.OptimizedSend
            vars["Client.OptimizedSend"] = p.OptimizedSend ? "true" : "false";
            //  The start pages of the shell (meta tags of index.html), see HttpServerBaseParams.StartPage / AnonymousStartPage
            vars["Client.StartPage"] = LocalStartPage(msg, nameof(p.StartPage), p.StartPage);
            vars["Client.AnonymousStartPage"] = LocalStartPage(msg, nameof(p.AnonymousStartPage), p.AnonymousStartPage);
            TempVars = vars.Freeze();

            var varGroups = TempVarGroups;
            foreach (var x in StaticVars.Inst.TemplateVariableGroups)
                varGroups[x.Key] = x.Value;
            //  Forced end-points
            //  (an end point may declare rate limits, applied before its handler is called: per client address first, then shared)
            var feps = new Dictionary<string, HttpInternalEndPoint<Func<HttpServerRequest, HttpSession, ValueTask>>>(StringComparer.Ordinal);
            feps["logout"] = new(HandleLogout);
            feps["auth/redirect"] = new(HandleAuthRedirect, HttpEndPointRateLimits.Create(p.AuthRedirectLimits, p.AuthRedirectIpLimits));
            feps["auth/logout_user"] = new(HandleLogoutUser);
            //  (the callback of external logins, the same limits as the other one time token sign in)
            feps[ExternalLoginCallbackPath] = new(HandleExternalLogin, HttpEndPointRateLimits.Create(p.AuthRedirectLimits, p.AuthRedirectIpLimits));
            feps["serverTime"] = new(HandleServerTime);
            feps[ScriptPolicyReportUrl] = new(HandleScriptPolicyReport);



            var oeps = new Dictionary<string, HttpInternalEndPoint<Func<HttpServerRequest, HttpSession, ValueTask<IHttpRequestHandler>>>>(StringComparer.Ordinal);

            oeps["basic_auth"] = new(HandleBasicAuth);
            oeps["login"] = new(HandleLogin);
            oeps["icon.svg"] = new(HandleFaviconSvg);

            oeps["icon_debug.svg"] = new(HandleFaviconDebugSvg);
            oeps["favicon.ico"] = new(HandleFaviconIco);
            oeps["apple-touch-icon.png"] = new(HandleFaviconPng180);
            oeps["icon-180.png"] = new(HandleFaviconPng180);
            oeps["icon-192.png"] = new(HandleFaviconPng192);
            oeps["icon-512.png"] = new(HandleFaviconPng512);

            oeps["logo.svg"] = new(HandleLogoSvg);
            oeps["logo_debug.svg"] = new(HandleLogoDebugSvg);
            oeps["logo.png"] = new(HandleLogoPng1024);

            oeps["banner.svg"] = new(HandleBannerSvg);
            oeps["banner_debug.svg"] = new(HandleBannerDebugSvg);
            oeps["banner.png"] = new(HandleBannerPng1260);


            oeps["app/app.css"] = new(HandleEmpty);
            oeps["app/app.js"] = new(HandleEmpty);


            ForcedEndPoints = feps.Freeze();
            OptionalEndPoints = oeps.Freeze();

            //  Templates


            AddTemplateMatch("index.html");
            AddTemplateMatch("debug.html");
            AddTemplateMatch("app/manifest.json");
            AddTemplateMatch("app/Home.html");
            AddTemplateMatch("common/theme.css");
            var temp = p.Templates;
            if (temp != null)
            {
                foreach (var t in temp)
                {
                    if (!String.IsNullOrEmpty(t))
                        AddTemplateMatch(t);
                }
            }
            var al = ValidateLanguageList(p.AllowedLanguages);
            if (al != null)
            {
                TargetLanguages = al;
                TargetLanguagesSet = ReadOnlyData.Set(al);
            }

            var l = p.ServerLimits;
            if (l != null)
            {
                l.Validate();
                ServerLimits = new HttpRateLimiter(l);
            }
            l = p.SessionLimits;
            if (l != null)
            {
                l.Validate();
                SessionLimits = l;
            }
            var idp = p.IntrusionDetection ?? new IntrusionDetectionParams();
            if (idp.Enabled)
            {
                Intrusions = new IntrusionDetection(idp);
                Intrusions.Detected += OnIntrusionDetected;
            }
            AlwaysSecureCookies = p.SecureCookies;
            if (p.CorsCookies)
            {
                CookieOptions = "/;HttpOnly;SameSite=None;Secure";
                CookieOptionsSecure = CookieOptions;
            }
            else
            {
                var sameSite = p.CookieSameSite?.Trim();
                if (String.Equals(sameSite, "Strict", StringComparison.OrdinalIgnoreCase))
                    CookieOptions = "/;HttpOnly;SameSite=Strict";
                else if (String.Equals(sameSite, "Lax", StringComparison.OrdinalIgnoreCase))
                    CookieOptions = "/;HttpOnly;SameSite=Lax";
                else
                {
                    if (!String.IsNullOrEmpty(sameSite))
                        msg?.AddMessage(MessageLevels.Warning, $"{Prefix}CookieSameSite must be \"Lax\", \"Strict\" or empty, found \"{sameSite}\", no SameSite attribute is used!");
                    CookieOptions = "/;HttpOnly";
                }
                CookieOptionsSecure = CookieOptions + ";Secure";
            }
            var frameAnc = p.FrameAncestors?.Trim();
            if (!String.IsNullOrEmpty(frameAnc) && (frameAnc != "*"))
            {
                FrameAncestorsCsp = "frame-ancestors " + frameAnc;
                //  X-Frame-Options (old browsers) can only express "same origin" or "nowhere"
                if (frameAnc == "'self'")
                    FrameOptions = "SAMEORIGIN";
                else if (frameAnc == "'none'")
                    FrameOptions = "DENY";
            }
            //  The other security headers of every response
            var sh = new List<KeyValuePair<String, String>>();
            if (p.NoSniff)
                sh.Add(new("X-Content-Type-Options", "nosniff"));
            if (!String.IsNullOrWhiteSpace(p.ReferrerPolicy))
                sh.Add(new("Referrer-Policy", p.ReferrerPolicy.Trim()));
            if (!String.IsNullOrWhiteSpace(p.CrossOriginOpenerPolicy))
                sh.Add(new("Cross-Origin-Opener-Policy", p.CrossOriginOpenerPolicy.Trim()));
            if (!String.IsNullOrWhiteSpace(p.PermissionsPolicy))
                sh.Add(new("Permissions-Policy", p.PermissionsPolicy.Trim()));
            SecurityHeaders = sh.ToArray();
            Hsts = String.IsNullOrWhiteSpace(p.StrictTransportSecurity) ? null : p.StrictTransportSecurity.Trim();
            ScriptPolicy = BuildScriptPolicy(p.ScriptPolicy, p.ScriptSources);
            ScriptPolicyEnforced = p.ScriptPolicyEnforced;
            PruneTask = new PeriodicTask(Prune, 3000);
            Jobs.OnChanged += OnJobChanged;

            var ip = NetworkTools.GetAnyLanIP();
            //  Only wait if the network doesn't seem to be up yet, a host that only have public IPv4 addresses (no private LAN ip) shouldn't be delayed
            if ((ip == null) && !NetworkTools.GetLocalIps().Any(x => x.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
            {
                const int timeOut = 60;
                msg?.AddMessage(MessageLevels.Info, $"{Prefix}Waiting up to {timeOut} seconds for a valid LAN ip");
                ip = NetworkTools.WaitForLanIp(timeOut);
                if (ip == null)
                    msg?.AddMessage(Prefix + "No LAN ip found!", MessageLevels.Warning);
            }
        }

        /// <summary>
        /// Validate (and normalize in place) a list of language codes.
        /// </summary>
        /// <param name="languages">The language codes, modified in place</param>
        /// <returns>The normalized array, null if <paramref name="languages"/> is null or empty</returns>
        /// <exception cref="Exception">Thrown if a language is invalid or occurs more than once</exception>
        public static String[] ValidateLanguageList(String[] languages)
        {
            if (languages == null)
                return languages;
            var l = languages.Length;
            if (l <= 0)
                return null;
            var seen = new HashSet<String>(l, StringComparer.Ordinal);
            for (int i = 0; i < l; ++ i)
            {
                var lang = languages[i]?.Trim();
                lang = IsoLanguage.Validate(lang, true);
                if (!seen.Add(lang))
                    throw new Exception("Language \"" + lang + "\" @ " + i + " has already been added!");
                languages[i] = lang;
            }
            return languages;
        }

        readonly HttpRateLimiterParams SessionLimits;
        readonly HttpRateLimiter ServerLimits;

        #region Intrusion detection

        /// <summary>
        /// The intrusion detection, null if disabled (<see cref="HttpServerBaseParams.IntrusionDetection"/>)
        /// </summary>
        public readonly IntrusionDetection Intrusions;

        /// <summary>
        /// The number of intrusion reports
        /// </summary>
        long IntrusionReportCount;

        /// <summary>
        /// Called when an intrusion attempt is detected (after it was audited, logged and counted as a problem)
        /// </summary>
        public event Action<IntrusionInfo, HttpServerRequest> OnIntrusion;

        /// <summary>
        /// The pseudo API of intrusion audit entries
        /// </summary>
        static readonly HttpApiAudit IntrusionAudit = new HttpApiAudit("intrusion", "intrusion");

        /// <summary>
        /// An intrusion attempt: counted on the problem of the address (one problem per address, with actions), audited, and logged the first time
        /// for the address (a long scan is reported every window, the later reports are counted in the problems, not logged)
        /// </summary>
        void OnIntrusionDetected(IntrusionInfo info, HttpServerRequest request)
        {
            Interlocked.Increment(ref IntrusionReportCount);
            bool first = true;
            try
            {
                first = ReportIntrusionProblem(info, request);
            }
            catch
            {
            }
            if (first)
                Msg?.AddMessage(String.Concat(info.ToString(), " (later reports of this address are counted in the problems)"), MessageLevels.Warning);
            var audit = Audit;
            if (audit != null)
            {
                try
                {
                    //  The message of the exception is the output, json as the output of any other call
                    var output = new IntrusionDetectedException(info.GetAuditJson());
                    var id = ApiAudit.GetId();
                    audit.OnApiBegin(id, request, IntrusionAudit, info);
                    audit.OnApiException(id, request, IntrusionAudit, output);
                }
                catch
                {
                }
            }
            try
            {
                OnIntrusion?.Invoke(info, request);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Track a finished request in the intrusion detection: an error response that wasn't tracked when it was written
        /// (ex: a status code without a body) is counted (and delayed, the response is completed when the request is disposed)
        /// </summary>
        async Task TrackIntrusion(HttpServerRequest data)
        {
            var d = Intrusions;
            if ((d == null) || data.IntrusionTracked)
                return;
            int code;
            try
            {
                code = data.GetResStatusCode();
            }
            catch
            {
                return;
            }
            await IntrusionError(data, code).ConfigureAwait(false);
        }

        /// <summary>
        /// Track an error response in the intrusion detection and delay it, call this before the body is written
        /// (the body is sent when it's written, a delay after that doesn't slow the client down)
        /// </summary>
        /// <param name="data">The request</param>
        /// <param name="code">The status code of the response</param>
        /// <returns>A task that completes after the delay</returns>
        protected Task IntrusionError(HttpServerRequest data, int code)
        {
            var d = Intrusions;
            if ((d == null) || data.IntrusionTracked || !d.IsError(code))
                return Task.CompletedTask;
            data.IntrusionTracked = true;
            return d.OnError(data, data.LocalUrl);
        }

        #endregion//Intrusion detection

        readonly IApiAuditService Audit;

        readonly PeriodicTask PruneTask;



        /// <summary>
        /// Call this when a user has been set on a session (see <see cref="HttpSession.SetAuth(Authorization)"/>).
        /// Pushes a "user.login" message, clears the session data, registers the session with the user and raises <see cref="OnLogin"/> and <see cref="OnLoginAsync"/>.
        /// </summary>
        /// <param name="session">The session</param>
        /// <remarks>The session token is not changed (the request is unknown, so a new session cookie can't be sent).
        /// Use <see cref="RunOnLogin(HttpSession, HttpServerRequest)"/> to also rotate the session token (recommended, prevents session fixation).</remarks>
        public async Task RunOnLogin(HttpSession session)
        {
            session.SignedInTicks = DateTime.UtcNow.Ticks;
            //  Privileged roles only after a passkey sign in (PassKeyRoles)
            var pkRoles = PassKeyRoles;
            if ((pkRoles != null) && (session.SignInPassKey == null))
                session.WithholdTokens(pkRoles);
            session.PushMessage(MessageUserLogIn, true, false);
            session.DoNewLogin();
            var auth = session.Auth;
            var id = auth?.Guid;
            if (id == null)
                return;
            var us = UserSessions;
            //  Add the session under the lock, so that a concurrent RunOnSessionRemove (of the user's last session) can't remove the user data after it was looked up here
            lock (us)
            {
                if (!us.TryGetValue(id, out var u))
                {
                    u = new UserData(auth);
                    us.TryAdd(id, u);
                    Interlocked.Increment(ref UserCount);
                }
                Interlocked.Increment(ref SessionUserCount);
                u.Sessions.TryAdd(session, true);
            }
            OnLogin.RaiseEvents(LoginErrors.OnException, session);
            await OnLoginAsync.RaiseEvents(LoginErrors.OnException, session).ConfigureAwait(false);
        }

        /// <summary>
        /// Call this when a user has been set on a session (see <see cref="HttpSession.SetAuth(Authorization)"/>) during a request.
        /// If the request presented the session's token (session cookie), the session token is replaced by a new random token and the new session cookie is set on the response (prevents session fixation).
        /// The session object (and its data, user and push messages) is kept, only the token changes, see <see cref="RotatedTokenGraceSeconds"/> for what happens to the old token.
        /// Then <see cref="RunOnLogin(HttpSession)"/> is called.
        /// </summary>
        /// <param name="session">The session</param>
        /// <param name="request">The request that logged in the user (the new session cookie is set on its response), null to not rotate the token</param>
        public async Task RunOnLogin(HttpSession session, HttpServerRequest request)
        {
            if ((request != null) && (session.Auth != null))
                RotateSessionToken(session, request);
            await RunOnLogin(session).ConfigureAwait(false);
        }

        /// <summary>
        /// For this number of seconds after a session token has been rotated (see <see cref="RunOnLogin(HttpSession, HttpServerRequest)"/>), requests using the old token
        /// get a temporary new (anonymous) session but no new session cookie, so that a concurrent request of the same client (sent before the login response arrived) can't overwrite the new session cookie.
        /// The old token never gives access to the (logged in) session again, else an attacker that planted the token could use it.
        /// </summary>
        public const int RotatedTokenGraceSeconds = 30;

        /// <summary>
        /// The maximum number of rotated tokens that are remembered (for <see cref="RotatedTokenGraceSeconds"/> seconds).
        /// </summary>
        public const int MaxRotatedTokens = 100000;

        /// <summary>
        /// Rotated (old) session tokens, the value is the UTC ticks when the grace period ends
        /// </summary>
        readonly LowAllocConcurrentDictionary<ReadOnlyMemory<Char>, long> RotatedTokens = new(64, ReadOnlyMemoryComparer.GetEqualityComparer<Char>());

        /// <summary>
        /// Replace the token of a session with a new random token and set the new session cookie on the response.
        /// Only done if the request presented the current token of the session (a session created by this request, or already rotated, has a token that only this client knows).
        /// </summary>
        /// <param name="session">The session</param>
        /// <param name="request">The request</param>
        /// <returns>True if the token was replaced</returns>
        bool RotateSessionToken(HttpSession session, HttpServerRequest request)
        {
            var sn = SessionCookieName;
            if (sn == null)
                return false;
            var presented = ExtractSessionCookie(request.GetReqHeader("Cookie"));
            if (presented.IsEmpty)
                return false;
            String newToken;
            lock (session.TokenLock)
            {
                var oldToken = session.Token;
                if (!presented.Span.SequenceEqual(oldToken.AsSpan()))
                    return false;
                var oldKey = oldToken.AsMemory();
                var rotated = RotatedTokens;
                //  Remember the old token before removing it (so that a concurrent request with the old token never gets a new session cookie)
                var remember = rotated.Count < MaxRotatedTokens;
                if (remember)
                    rotated[oldKey] = DateTime.UtcNow.Ticks + TimeSpan.TicksPerSecond * RotatedTokenGraceSeconds;
                var sessions = Sessions;
                //  Removing the old token takes ownership of the session (fails if the session was removed or is being pruned concurrently)
                if ((!sessions.TryRemove(oldKey, out var s)) || (s != session))
                {
                    if (s != null)
                        sessions.TryAdd(oldKey, s);
                    if (remember)
                        rotated.TryRemove(oldKey, out _);
                    return false;
                }
                using (var rng = SecureRng.Get())
                {
                    do
                    {
                        newToken = rng.GetGuid24();
                    } while (!sessions.TryAdd(newToken.AsMemory(), session));
                }
                //  Keep the hash map in sync (the old hash no longer finds the session)
                var byHash = SessionsByHash;
                byHash.TryRemove(new KeyValuePair<String, HttpSession>(session.TokenHash, session));
                session.SetToken(newToken);
                byHash[session.TokenHash] = session;
            }
            var exp = new DateTime(DateTime.UtcNow.Ticks + SessionCookieLifetime, DateTimeKind.Utc);
            request.UpdateCookie(HttpServerTools.MakeCookie(sn, newToken, exp, GetCookieOptions(request)));
            return true;
        }

        readonly ExceptionTracker SessionStartErrors = new ExceptionTracker();
        readonly ExceptionTracker LoginErrors = new ExceptionTracker();
        readonly ExceptionTracker LogoutErrors = new ExceptionTracker();

        /// <summary>
        /// Called when a session is removed: raises the session's close event, unregisters it from its user (pushing a "user.logout" message) and clears the session (including its auth).
        /// </summary>
        /// <param name="session">The session</param>
        /// <param name="reason">The logout reason, null for "Session expired"</param>
        /// <returns>True if the session was registered with a user</returns>
        internal bool RunOnSessionRemove(HttpSession session, String reason = null)
        {
            try
            {
                session.InvokeOnClose();
            }
            catch (Exception ex)
            {
                SessionCloseExceptions.OnException(ex);
            }
            try
            {
                var id = session.Auth?.Guid;
                if (id == null)
                    return false;
                var us = UserSessions;
                if (!us.TryGetValue(id, out var u))
                    return false;
                var s = u.Sessions;
                if (!s.TryRemove(session, out var _))
                    return false;
                Interlocked.Decrement(ref SessionUserCount);
                session.PushMessage(new PushMessageStringValue("user.logout", reason ?? "Session expired"), true, false);
                if (s.Count > 0)
                    return true;
                lock (us)
                {
                    if (!us.TryGetValue(id, out u))
                        return true;
                    if (s.Count > 0)
                        return true;
                    us.TryRemove(id, out var _);
                    Interlocked.Decrement(ref UserCount);
                }
            }
            finally
            {
                session.OnRemove();
            }
            return true;
        }

        /// <summary>
        /// Log out a session (see <see cref="RunOnSessionRemove"/>), a "user.logout" message is pushed even if the session wasn't registered with a user.
        /// </summary>
        /// <param name="session">The session</param>
        /// <param name="reason">The logout reason, null for "User signed out"</param>
        internal void RunOnLogout(HttpSession session, String reason = null)
        {
            reason = reason ?? "User signed out";
            //if (CloseSession(session))
            if (!RunOnSessionRemove(session, reason))
                session.PushMessage(new PushMessageStringValue("user.logout", reason), true, false);
        }

        /// <summary>
        /// Implementations should call this before pausing (pushes "server.pause" to all sessions).
        /// </summary>
        protected void RunBeforePause()
        {
            PushMessageAllSessions(MessageServerPause);
        }

        /// <summary>
        /// Implementations should call this after continuing (pushes "server.continue" to all sessions).
        /// </summary>
        protected void RunAfterContinue()
        {
            PushMessageAllSessions(MessageServerContinue);
        }


        /// <summary>
        /// Execute some function on all sessions that a specific user is logged into.
        /// </summary>
        /// <param name="userGuid">The user guid</param>
        /// <param name="onSession">Called for each session</param>
        /// <returns>True if the user is known (has some sessions), else false</returns>
        public bool EnumUserSessions(String userGuid, Action<HttpSession> onSession)
        {
            if (!UserSessions.TryGetValue(userGuid, out var ud))
                return false;
            foreach (var x in ud.Sessions)
                if (x.Value)
                    onSession(x.Key);
            return true;
        }

        /// <summary>
        /// The active sessions that a user is signed in to (the sessions of a user that has none: empty).
        /// </summary>
        /// <param name="userGuid">The user guid</param>
        /// <returns>The sessions (a copy), empty if none</returns>
        public HttpSession[] GetUserSessions(String userGuid)
        {
            if ((userGuid == null) || !UserSessions.TryGetValue(userGuid, out var ud))
                return [];
            var l = new List<HttpSession>();
            foreach (var x in ud.Sessions)
                if (x.Value && Sessions.ContainsKey(x.Key.Token.AsMemory()))
                    l.Add(x.Key);
            return l.ToArray();
        }

        /// <summary>
        /// Sign out (close) the sessions of a user, optionally keeping one (ex: the session of the request that asked for it) and only some (a filter).
        /// </summary>
        /// <param name="userGuid">The user guid</param>
        /// <param name="reason">The logout reason pushed to each session ("user.logout")</param>
        /// <param name="keep">A session to keep, null for none</param>
        /// <param name="filter">Only sessions for which this returns true, null for all</param>
        /// <returns>The number of sessions that were signed out</returns>
        public int CloseUserSessions(String userGuid, String reason, HttpSession keep = null, Func<HttpSession, bool> filter = null)
        {
            int n = 0;
            foreach (var s in GetUserSessions(userGuid))
                if ((s != keep) && ((filter == null) || filter(s)) && CloseSession(s, reason))
                    ++n;
            return n;
        }

        /// <summary>
        /// The id of a session that may be shown to its own user and used to end it (see <see cref="CloseSession(HttpSession, string)"/>): it can't be guessed
        /// and reveals neither the session token nor the session id of the logs (a keyed hash per process, the same as the "End session" token of the active sessions table).
        /// </summary>
        /// <param name="session">The session</param>
        /// <returns>The id</returns>
        public static String GetSessionEndToken(HttpSession session) => SessionEndToken(session);


        readonly LowAllocConcurrentDictionary<String, UserData> UserSessions = new LowAllocConcurrentDictionary<string, UserData>();



        /// <summary>
        /// Remove expired entries from a session cache (at most 100 per call)
        /// </summary>
        static void PrunceCache(ConcurrentDictionary<String, HttpCacheEntry> c)
        {
            const int maxWork = 100;
            List<String> remove = null;
            var nowT = DateTime.UtcNow.Ticks;
            foreach (var x in c)
            {
                if (nowT > x.Value.Expires)
                {
                    remove ??= new List<string>();
                    remove.Add(x.Key);
                    if (remove.Count >= maxWork)
                        break;
                }
            }
            if (remove == null)
                return;
            foreach (var x in remove)
            {
                if (!c.TryRemove(x, out var data))
                    continue;
                if (nowT > data.Expires)
                    continue;
                c.TryAdd(x, data);
            }
        }

        static void PrunceCache(LowAllocConcurrentDictionary<String, HttpCacheEntry> c)
        {
            const int maxWork = 100;
            List<String> remove = new List<string>(maxWork);
            var nowT = DateTime.UtcNow.Ticks;
            foreach (var x in c)
            {
                if (nowT > x.Value.Expires)
                {
                    remove.Add(x.Key);
                    if (remove.Count >= maxWork)
                        break;
                }
            }
            foreach (var x in remove)
            {
                if (!c.TryRemove(x, out var data))
                    continue;
                if (nowT > data.Expires)
                    continue;
                c.TryAdd(x, data);
            }

        }



        bool Prune()
        {
            {
                var now = DateTime.UtcNow;
                if ((now - LastFaviconCheck) > TimeSpan.FromSeconds(15))
                {
                    Interlocked.Exchange(ref FaviconCheck, 1);
                    LastFaviconCheck = now;
                }
                now = DateTime.UtcNow;
                if ((now - LastLogoCheck) > TimeSpan.FromSeconds(15))
                {
                    Interlocked.Exchange(ref LogoCheck, 1);
                    LastLogoCheck = now;
                }
                now = DateTime.UtcNow;
                if ((now - LastBannerCheck) > TimeSpan.FromSeconds(15))
                {
                    Interlocked.Exchange(ref BannerCheck, 1);
                    LastBannerCheck = now;
                }
            }
            using (PerfMon.Track(nameof(Prune) + ".Cache"))
                PrunceCache(Cache);
            using (PerfMon.Track(nameof(Prune) + ".Sessions"))
            {
                const int maxWork = 100000;
                var sessions = Sessions;
                List<String> remove = new List<string>();
                var now = DateTime.UtcNow.Ticks;
                foreach (var x in sessions)
                {
                    if (x.Value.CanExpire(now))
                    {
                        remove.Add(x.Key.ToString());
                        if (remove.Count >= maxWork)
                            break;
                    }else
                    {
                        var cache = x.Value.Cache;
                        if (cache != null)
                            PrunceCache(cache);
                    }
                }
                var rs = ExpiredSessions;
                foreach (var x in remove)
                {
                    var xx = x.AsMemory();
                    if (!sessions.TryRemove(xx, out var data))
                        continue;
                    if (data.CanExpire(now))
                    {
                        SessionsByHash.TryRemove(new KeyValuePair<String, HttpSession>(data.TokenHash, data));
                        Interlocked.Decrement(ref CurrentSessionCount);
                        RunOnSessionRemove(data);
                        if (data.RequestCount > 3)
                        {
                            rs.Enqueue(data);
                            Interlocked.Increment(ref ExpiredCount);
                        }
                        continue;
                    }
                    if (!sessions.TryAdd(xx, data))
                    {
                        SessionsByHash.TryRemove(new KeyValuePair<String, HttpSession>(data.TokenHash, data));
                        Interlocked.Decrement(ref CurrentSessionCount);
                    }
                }
                now -= (TimeSpan.TicksPerMinute * 1);
                while (rs.TryPeek(out var data))
                {
                    if (!data.CanExpire(now))
                        break;
                    Interlocked.Decrement(ref ExpiredCount);
                    rs.TryDequeue(out data);
                }
            }
            using (PerfMon.Track(nameof(Prune) + ".RotatedTokens"))
            {
                var rt = RotatedTokens;
                if (rt.Count > 0)
                {
                    var now = DateTime.UtcNow.Ticks;
                    List<ReadOnlyMemory<Char>> remove = null;
                    foreach (var x in rt)
                        if (now > x.Value)
                            (remove ??= new List<ReadOnlyMemory<Char>>()).Add(x.Key);
                    if (remove != null)
                        foreach (var x in remove)
                            rt.TryRemove(x, out _);
                }
            }
            return true;
        }

        /// <summary>
        /// Raised when a new session is created (exceptions are caught and tracked).
        /// </summary>
        public event Action<HttpSession> OnSessionStart;
        /// <summary>
        /// Raised when a user has logged into a session (see <see cref="RunOnLogin(HttpSession)"/>).
        /// </summary>
        public event Action<HttpSession> OnLogin;
        /// <summary>
        /// Raised when a user is logged out using <see cref="ForceLogout"/> (exceptions are caught and tracked).
        /// </summary>
        public event Action<HttpServerRequest> OnLogout;

        /// <summary>
        /// Raised (and awaited) when a user has logged into a session, after <see cref="OnLogin"/>.
        /// </summary>
        public event Func<HttpSession, Task> OnLoginAsync;


        static void SetToRootFn(Span<Char> dest, int x)
        {
            var l = dest.Length;
            for (int i = 0; i < l; )
            {
                dest[i] = '.';
                ++i;
                dest[i] = '.';
                ++i;
                dest[i] = '/';
                ++i;
            }
        }

        static readonly SpanAction<Char, int> SetToRootAction = SetToRootFn;

        static String GetToRoot(String local)
        {
            int c = 0;
            var l = local.Length;
            for (int i = 0; i < l; ++ i)
            {
                if (local[i] == '/')
                    ++c;
            }
            if (c <= 0)
                return String.Empty;
            return String.Create(c * 3, 0, SetToRootAction);
        }


        HttpServerRequest ReplaceUrl(HttpServerRequest s, String newUrl, String newMethod = null)
        {
            var host = GetHost(out var prefix, out var queryStart, out var didIndex, ref newUrl);
            if (prefix == null)
                return null;
            return s.ReplaceUrl(newUrl, host, prefix, queryStart, this, newMethod);
        }


        /// <summary>
        /// This method may only be called inside the Handler method in the IHttpServerModule interface implementations.
        /// Internally redirect a request (the client will see the original url, it's just the response data that will be read from somewhere else).
        /// </summary>
        /// <param name="caller">Should be the this object</param>
        /// <param name="data">Should be the data that was the argument to the Handler method.</param>
        /// <param name="newUrl">The new url to read data from, only the local part is changed</param>
        /// <returns>A handler if the newUrl can be handled by the server</returns>
        public async Task<IHttpRequestHandler> InternalRedirect(IHttpServerModule caller, HttpServerRequest data, String newUrl)
        {
#if DEBUG
            if (caller == null)
                throw new ArgumentNullException(nameof(caller));
#endif//DEBUG
            var n = ReplaceUrl(data, newUrl);
            using var _ = n as IDisposable;
            try
            {
                var res = await GetHandler(n, caller).ConfigureAwait(false);
                if (res != null)
                {
                    //res.Redirected = n;
                    return res;
                }
            }
            catch
            {
            }
            //(n as IDisposable)?.Dispose();
            return null;
        }



        /// <summary>
        /// Read (and optional decompress) the data from a request handler
        /// </summary>
        /// <param name="h">The handler</param>
        /// <param name="data">The request data</param>
        /// <param name="ifNoneMatch">Optionally a last modified string, if this string equals the last modified string, null is returned</param>
        /// <returns>The data and the last modified string</returns>
        async Task<Tuple<ReadOnlyMemory<Byte>, String, IHttpRequestHandler, HttpServerRequest>> InternalRead(IHttpRequestHandler h, HttpServerRequest data, String ifNoneMatch = null)
        {
            var etag = h.GetEtag(out var useAsync, data);
            //  Only a given etag can match (a handler without an etag, ex: an API, must not be "not modified" when no etag is given)
            if ((ifNoneMatch != null) && etag.FastEquals(ifNoneMatch))
                return null;
            var comp = h.Decoder;
            if (useAsync)
            {
                using var i = await h.GetAsync(data).ConfigureAwait(false);
                var s = i.Stream;
                if (s != null)
                    return new Tuple<ReadOnlyMemory<Byte>, String, IHttpRequestHandler, HttpServerRequest>(await (comp == null ? s.ReadAllMemoryAsync() : comp.GetDecompressedAsync(s)).ConfigureAwait(false), etag, h, data);
                var mem = i.Mem;
                if (i.IsMapped)
                    mem = CloneMemory(mem);
                return new Tuple<ReadOnlyMemory<Byte>, String, IHttpRequestHandler, HttpServerRequest>(comp == null ? mem : comp.GetDecompressed(mem.Span), etag, h, data);
            }else
            {
                using var i = h.Get(data);
                var s = i.Stream;
                if (s != null)
                    return new Tuple<ReadOnlyMemory<Byte>, String, IHttpRequestHandler, HttpServerRequest>(await (comp == null ? s.ReadAllMemoryAsync() : comp.GetDecompressedAsync(s)).ConfigureAwait(false), etag, h, data);
                var mem = i.Mem;
                if (i.IsMapped)
                    mem = CloneMemory(mem);
                return new Tuple<ReadOnlyMemory<Byte>, String, IHttpRequestHandler, HttpServerRequest>(comp == null ? mem : comp.GetDecompressed(mem.Span), etag, h, data);
            }

        }

        /// <summary>
        /// True if a session may run a handler (from <see cref="InternalRead(string, HttpSession, string)"/>): the handler is public, or the session has the
        /// required tokens (the client address restriction of the user was checked for the request that runs the internal read).
        /// </summary>
        static bool IsInternalReadAllowed(IHttpRequestHandler h, HttpSession session)
        {
            var auth = h.Auth;
            if (auth == null)
                return true;
            return (session != null) && session.IsValid(auth);
        }

        /// <summary>
        /// The auth of the urls that <see cref="GetUrlAuth(string)"/> found a handler for, by the url without its query string (kept while the process runs)
        /// </summary>
        readonly ConcurrentDictionary<String, HttpUrlAuth> UrlAuths = new(StringComparer.Ordinal);

        /// <summary>
        /// The most urls whose auth <see cref="GetUrlAuth(string)"/> keeps (the urls come from stored data, ex: the custom cards of the home page)
        /// </summary>
        const int MaxUrlAuths = 4096;

        /// <summary>
        /// Find what a session needs to use a url without running its handler: the handler that serves the url (an API, a file ...) and the tokens it requires.
        /// A url that is found is remembered while the process runs (the auth of a handler doesn't change), a url that isn't found is looked up again
        /// on the next call (a service that serves it may start later).
        /// </summary>
        /// <param name="newUrl">The absolute url (<see cref="HttpServerRequest.Prefix"/> + the local url), the query string is ignored</param>
        /// <returns>Found is false if no handler serves the url; Auth is the tokens a session needs (null: none, empty: any signed in user)</returns>
        public async Task<HttpUrlAuth> GetUrlAuth(String newUrl)
        {
            if (String.IsNullOrEmpty(newUrl))
                return default;
            var qi = newUrl.IndexOf('?');
            if (qi >= 0)
                newUrl = newUrl.Substring(0, qi);
            if (UrlAuths.TryGetValue(newUrl, out var known))
                return known;
            var key = newUrl;
            var host = GetHost(out var pre, out int qs, out bool didIndex, ref newUrl);
            if (pre == null)
                return default;
            using var n = new ManualHttpServerRequest("GET", newUrl, pre, this, host, qs, didIndex);
            IHttpRequestHandler h;
            try
            {
                h = await GetHandler(n, null).ConfigureAwait(false);
            }
            catch
            {
                return default;
            }
            if ((h == null) || (h == HttpServerTools.AlreadyHandled))
                return default;
            var res = new HttpUrlAuth(true, h.Auth);
            if (UrlAuths.Count < MaxUrlAuths)
                UrlAuths.TryAdd(key, res);
            return res;
        }

        /// <summary>
        /// Read the (decompressed) response data for a url by running it through the module handlers (no caching, templates or transformers are applied).
        /// A protected handler is only run if the session has the required tokens (else null is returned, the handler doesn't run).
        /// </summary>
        /// <param name="newUrl">The absolute url to read</param>
        /// <param name="session">Optional session, required for the optional end points (generated icons etc) and for protected handlers</param>
        /// <param name="ifNotModifiedSince">Optional etag, if the handler's etag equals it null is returned</param>
        /// <returns>The data, the etag, the handler and the request, or null if no handler was found, the session may not run it, the etag matched or an exception occurred.
        /// For handlers that write the response directly only the data is set.</returns>
        public async Task<Tuple<ReadOnlyMemory<Byte>, String, IHttpRequestHandler, HttpServerRequest>> InternalRead(String newUrl, HttpSession session = null, String ifNotModifiedSince = null)
        {
            var host = GetHost(out var pre, out int qs, out bool didIndex, ref newUrl);
            using var n = new ManualHttpServerRequest("GET", newUrl, pre, this, host, qs, didIndex);
            if (session != null)
                n.Init(session);
            try
            {
                var res = await GetHandler(n, null).ConfigureAwait(false);
                if (res == null)
                {
                    if (session == null)
                        return null;
                    if (OptionalEndPoints.TryGetValue(n.LocalUrl, out var oep))
                        res = await oep.Handler(n, session).ConfigureAwait(false);
                    if (res == null)
                        return null;
                }
                //  The handler's auth is checked before it runs (fail closed): a url given by a user (ex: "store this link") must not
                //  run a protected end point (an API with side effects, protected files) for a session without the required tokens
                if ((res != HttpServerTools.AlreadyHandled) && !IsInternalReadAllowed(res, session))
                    return null;
                if (res == HttpServerTools.AlreadyHandled)
                {
                    var s = n.OutputStream;
                    if (s == null)
                        return new Tuple<ReadOnlyMemory<Byte>, String, IHttpRequestHandler, HttpServerRequest>(
                            ReadOnlyMemory<byte>.Empty,
                            null,
                            null,
                            n
                            );
                    return new Tuple<ReadOnlyMemory<Byte>, String, IHttpRequestHandler, HttpServerRequest>(
                        (s as ArrayPoolStream).GetBufferMemory(),
                        null,
                        null,
                        n
                        );
                }
                return await InternalRead(res, n, ifNotModifiedSince).ConfigureAwait(false);
            }
            catch
            {
            }
            (n as IDisposable)?.Dispose();
            return null;

        }



        async Task<bool> HandleRaw(HttpServerRequest data)
        {
            using var _ = TrackHandleRaw.Track();
            var trackers = HandleRawTrackers;
            var prefixes = PrefixRawMods;
            if (prefixes != null)
            {
                var local = data.LocalUrl;
                var prefixModules = prefixes.PrefixesOf(local);
                var prefixModuleLen = prefixModules.Count;
                for (int pmi = 0; pmi < prefixModuleLen; ++pmi)
                {
                    var modules = prefixModules[pmi];
                    var moduleLen = modules.Count;
                    for (int mi = 0; mi < moduleLen; ++mi)
                    {
                        var module = modules[mi];
                        using var __ = trackers.Track(module.Name);
                        try
                        {
                            if (await module.Handle(data).ConfigureAwait(false))
                                return true;
                        }
                        catch (Exception ex)
                        {
                            await OnException(ex, data).ConfigureAwait(false);
                            return true;
                        }
                    }
                }
            }
            var orderedMods = OrderedRawMods;
            var oml = orderedMods.Length;
            for (int mi = 0; mi < oml; ++mi)
            {
                var module = orderedMods[mi];
                using var __ = trackers.Track(module.Name);
                try
                {
                    if (await module.Handle(data).ConfigureAwait(false))
                        return true;
                }
                catch (Exception ex)
                {
                    await OnException(ex, data).ConfigureAwait(false);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Adds a HTTP redirect (30x) for all data in a folder.
        /// The redirect is done to the same prefix, the rest of the local url and the query string are kept.
        /// </summary>
        /// <param name="fromFolder">The local folder to redirect, must end with a '/'</param>
        /// <param name="toFolder">The redirected target folder (relative to the prefix), must end with a '/'</param>
        /// <param name="redirectCode">The redirect code to send</param>
        /// <param name="replace">if true and the redirect already exist, replace with this new one</param>
        /// <returns>true if the redirect was added or false if it was already added</returns>
        /// <exception cref="ArgumentException">Thrown (in DEBUG builds only) if a folder doesn't end with a '/'</exception>
        public bool AddFolderRedirect(String fromFolder, String toFolder, int redirectCode = 307, bool replace = false)
        {
#if DEBUG
            if (!fromFolder.FastEndsWith("/"))
                throw new ArgumentException("Folders must end with a '/', every request within will be redirected", nameof(fromFolder));
            if (!toFolder.FastEndsWith("/"))
                throw new ArgumentException("Folders must end with a '/', every request within will be redirected", nameof(toFolder));
#endif//DEBUG
            var r = Redirects;
            lock (r)
            {
                if (replace)
                    RemoveFolderRedirect(fromFolder);
                if (!r.TryAdd(fromFolder, ValueTuple.Create(redirectCode, toFolder)))
                    return false;
                RedirectSearch = new StringPrefixLookup(r.Keys);
            }
            return true;
        }

        /// <summary>
        /// Removes a previously added redirect.
        /// </summary>
        /// <param name="fromFolder">The folder that was redirected, must end with a '/'</param>
        /// <returns>true if the redirect was removed</returns>
        /// <exception cref="ArgumentException">Thrown (in DEBUG builds only) if the folder doesn't end with a '/'</exception>
        public bool RemoveFolderRedirect(String fromFolder)
        {
#if DEBUG
            if (!fromFolder.FastEndsWith("/"))
                throw new ArgumentException("Folders must end with a '/', every request within will be redirected", nameof(fromFolder));
#endif//DEBUG
            var r = Redirects;
            lock (r)
            {
                if (!r.TryRemove(fromFolder, out var x))
                    return false;
                RedirectSearch = new StringPrefixLookup(r.Keys);
            }
            return true;
        }


        bool HandleRedirect(String text, String localUrl, HttpServerRequest data)
        {
            if (!Redirects.TryGetValue(text, out var r))
                return false;
            var newUrl = String.Concat(data.Prefix, r.Item2, localUrl.Substring(text.Length));
            var qs = data.GetQuery(null);
            if (qs != null)
                newUrl = String.Concat(newUrl, "?", qs);
            data.SetResHeader("Location", newUrl);
            data.SetResStatusCode(r.Item1);
            return true;
        }

        bool DoRedirect(String localUrl, HttpServerRequest data)
        {
            var text = RedirectSearch.StartsWithAny(localUrl);
            if (text == null)
                return false;
            return HandleRedirect(text, localUrl, data);
        }

        /// <summary>
        /// The folders that are redirected (the keys of Redirects), rebuilt when a redirect is added or removed (in a lock of Redirects)
        /// </summary>
        StringPrefixLookup RedirectSearch = new StringPrefixLookup([]);
        readonly LowAllocConcurrentDictionary<String, ValueTuple<int, String>> Redirects = new (64, StringComparer.Ordinal);


        static async Task<IHttpRequestHandler> CheckModule(IReadOnlyList<IHttpServerModule> modules, HttpServerRequest data, IHttpServerModule ignoreThis)
        {
            var moduleLen = modules.Count;
            for (int mi = 0; mi < moduleLen; ++mi)
            {
                var module = modules[mi];
                if (module == ignoreThis)
                    continue;
                var a = module.AsyncHandler;
                IHttpRequestHandler t;
                if (a != null)
                {
                    t = await a(data).ConfigureAwait(false);
                }
                else
                {
                    t = module.Handler(data);
                }
                if (t != null)
                    return t;
            }
            return null;

        }

        static readonly Func<IReadOnlyList<IHttpServerModule>, HttpServerRequest, IHttpServerModule, Task<IHttpRequestHandler>> CheckModuleAsync = CheckModule;



        /// <summary>
        /// Find the handler for a request.
        /// Runs synchronously (no allocations) until a module returns an incomplete task, then the rest of the search continues in GetHandlerAsync
        /// </summary>
        ValueTask<IHttpRequestHandler> GetHandler(HttpServerRequest data, IHttpServerModule ignoreThis = null)
        {
            var tracker = TrackGetHandler.Track();
            try
            {
                var prefixes = PrefixMods;
                if (prefixes != null)
                {
                    var prefixModules = prefixes.PrefixesOf(data.LocalUrl);
                    var prefixModuleLen = prefixModules.Count;
                    for (int pmi = 0; pmi < prefixModuleLen; ++pmi)
                    {
                        var modules = prefixModules[pmi];
                        var moduleLen = modules.Count;
                        for (int mi = 0; mi < moduleLen; ++mi)
                        {
                            var module = modules[mi];
                            if (module == ignoreThis)
                                continue;
                            IHttpRequestHandler t;
                            var a = module.AsyncHandler;
                            if (a != null)
                            {
                                var task = a(data);
                                if (!task.IsCompletedSuccessfully)
                                    return GetHandlerAsync(task, data, ignoreThis, prefixModules, pmi, null, mi, tracker);
                                t = task.Result;
                            }
                            else
                            {
                                t = module.Handler(data);
                            }
                            if (t != null)
                            {
                                tracker.Dispose();
                                return new ValueTask<IHttpRequestHandler>(t);
                            }
                        }
                    }
                }
                var orderedMods = OrderedMods;
                var oml = orderedMods.Length;
                for (int mi = 0; mi < oml; ++mi)
                {
                    var module = orderedMods[mi];
                    if (module == ignoreThis)
                        continue;
                    IHttpRequestHandler t;
                    var a = module.AsyncHandler;
                    if (a != null)
                    {
                        var task = a(data);
                        if (!task.IsCompletedSuccessfully)
                            return GetHandlerAsync(task, data, ignoreThis, null, 0, orderedMods, mi, tracker);
                        t = task.Result;
                    }
                    else
                    {
                        t = module.Handler(data);
                    }
                    if (t != null)
                    {
                        tracker.Dispose();
                        return new ValueTask<IHttpRequestHandler>(t);
                    }
                }
            }
            catch
            {
                tracker.Dispose();
                throw;
            }
            tracker.Dispose();
            return default;
        }

        /// <summary>
        /// Continue a handler search after a module returned an incomplete (or faulted / canceled) value task.
        /// </summary>
        /// <param name="pending">The incomplete value task (consumed once, by the await)</param>
        /// <param name="data">The request</param>
        /// <param name="ignoreThis">Module to ignore</param>
        /// <param name="prefixModules">The prefix modules being searched, null if the pending task is from the ordered modules</param>
        /// <param name="pmi">The prefix module list index of the module that returned the pending task</param>
        /// <param name="orderedMods">The ordered modules being searched, null if the pending task is from the prefix modules</param>
        /// <param name="mi">The module index of the module that returned the pending task</param>
        /// <param name="tracker">The perf tracker to dispose when done</param>
        async ValueTask<IHttpRequestHandler> GetHandlerAsync(ValueTask<IHttpRequestHandler> pending, HttpServerRequest data, IHttpServerModule ignoreThis, IReadOnlyList<IReadOnlyList<IHttpServerModule>> prefixModules, int pmi, IHttpServerModule[] orderedMods, int mi, PerfMesurement tracker)
        {
            using var _ = tracker;
            var t = await pending.ConfigureAwait(false);
            if (t != null)
                return t;
            ++mi;
            if (prefixModules != null)
            {
                var prefixModuleLen = prefixModules.Count;
                for (; pmi < prefixModuleLen; ++pmi, mi = 0)
                {
                    var modules = prefixModules[pmi];
                    var moduleLen = modules.Count;
                    for (; mi < moduleLen; ++mi)
                    {
                        var module = modules[mi];
                        if (module == ignoreThis)
                            continue;
                        var a = module.AsyncHandler;
                        t = a != null ? await a(data).ConfigureAwait(false) : module.Handler(data);
                        if (t != null)
                            return t;
                    }
                }
                mi = 0;
            }
            orderedMods ??= OrderedMods;
            var oml = orderedMods.Length;
            for (; mi < oml; ++mi)
            {
                var module = orderedMods[mi];
                if (module == ignoreThis)
                    continue;
                var a = module.AsyncHandler;
                t = a != null ? await a(data).ConfigureAwait(false) : module.Handler(data);
                if (t != null)
                    return t;
            }
            return null;
        }


        static readonly ValueTask<IHttpRequestHandler> LoginTrueHandler = ValueTask.FromResult<IHttpRequestHandler>(new StaticMemoryHttpRequestHandler("login", nameof(HttpServerBase), Encoding.UTF8.GetBytes("1"), "text/javascript; charset=UTF-8", null, 0, 0));
        static readonly ValueTask<IHttpRequestHandler> LoginFalseHandler = ValueTask.FromResult<IHttpRequestHandler>(new StaticMemoryHttpRequestHandler("login", nameof(HttpServerBase), Encoding.UTF8.GetBytes("0"), "text/javascript; charset=UTF-8", null, 0, 0));
        static readonly ValueTask<IHttpRequestHandler> LoginTrueAuthHandler = ValueTask.FromResult<IHttpRequestHandler>(new StaticMemoryHttpRequestHandler("login", nameof(HttpServerBase), Encoding.UTF8.GetBytes("1"), "text/javascript; charset=UTF-8", null, 0, 0, null, null, null, Array.Empty<String>() ));

        ValueTask<IHttpRequestHandler> HandleBasicAuth(HttpServerRequest data, HttpSession session)
            => AllowAuthorizationAuth ? LoginTrueHandler : LoginFalseHandler;



        ValueTask<IHttpRequestHandler> HandleLogin(HttpServerRequest data, HttpSession session)
            => LoginTrueAuthHandler;

        /// <summary>
        /// Log out the user of a session (if any), raising <see cref="OnLogout"/> and invalidating the session cache.
        /// </summary>
        /// <param name="data">The request (passed to <see cref="OnLogout"/>)</param>
        /// <param name="session">The session</param>
        /// <returns>True if a user was logged out</returns>
        public bool ForceLogout(HttpServerRequest data, HttpSession session)
        {
            bool didClose = session.Auth != null;
            if (didClose)
            {
                try
                {
                    OnLogout?.Invoke(data);
                }
                catch (Exception ex)
                {
                    LogoutErrors.OnException(ex);
                }
                RunOnLogout(session);
                session.SetAuth(null);
                session.InvalidateCache();
            }
            return didClose;
        }

        static readonly HttpApiAudit AuthRedirectAudit = new HttpApiAudit("auth/redirect", "auth");

        ValueTask<IHttpRequestHandler> HandleEmpty(HttpServerRequest data, HttpSession session)
        {
            //  (the type of the extension: a stylesheet or a script must have its own type, browsers refuse others with "nosniff")
            data.SetResMime(MimeTypeMap.GetMimeFromUrl(data.LocalUrl).Item1 ?? MimeTypeMap.Data);
            data.SetResStatusCode(200);
            data.SetResHeader("Cache-Control", "max-age=" + WebApiTools.CacheClientStatic);
            return HttpServerTools.AlreadyHandledValueTask;
        }

        async ValueTask HandleAuthRedirect(HttpServerRequest data, HttpSession session)
        {
            var a = session.Auth;
            var p = data.QueryParamsLowercase;
            if (!p.TryGetValue("u", out var url))
                throw new Exception("No 'u' query parameter found, expecting a redirect url");
            Msg?.AddMessage(MessageLevels.Warning, $"url={url}");
            //  Only redirect to this site (prevents open redirects to phishing sites)
            if (!IsLocalRedirectUrl(url, data.Prefix, ExternalRootUri))
            {
                data.SetResStatusCode(400);
                if (!data.IsHead)
                    data.SetResText(await Translator.TranslateSafe("Bad Request - The redirect url must be a relative url or an url on this site!", session.Language, "en", "An error message that is displayed when a redirect url points to another web site").ConfigureAwait(false));
                return;
            }
            if (a == null)
            {
                if (!p.TryGetValue("t", out var token))
                    throw new Exception("No 't' query parameter found, expecting a one time use token");
                var audit = Audit;
                var track = audit != null;
                var trackId = track ? ApiAudit.GetId() : 0;
                var api = AuthRedirectAudit;
                try
                {
                    if (track)
                    {
                        var safeToken = token.SecureEnd();
                        audit.OnApiBegin(trackId, data, api, safeToken);
                    }
                    var user = await Auth.TokenAuth(token).ConfigureAwait(false);
                    if (user == null)
                    {
                        //  We don't have an auth manager so we must fail, no point retrying with user/password
                        data.SetResStatusCode(401);
                        await IntrusionError(data, 401).ConfigureAwait(false);
                        const String message = "Unauthorized - The token is invalid!";
                        if (!data.IsHead)
                            data.SetResText(await Translator.TranslateSafe(message, session.Language, "en", "An error message that is displayed when an authorization token is invalid").ConfigureAwait(false));
                        audit?.OnApiException(trackId, data, api, new Exception(message));
                        return;
                    }
                    session.SetAuth(user);
                    await data.Server.RunOnLogin(session, data).ConfigureAwait(false);
                    if (track)
                        audit.OnApiEnd(trackId, data, api, url);
                }
                catch (Exception ex)
                {
                    audit?.OnApiException(trackId, data, api, ex);
                }
            }
            data.SetResHeader("Location", url);
            data.SetResStatusCode(302);
        }

        /// <summary>
        /// Check if a redirect url is local (on this site).
        /// Allowed are relative urls (ex: "page.html", "../a/b.html", "/app/x?y=1") and absolute http(s) urls with the same origin (scheme, host and port) as <paramref name="prefix"/> or <paramref name="externalRootUri"/>.
        /// Protocol relative urls ("//host/x"), back slash variants ("/\host", "\\host"), other schemes (ex: "javascript:") and urls with control chars or leading / trailing white space are rejected.
        /// </summary>
        /// <param name="url">The (decoded) redirect url</param>
        /// <param name="prefix">The prefix of the request, ex: "https://host:8080/"</param>
        /// <param name="externalRootUri">Optional external root uri of the site (ex: when behind a reverse proxy)</param>
        /// <returns>True if the url is local</returns>
        public static bool IsLocalRedirectUrl(String url, String prefix, String externalRootUri = null)
        {
            if (String.IsNullOrEmpty(url))
                return false;
            var l = url.Length;
            if ((url[0] <= ' ') || (url[l - 1] <= ' '))
                return false;
            //  Vectorized search for control chars (less than ' ' or DEL)
            if (url.AsSpan().ContainsAny(RedirectControlChars))
                return false;
            var c0 = url[0];
            if ((c0 == '/') || (c0 == '\\'))
                return (l < 2) || ((url[1] != '/') && (url[1] != '\\'));
            //  A scheme is terminated by a ':' before any '/', '\', '?' or '#'
            var i = url.AsSpan().IndexOfAny(":/\\?#");
            if ((i < 0) || (url[i] != ':'))
                return true;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var target))
                return false;
            return IsSameOrigin(target, prefix) || IsSameOrigin(target, externalRootUri);
        }

        /// <summary>
        /// The control chars that make a redirect url invalid (0 - 31 and DEL)
        /// </summary>
        static readonly SearchValues<Char> RedirectControlChars = SearchValues.Create([.. Enumerable.Range(0, 32).Select(x => (Char)x), (Char)0x7f]);

        static bool IsSameOrigin(Uri target, String root)
        {
            if (String.IsNullOrEmpty(root))
                return false;
            if (!Uri.TryCreate(root, UriKind.Absolute, out var r))
                return false;
            var scheme = target.Scheme;
            if ((scheme != Uri.UriSchemeHttp) && (scheme != Uri.UriSchemeHttps))
                return false;
            return (scheme == r.Scheme) && String.Equals(target.IdnHost, r.IdnHost, StringComparison.OrdinalIgnoreCase) && (target.Port == r.Port);
        }

        async ValueTask HandleLogoutUser(HttpServerRequest data, HttpSession session)
        {
            var auth = session.Auth;
            if (auth == null)
                return;
            var pos = data.QueryStringStart;
            if (pos <= 0)
                throw new Exception("No query paramater! Expected a '?' followed by a session id");
            var sessionId = data.Url.Substring(pos);
            if (!auth.Auth.TryLogoutTokenAuth(auth, sessionId))
            {
                if (!data.IsHead)
                    data.SetResText("false", HttpServerTools.JsonMime);
                return;
            }
            //  The front channel logout of an external authorizer (it comes from that site, so it's not checked as a cross site request)
            await HandleLogoutCore(data, session).ConfigureAwait(false);
        }

        ValueTask HandleLogout(HttpServerRequest data, HttpSession session)
        {
            //  Another site can't sign the user out (see HttpServerBaseParams.CsrfProtection)
            if (IsCrossSiteRequest(data, session))
                return new ValueTask(RefuseCrossSite(data));
            return HandleLogoutCore(data, session);
        }

        ValueTask HandleLogoutCore(HttpServerRequest data, HttpSession session)
        {
            bool didClose = ForceLogout(data, session);
            if (didClose)
            {
                if (String.IsNullOrEmpty(AuthRedirect))
                {
                    var am = Auth;
                    if (am != null)
                        data.SetResHeader("WWW-Authenticate", "Basic realm=" + am.Realm);
                    data.SetResStatusCode(401);
                    //  A normal sign out answer, not an error for the intrusion detection
                    data.IntrusionTracked = true;
                    if (!data.IsHead)
                        data.SetResText(didClose ? "true" : "false", HttpServerTools.JsonMime);
                    return ValueTask.CompletedTask;
                }
            }
            if (!data.IsHead)
                data.SetResText(didClose ? "true" : "false", HttpServerTools.JsonMime);
            return ValueTask.CompletedTask;
        }

        ValueTask HandleServerTime(HttpServerRequest data, HttpSession session)
        {
            data.SetResMime("text/plain; charset=UTF-8");
            if (!data.IsHead)
            {
                var tz = data.GetQuery();
                if (!String.IsNullOrEmpty(tz))
                {
                    var ss = tz.Split(';');
                    session.ClientTimeZone = ss[0];
                }
                var val = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var pool = ArrayPool<Byte>.Shared;
                var tempData = pool.Rent(128);
                try
                {
                    var temp = tempData.AsSpan();
                    //Span<Byte> temp = stackalloc byte[128];
                    int i = 0;
                    do
                    {
                        var nv = val / 10;
                        temp[i] = (Byte)(val - (nv * 10) + '0');
                        val = nv;
                        ++i;
                    } while (val != 0);
                    int l = i;
                    int j = 0;
                    while (j < i)
                    {
                        --i;
                        var t2 = temp[i];
                        temp[i] = temp[j];
                        temp[j] = t2;
                        ++j;
                    }
                    //  Append ";" and the server's UTC offset in minutes, so the client can label server clocks (old clients parseInt the ms and ignore it)
                    temp[l] = (Byte)';';
                    ++l;
                    var offset = (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalMinutes;
                    offset.TryFormat(temp.Slice(l), out var ow, default, System.Globalization.CultureInfo.InvariantCulture);
                    l += ow;
                    //data.SetResBody(temp.Slice(0, l));
                    data.SetResBody(tempData, 0, l);
                }
                finally
                {
                    pool.Return(tempData);
                }
            }
            return ValueTask.CompletedTask;
        }



        /// <summary>
        /// Internal end points that can't be overridden (handled before any module), with their optional rate limits
        /// </summary>
        readonly IReadOnlyDictionary<String, HttpInternalEndPoint<Func<HttpServerRequest, HttpSession, ValueTask>>> ForcedEndPoints;
        /// <summary>
        /// Internal end points that modules can override (used when no module handles the url), with their optional rate limits
        /// </summary>
        readonly IReadOnlyDictionary<String, HttpInternalEndPoint<Func<HttpServerRequest, HttpSession, ValueTask<IHttpRequestHandler>>>> OptionalEndPoints;

        /// <summary>
        /// Apply the rate limits of an internal end point (per client address first, then the shared limit)
        /// </summary>
        /// <param name="data">The request</param>
        /// <param name="limits">The limits (not null)</param>
        /// <returns>True if the request was rejected (a 429 response is set)</returns>
        async ValueTask<bool> HandleEndPointLimits(HttpServerRequest data, HttpEndPointRateLimits limits)
        {
            var l = limits.IpRateLimiter(data);
            if ((l != null) && await HandleLimit(data, l).ConfigureAwait(false))
                return true;
            l = limits.ServiceRateLimiter;
            return (l != null) && await HandleLimit(data, l).ConfigureAwait(false);
        }


        /// <summary>
        /// Get the 404 response text, translated to a language.
        /// </summary>
        /// <param name="language">The language</param>
        /// <returns>The text</returns>
        public async Task<String> Get404Text(String language)
        {
            return await Translator.TranslateSafe("Not Found - The server cannot find the requested resource.", language, "en", "This is the message to display when trying to access a non-existing end point in a web server").ConfigureAwait(false);

        }

        /// <summary>
        /// The text of a request that the server can't serve before it has a request object (the listener's own answers): the 404 text for an
        /// unknown host prefix, else (503) "The service is temporarily paused", in the language of the Accept-Language header.
        /// </summary>
        /// <param name="acceptLanguage">The Accept-Language header, may be null</param>
        /// <param name="paused">True for the paused text, false for the 404 text</param>
        /// <returns>The text</returns>
        protected async Task<String> GetListenerText(String acceptLanguage, bool paused)
        {
            var lang = await GetAcceptLanguage(acceptLanguage).ConfigureAwait(false);
            return paused
                ? await Translator.TranslateSafe("The service is temporarily paused", lang).ConfigureAwait(false)
                : await Get404Text(lang).ConfigureAwait(false);
        }

        async Task Set404(HttpServerRequest data)
        {
            //  A probe url gets the probe trap answer (and the address is banned), else the request is counted as a 404
            if (await HandleProbe(data).ConfigureAwait(false))
                return;
            data.SetResStatusCode(404);
            await IntrusionError(data, 404).ConfigureAwait(false);
            if (!data.IsHead)
                await Set404Body(data).ConfigureAwait(false);
        }

        async Task Set429(HttpServerRequest data)
        {
            data.SetResStatusCode(429);
            if (!data.IsHead)
                data.SetResText(await Translator.TranslateSafe("Too Many Requests - The client has sent too many requests in a given amount of time.", data.Language, "en", "This is the message to display when trying to access an end point more frequent than allowed in a web server").ConfigureAwait(false));
        }

        /// <summary>
        /// The response header that marks the response text as a reason written for people (value "1"): the text is translated to the session language
        /// and the client shows it as the reason ("why") of a refusal or failure, for any status, instead of a generic sentence for the status.
        /// Set for every <see cref="HttpResponseException"/> with a message (<see cref="HttpResponseException.IsReason"/>) and for the server's own refusals (403 role, 401 sign in).
        /// </summary>
        public const String ReasonHeader = "X-Sw-Reason";

        /// <summary>
        /// The reason of a 403 when the signed in user (or visitor) doesn't have the role (security token) an end point needs.
        /// </summary>
        public const String NotAllowedReason = "You are not allowed to do this: your account doesn't have the role it needs";

        /// <summary>
        /// The reason of a 401 when an end point needs a signed in user.
        /// </summary>
        public const String SignInReason = "Sign in to do this";

        /// <summary>
        /// The response header that says WHY the server refused, as a machine signal, separate from the reason text (<see cref="ReasonHeader"/>):
        /// <list type="bullet">
        /// <item><see cref="DeniedRole"/> ("role") on a 403 because the user (or visitor) doesn't have the role (security token) the end point needs:
        /// the user can never do this, so a client may disable the control that asked (whatever the reason text is).</item>
        /// <item><see cref="DeniedSignIn"/> ("signin") on a 401 because the end point needs a signed in user.</item>
        /// </list>
        /// Any other refusal (a 403 / 409 / 400 with a reason from an end point) has no such header: the action may work later or with other input.
        /// </summary>
        public const String DeniedHeader = "X-Sw-Denied";

        /// <summary>
        /// The <see cref="DeniedHeader"/> value of a 403 for a missing role.
        /// </summary>
        public const String DeniedRole = "role";

        /// <summary>
        /// The <see cref="DeniedHeader"/> value of a 401 that asks to sign in.
        /// </summary>
        public const String DeniedSignIn = "signin";

        /// <summary>
        /// The response header that says what a refusal means for the person that asked, one of the <see cref="HttpOutcomes"/>:
        /// "AlreadyDone" (the goal is already met: "not needed"), "Refused" (not done, the reason says why), "Gone" (the target no longer exists)
        /// or "Denied" (a missing role / not signed in, with <see cref="DeniedHeader"/>).
        /// Sent on every 4xx refusal of the server (an <see cref="HttpResponseException"/>, an <see cref="IHttpRefusal"/>, the server's own 401 / 403),
        /// next to <see cref="ReasonHeader"/>, so a client never guesses the meaning from the status code. The code that refuses picks the kind
        /// (<see cref="HttpResponseException.Outcome"/>, <see cref="IHttpRefusal.Outcome"/>), else <see cref="HttpOutcomes.Default"/> picks it from the status.
        /// </summary>
        public const String OutcomeHeader = "X-Sw-Outcome";

        /// <summary>
        /// Set the <see cref="OutcomeHeader"/> of a refusal: the given kind, else the default of the status (<see cref="HttpOutcomes.Default"/>), none for a non 4xx status.
        /// </summary>
        /// <param name="data">The request</param>
        /// <param name="status">The status code</param>
        /// <param name="outcome">The kind the code that refused gave, null for the default of the status</param>
        /// <param name="denied">The <see cref="DeniedHeader"/> value, null for none</param>
        static void SetOutcome(HttpServerRequest data, int status, String outcome, String denied)
        {
            if ((status < 400) || (status >= 500))
                return;
            outcome = String.IsNullOrEmpty(outcome) ? HttpOutcomes.Default(status, denied) : outcome;
            if (outcome != null)
                data.SetResHeader(OutcomeHeader, outcome);
        }

        /// <summary>
        /// Respond with a status and a reason for people (translated to the session language, marked with <see cref="ReasonHeader"/>).
        /// </summary>
        /// <param name="data">The request</param>
        /// <param name="status">The status code, ex: 403</param>
        /// <param name="reason">The reason in english, ex: <see cref="NotAllowedReason"/></param>
        /// <returns>A task</returns>
        protected Task SetReason(HttpServerRequest data, int status, String reason)
            => SetReason(data, status, reason, null);

        /// <summary>
        /// Respond with a status, a reason for people (translated to the session language, marked with <see cref="ReasonHeader"/>) and optionally the
        /// machine signal of the refusal (<see cref="DeniedHeader"/>).
        /// </summary>
        /// <param name="data">The request</param>
        /// <param name="status">The status code, ex: 403</param>
        /// <param name="reason">The reason in english, ex: <see cref="NotAllowedReason"/></param>
        /// <param name="denied">The <see cref="DeniedHeader"/> value, ex: <see cref="DeniedRole"/>, null for none</param>
        /// <returns>A task</returns>
        protected async Task SetReason(HttpServerRequest data, int status, String reason, String denied)
        {
            data.SetResStatusCode(status);
            await IntrusionError(data, status).ConfigureAwait(false);
            data.SetResHeader(ReasonHeader, "1");
            if (denied != null)
                data.SetResHeader(DeniedHeader, denied);
            SetOutcome(data, status, null, denied);
            if (!data.IsHead)
                data.SetResText(await Translator.TranslateSafe(reason, data.Session?.Language ?? data.Language, "en", "The reason why a web server refused a request, shown to the user", TranslationEffort.Medium, TranslationCacheRetention.Long).ConfigureAwait(false));
        }

        /// <summary>
        /// The request header that marks an api call of this site's own pages ("X-Sw-Api: 1", added by Sw.Net to every same origin request),
        /// see <see cref="HttpServerBaseParams.CsrfProtection"/>. Another site can't send it: a cross origin request with a custom header needs a
        /// CORS preflight, which the server never allows.
        /// </summary>
        public const String ApiRequestHeader = "X-Sw-Api";

        /// <summary>
        /// The reason of a 403 for a cross site request (see <see cref="HttpServerBaseParams.CsrfProtection"/>).
        /// </summary>
        public const String CrossSiteReason = "Refused: the request came from another web site";

        readonly bool CsrfProtection;

        /// <summary>
        /// Cross site requests of signed in sessions that were refused (see <see cref="HttpServerBaseParams.CsrfProtection"/>)
        /// </summary>
        readonly HttpRequestTracker CrossSiteRequests = new HttpRequestTracker();

        /// <summary>
        /// True if a request of a signed in session must be refused as a cross site request (see <see cref="HttpServerBaseParams.CsrfProtection"/>):
        /// it isn't marked with <see cref="ApiRequestHeader"/>, isn't authorized by a header, and the browser says it comes from another site.
        /// </summary>
        /// <param name="data">The request</param>
        /// <param name="session">The session</param>
        /// <returns>True to refuse the request</returns>
        bool IsCrossSiteRequest(HttpServerRequest data, HttpSession session)
        {
            if (!CsrfProtection)
                return false;
            //  Only a signed in browser session can be abused (an API key or a header sign in isn't sent by a browser on its own)
            var user = session?.Auth;
            if ((user == null) || user.IsApiKey)
                return false;
            if (data.GetReqHeader(ApiRequestHeader) != null)
                return false;
            if ((data.GetReqHeader("Authorization") != null) || (data.GetReqHeader("x-api-key") != null) || (data.GetReqHeader("x-goog-api-key") != null))
                return false;
            //  Modern browsers: the fetch metadata ("none" is the user: typed url, bookmark)
            var sfs = data.GetReqHeader("Sec-Fetch-Site");
            if (sfs != null)
                return !(String.Equals(sfs, "same-origin", StringComparison.OrdinalIgnoreCase) || String.Equals(sfs, "none", StringComparison.OrdinalIgnoreCase));
            //  Older browsers: the origin, else the referer (no header at all: not a browser, or nothing to tell)
            var o = data.GetReqHeader("Origin");
            if (!String.IsNullOrEmpty(o))
                return !IsOwnHost(o, data);
            var r = data.GetReqHeader("Referer");
            if (!String.IsNullOrEmpty(r))
                return !IsOwnHost(r, data);
            return false;
        }

        /// <summary>
        /// True if the host of an url (an "Origin" or "Referer" header) is the host of this site: the host of the request prefix, the external root
        /// (ex: behind a reverse proxy) or the "Host" header. An opaque origin ("null", ex: a sandboxed frame) isn't.
        /// </summary>
        bool IsOwnHost(String url, HttpServerRequest data)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u))
                return false;
            var h = u.IdnHost;
            static bool Same(String h, String root)
                => !String.IsNullOrEmpty(root) && Uri.TryCreate(root, UriKind.Absolute, out var r) && String.Equals(h, r.IdnHost, StringComparison.OrdinalIgnoreCase);
            if (Same(h, data.Prefix) || Same(h, ExternalRootUri))
                return true;
            var host = data.GetReqHeader("Host");
            return !String.IsNullOrEmpty(host) && Same(h, "http://" + host + "/");
        }

        /// <summary>
        /// Refuse a cross site request (403 with <see cref="CrossSiteReason"/>), counted in the "CrossSite" statistics
        /// </summary>
        async Task RefuseCrossSite(HttpServerRequest data)
        {
            CrossSiteRequests.OnRequest(data.LocalUrl, data.GetIpAddress());
            await SetReason(data, 403, CrossSiteReason).ConfigureAwait(false);
        }

        /// <summary>
        /// Validate an enpoint against a session.
        /// </summary>
        /// <param name="auth"></param>
        /// <param name="data"></param>
        /// <param name="session"></param>
        /// <param name="localUrl"></param>
        /// <param name="url"></param>
        /// <param name="isHead"></param>
        /// <param name="isApi">True if the handler is an API (<see cref="ApiHttpEntry"/>): a request without any auth then gets a 401 (with the sign in page in a "X-Login-Url" header) instead of a redirect to <see cref="HttpServerBaseParams.AuthRedirect"/>, unless it's a browser navigation (Sec-Fetch-Mode: navigate)</param>
        /// <returns>True if the request have been handled to completion, false if the request is allowed to continue</returns>
        async Task<bool> HandleAuth(IReadOnlyList<String> auth, HttpServerRequest data, HttpSession session, String localUrl, String url, bool isHead, bool isApi = false)
        {
            using var _ = TrackHandleAuth.Track();
            var user = session.Auth;
            if (user == null)
            {
                //  This request is protected
                var am = Auth;
                if (am == null)
                {
                    //  We don't have an auth manager so we must fail, no point retrying with user/password
                    data.SetResStatusCode(401);
                    await IntrusionError(data, 401).ConfigureAwait(false);
                    if (!isHead)
                        data.SetResText(await Translator.TranslateSafe("Unauthorized - No auth manager found! Endpoints requiring auth is not accessible!", session.Language, "en", "This is the message to display when trying to access a protected end point in a web server that doesn't have any way to authenticate a user").ConfigureAwait(false));
                    return true;
                }
                //  Get request auth
                var h = data.GetReqHeader("Authorization");
                if (h == null)
                {
                    //  API keys (x-goog-api-key is used by the Google Gemini API)
                    h = data.GetReqHeader("x-api-key") ?? data.GetReqHeader("x-goog-api-key");
                    if (h != null)
                        h = "*key " + h;
                }
                if (h == null)
                {
                    var ad = AuthRedirect;
                    if (ad != null)
                    {
                        ad = GetToRoot(localUrl) + ad;
                        if (!localUrl.EndsWith(".html", StringComparison.Ordinal))
                        {
                            var li = ad.LastIndexOf('?');
                            if (li >= 0)
                                ad = ad.Substring(0, li);
                        }
                        var loginUrl = String.Format(ad, HttpUtility.UrlEncode(url));
                        //  API calls (fetch, scripts, other services) get a 401 that they can handle, a redirect would answer them with the html of the sign in page.
                        //  Browser navigations to an API url still get the redirect.
                        if (isApi && !String.Equals(data.GetReqHeader("Sec-Fetch-Mode"), "navigate", StringComparison.OrdinalIgnoreCase))
                        {
                            //  Not "Basic": a Basic challenge makes browsers show a user / password dialog for a fetch
                            data.SetResHeader("WWW-Authenticate", "SysWeaver realm=" + am.Realm);
                            data.SetResHeader("X-Login-Url", loginUrl);
                            await SetReason(data, 401, SignInReason, DeniedSignIn).ConfigureAwait(false);
                            return true;
                        }
                        data.SetResHeader("Location", loginUrl);
                        data.SetResStatusCode(302);
                        return true;
                    }
                    if (AllowAuthorizationAuth)
                    {
                        //  No auth in request, fail and request auth to be supplied
                        data.SetResHeader("WWW-Authenticate", "Basic realm=" + am.Realm);
                        data.SetResStatusCode(401);
                        await IntrusionError(data, 401).ConfigureAwait(false);
                    }
                    else
                    {
                        data.SetResStatusCode(401);
                        await IntrusionError(data, 401).ConfigureAwait(false);
                        if (!isHead)
                            data.SetResText(await Translator.TranslateSafe("Unauthorized - Authorization header is not allowed, can't authorize!", session.Language, "en", "This is the message to display when trying to access a protected end point using an Authorization request header in a web server that doesn't allow using the Authorization header").ConfigureAwait(false));
                    }
                    return true;
                }
                if (AllowAuthorizationAuth)
                {
                    //  Get user
                    var httpAuth = await am.Http(h).ConfigureAwait(false);
                    user = httpAuth.Item1;
                    if (user == null)
                    {
                        if (httpAuth.Item2)
                        {
                            //  No valid user.. try again
                            data.SetResHeader("WWW-Authenticate", "Basic realm=" + am.Realm);
                            data.SetResStatusCode(401);
                            await IntrusionError(data, 401).ConfigureAwait(false);
                            return true;
                        }
                        data.SetResStatusCode(403);
                        await IntrusionError(data, 403).ConfigureAwait(false);
                        return true;
                    }
                    if (session != null)
                    {
                        //  The authorization is cached (and shared between sessions) by the auth manager, so the session must not dispose it
                        session.SetAuth(user, false);
                        await data.Server.RunOnLogin(session, data).ConfigureAwait(false);
                    }
                }
                else
                {
                    data.SetResStatusCode(401);
                    await IntrusionError(data, 401).ConfigureAwait(false);
                    if (!isHead)
                        data.SetResText(await Translator.TranslateSafe("Unauthorized - Authorization header is not allowed, can't authorize!", session.Language, "en", "This is the message to display when trying to access a protected end point using an Authorization request header in a web server that doesn't allow using the Authorization header").ConfigureAwait(false));
                    return true;
                }
            }
            //  An authorization restricted to some client addresses (ex: an API key with an address white list), checked on every request
            //  (also when the session cookie of a header sign in is used)
            if ((user.AllowedNetworks != null) && !user.IsAddressAllowed(data.GetIpAddress()))
            {
                data.SetResStatusCode(403);
                await IntrusionError(data, 403).ConfigureAwait(false);
                return true;
            }
            if (!user.IsValid(auth))
            {
                //  User doesn't have the correct security tokens: say why (the client shows the reason)
                await SetReason(data, 403, NotAllowedReason, DeniedRole).ConfigureAwait(false);
                return true;
            }
            return false;
        }

#if DEBUG
        readonly AsyncLock DebugLock = new AsyncLock();
#endif//DEBUG


        readonly StripedMovingAverage RequestStats = new StripedMovingAverage(TimeSpan.FromSeconds(15));     //  (one per processor: every request adds to it)

        async Task<bool> HandleLimit(HttpServerRequest data, HttpRateLimiter rateLimiter)
        {
            var rateLimierTask = rateLimiter.IsOverTheLimit();
            var c = rateLimierTask.IsCompleted;
            if ((c && rateLimierTask.GetAwaiter().GetResult()) || (!c && await rateLimierTask.ConfigureAwait(false)))
            {
                await Set429(data).ConfigureAwait(false);
                return true;
            }
            return false;

        }

        /// <summary>
        /// Perf trackers for handlers ("Handle." + handler name), cached so that a request doesn't allocate a new name or look up the name in the monitor
        /// </summary>
        readonly PerfTrackers HandleTrackers;

        /// <summary>
        /// Perf trackers for raw modules ("HandleRaw." + module name)
        /// </summary>
        readonly PerfTrackers HandleRawTrackers;

        readonly PerfTracker TrackGetHandler;
        readonly PerfTracker TrackHandleRaw;
        readonly PerfTracker TrackHandleAuth;
        readonly PerfTracker TrackSendCached;
        readonly PerfTracker TrackDecompress;
        readonly PerfTracker TrackCompress;
        readonly PerfTracker TrackGetSession;
        readonly PerfTracker TrackApplyTemplate;
        readonly PerfTracker TrackGetTranslationVars;
        readonly PerfTrackers TranslationVarsTrackers;

        /// <summary>
        /// Start tracking a handler, nothing is computed if perf monitoring is disabled
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        PerfMesurement TrackHandle(String handlerName) => HandleTrackers.Track(handlerName);

        /// <summary>
        /// Lower cased file extensions, keyed by the extension as found in the url (so that a request doesn't allocate a new extension string)
        /// </summary>
        static readonly LowAllocConcurrentDictionary<String, String> LowerExtCache = new(256, StringComparer.Ordinal);
        static readonly LowAllocConcurrentDictionary<String, String>.AlternateLookup<ReadOnlySpan<Char>> LowerExtLookup = LowerExtCache.GetAlternateLookup<ReadOnlySpan<Char>>();

        /// <summary>
        /// The max number of cached extensions (a bound, since the urls are controlled by the clients), the cache is cleared when full
        /// </summary>
        const int MaxCachedExts = 1024;

        /// <summary>
        /// Longer extensions are never cached
        /// </summary>
        const int MaxCachedExtLength = 16;

        /// <summary>
        /// Get the lower cased extension of an url (same result as url.FastToLower(start))
        /// </summary>
        /// <param name="url">The url</param>
        /// <param name="start">Index of the first char of the extension</param>
        static String GetLowerExt(String url, int start)
        {
            var raw = url.AsSpan(start);
            var l = raw.Length;
            if (l == 0)
                return String.Empty;
            if (l > MaxCachedExtLength)
                return url.FastToLower(start);
            if (LowerExtLookup.TryGetValue(raw, out var ext))
                return ext;
            ext = url.FastToLower(start);
            var cache = LowerExtCache;
            if (cache.Count >= MaxCachedExts)
                cache.Clear();
            cache.TryAdd(raw.SequenceEqual(ext) ? ext : new String(raw), ext);
            return ext;
        }

        /// <summary>
        /// Build a cache key: key \n requestType \n accept \n method [\n lang] (a single allocation)
        /// </summary>
        [SkipLocalsInit]
        static String MakeCacheKey(String key, String requestType, String accept, String method, String lang)
        {
            accept ??= String.Empty;
            method ??= String.Empty;
            return String.Create(GetCacheKeyLength(key, requestType, accept, method, lang), (key, requestType, accept, method, lang), static (span, s) =>
                WriteCacheKey(span, s.key, s.requestType, s.accept, s.method, s.lang));
        }

        /// <summary>
        /// The length of a cache key (accept and method must not be null)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int GetCacheKeyLength(String key, String requestType, String accept, String method, String lang)
        {
            var len = key.Length + requestType.Length + accept.Length + method.Length + 3;
            if (lang != null)
                len += lang.Length + 1;
            return len;
        }

        /// <summary>
        /// Write a cache key: key \n requestType \n accept \n method [\n lang] (accept and method must not be null)
        /// </summary>
        static void WriteCacheKey(Span<Char> span, String key, String requestType, String accept, String method, String lang)
        {
            key.CopyTo(span);
            var p = key.Length;
            span[p++] = '\n';
            requestType.CopyTo(span.Slice(p));
            p += requestType.Length;
            span[p++] = '\n';
            accept.CopyTo(span.Slice(p));
            p += accept.Length;
            span[p++] = '\n';
            method.CopyTo(span.Slice(p));
            if (lang == null)
                return;
            p += method.Length;
            span[p++] = '\n';
            lang.CopyTo(span.Slice(p));
        }

        /// <summary>
        /// A request cache to look up a key (as chars) in: the global cache or a session cache.
        /// The lookups are generic over the (struct) implementations, so they are compiled per cache type (no interface calls).
        /// </summary>
        interface ICacheMap
        {
            /// <summary>
            /// Get the cache entry of a key
            /// </summary>
            /// <param name="key">The cache key</param>
            /// <param name="ce">The entry if found</param>
            /// <returns>True if found</returns>
            bool TryGetValue(ReadOnlySpan<Char> key, out HttpCacheEntry ce);
        }

        /// <summary>
        /// The global request cache (<see cref="Cache"/>)
        /// </summary>
        readonly struct GlobalCacheMap : ICacheMap
        {
            public GlobalCacheMap(LowAllocConcurrentDictionary<String, HttpCacheEntry> cache)
            {
                Cache = cache;
            }
            readonly LowAllocConcurrentDictionary<String, HttpCacheEntry> Cache;

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryGetValue(ReadOnlySpan<Char> key, out HttpCacheEntry ce)
            {
                var c = Cache;
                //  (ordinal string keys always have a span lookup)
                return c.TryGetAlternateLookup<ReadOnlySpan<Char>>(out var lookup)
                    ? lookup.TryGetValue(key, out ce)
                    : c.TryGetValue(new String(key), out ce);
            }
        }

        /// <summary>
        /// The cache of a session (<see cref="HttpSession.Cache"/>), null if the session has no cache yet (nothing is found, nothing is created by a lookup)
        /// </summary>
        readonly struct SessionCacheMap : ICacheMap
        {
            public SessionCacheMap(ConcurrentDictionary<String, HttpCacheEntry> cache)
            {
                Cache = cache;
            }
            readonly ConcurrentDictionary<String, HttpCacheEntry> Cache;

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryGetValue(ReadOnlySpan<Char> key, out HttpCacheEntry ce)
            {
                var c = Cache;
                if (c == null)
                {
                    ce = null;
                    return false;
                }
                //  (ordinal string keys always have a span lookup)
                return c.TryGetAlternateLookup<ReadOnlySpan<Char>>(out var lookup)
                    ? lookup.TryGetValue(key, out ce)
                    : c.TryGetValue(new String(key), out ce);
            }
        }

        /// <summary>
        /// Cache keys up to this length are built on the stack for a lookup
        /// </summary>
        const int MaxStackCacheKey = 1024;

        /// <summary>
        /// The same as cache.TryGetValue(MakeCacheKey(key, requestType, accept, method, lang), out ce), with the key built on the stack (or in a pooled buffer)
        /// </summary>
        [SkipLocalsInit]
        static bool TryGetCached<TCache>(TCache cache, String key, String requestType, String accept, String method, String lang, out HttpCacheEntry ce) where TCache : struct, ICacheMap
        {
            accept ??= String.Empty;
            method ??= String.Empty;
            var len = GetCacheKeyLength(key, requestType, accept, method, lang);
            if (len <= MaxStackCacheKey)
            {
                Span<Char> b = stackalloc Char[MaxStackCacheKey];
                WriteCacheKey(b, key, requestType, accept, method, lang);
                return cache.TryGetValue(b.Slice(0, len), out ce);
            }
            var rented = ArrayPool<Char>.Shared.Rent(len);
            try
            {
                WriteCacheKey(rented, key, requestType, accept, method, lang);
                return cache.TryGetValue(rented.AsSpan(0, len), out ce);
            }
            finally
            {
                ArrayPool<Char>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// The same as MakeCacheKey(String.Concat(url, "\r", apiAccept), requestType, accept, method, lang): the cache key of an API GET (see <see cref="ApiHttpEntry.GetCacheKey(HttpServerRequest)"/>) without the API key string
        /// </summary>
        static String MakeApiGetCacheKey(String url, String apiAccept, String requestType, String accept, String method, String lang)
        {
            accept ??= String.Empty;
            method ??= String.Empty;
            var keyLen = ApiHttpEntry.GetGetCacheKeyLength(url, apiAccept);
            return String.Create(keyLen + GetCacheKeyLength(String.Empty, requestType, accept, method, lang), (url, apiAccept, keyLen, requestType, accept, method, lang), static (span, s) =>
            {
                ApiHttpEntry.WriteGetCacheKey(span, s.url, s.apiAccept);
                WriteCacheKey(span.Slice(s.keyLen), String.Empty, s.requestType, s.accept, s.method, s.lang);
            });
        }

        /// <summary>
        /// Write the cache key of an API request: the key prepared by <see cref="ApiHttpEntry.PrepareCacheKey(HttpServerRequest)"/> (keyLen chars), then \n requestType \n accept \n method [\n lang] (accept and method must not be null)
        /// </summary>
        static void WriteApiCacheKey(Span<Char> span, ApiHttpEntry api, HttpServerRequest request, int keyLen, String requestType, String accept, String method, String lang)
        {
            api.WriteCacheKey(span.Slice(0, keyLen), request);
            WriteCacheKey(span.Slice(keyLen), String.Empty, requestType, accept, method, lang);
        }

        /// <summary>
        /// The same as <see cref="TryGetCached"/> with the key of <see cref="ApiHttpEntry.GetCacheKey(HttpServerRequest)"/>, without creating the API key or the cache key string.
        /// The key must have been prepared by <see cref="ApiHttpEntry.PrepareCacheKey(HttpServerRequest)"/> (keyLen chars, more than 0).
        /// Returns true for an entry that can be used (not expired and the same etag).
        /// cacheKey is the cache key string if it was created (the cache doesn't support span lookups, or a POST key that isn't a usable hit:
        /// a POST key contains the body that is released when the request is invoked, so it can't be written later when the response is saved), else null (see <see cref="MakeApiGetCacheKey"/>).
        /// </summary>
        [SkipLocalsInit]
        static bool TryGetCachedApi<TCache>(TCache cache, ApiHttpEntry api, HttpServerRequest request, int keyLen, String requestType, String accept, String method, String lang, long nowT, String etag, out HttpCacheEntry ce, out String cacheKey) where TCache : struct, ICacheMap
        {
            accept ??= String.Empty;
            method ??= String.Empty;
            var len = keyLen + GetCacheKeyLength(String.Empty, requestType, accept, method, lang);
            cacheKey = null;
            if (len <= MaxStackCacheKey)
            {
                Span<Char> b = stackalloc Char[MaxStackCacheKey];
                b = b.Slice(0, len);
                WriteApiCacheKey(b, api, request, keyLen, requestType, accept, method, lang);
                if (cache.TryGetValue(b, out ce) && (nowT < ce.Expires) && ce.ETag.FastEquals(etag))
                    return true;
                if (!api.IsGetCacheKey(request))
                    cacheKey = new String(b);
                return false;
            }
            var rented = ArrayPool<Char>.Shared.Rent(len);
            try
            {
                var r = rented.AsSpan(0, len);
                WriteApiCacheKey(r, api, request, keyLen, requestType, accept, method, lang);
                if (cache.TryGetValue(r, out ce) && (nowT < ce.Expires) && ce.ETag.FastEquals(etag))
                    return true;
                if (!api.IsGetCacheKey(request))
                    cacheKey = new String(r);
                return false;
            }
            finally
            {
                ArrayPool<Char>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Cache-Control header values, keyed by max age (the max ages are controlled by the handlers, so the set is small)
        /// </summary>
        static readonly LowAllocConcurrentDictionary<int, String> CacheControlValues = new(64);

        /// <summary>
        /// Max number of cached Cache-Control values, the cache is cleared when full
        /// </summary>
        const int MaxCachedCacheControlValues = 256;

        /// <summary>
        /// Get the Cache-Control header value for a client cache duration
        /// </summary>
        /// <param name="maxAge">Duration in seconds, zero or negative for no caching</param>
        static String GetCacheControl(int maxAge)
        {
            if (maxAge <= 0)
                return "no-cache";
            var c = CacheControlValues;
            if (c.TryGetValue(maxAge, out var v))
                return v;
            v = String.Concat("max-age=", maxAge.ToString(CultureInfo.InvariantCulture));
            if (c.Count >= MaxCachedCacheControlValues)
                c.Clear();
            c.TryAdd(maxAge, v);
            return v;
        }

        /// <summary>
        /// Handle a request (the main entry point used by the listener implementations), see the class remarks for the pipeline.
        /// Exceptions thrown by the handler while producing the response are turned into error responses (500, or the code of an <see cref="HttpResponseException"/>, with the exception message as text, sensitive information removed using <see cref="ExceptionExt.SafeMessage"/>).
        /// </summary>
        /// <param name="data">The request</param>
        /// <returns>A task that completes when the response has been written</returns>
        /// <remarks>Exceptions thrown while resolving the handler (by a module) propagate to the caller.</remarks>
        public async Task Handle(HttpServerRequest data)
        {
            await HandleCore(data).ConfigureAwait(false);
            //  Error responses (ex: scanning for API's) are tracked per client address, and delayed
            if (Intrusions != null)
                await TrackIntrusion(data).ConfigureAwait(false);
        }

        /// <summary>
        /// Create the text template of a file: only server defined variables (and the generated translation variables) are replaced,
        /// other "${...}" tokens (ex: javascript template literals) are kept as is.
        /// </summary>
        /// <remarks>
        /// A separate method: as a lambda inside <see cref="HandleCore"/> its closure (this + the variable names) was allocated for every request,
        /// not only when a template is created.
        /// </remarks>
        TextTemplate CreateTextTemplate(String text, LanguageTemplate langTemplate)
        {
            var langVarNames = langTemplate == null ? null : ReadOnlyData.Set(StringComparer.Ordinal, langTemplate.Vars.Select(x => x.VarName));
            return new TextTemplate(text, "${", "}", name => IsTemplateVariable(name) || (langVarNames?.Contains(name) ?? false));
        }

        async Task HandleCore(HttpServerRequest data)
        {
            RequestStats.Add(data.ReqContentLength);
            var rateLimiter = ServerLimits;
            if ((rateLimiter != null) && (await HandleLimit(data, rateLimiter).ConfigureAwait(false)))
                return;
            if (HaveRawModules && await HandleRaw(data).ConfigureAwait(false))
                return;
            var sessionTask = GetSession(data);
            using var session = sessionTask.IsCompleted ? sessionTask.GetAwaiter().GetResult() : (await sessionTask.ConfigureAwait(false));
            if (session == null)
            {
                //  A banned address without a session (no session is created for it), see the probe trap
                await HandleBanned(data).ConfigureAwait(false);
                return;
            }
            session.IncRequestCounter();
            data.Init(session);
            //  A session that probed is banned (one read per request)
            var bannedUntil = session.BannedUntilTicks;
            if (bannedUntil != 0)
            {
                if (bannedUntil > DateTime.UtcNow.Ticks)
                {
                    await HandleBanned(data).ConfigureAwait(false);
                    return;
                }
                session.BannedUntil = null;
            }
            //  A sign in older than MaxSignInHours ends (the request goes on as an anonymous one)
            if (MaxSignInTicks > 0)
                ExpireSignIn(session, CoarseClock.UtcNowTicks);
            rateLimiter = session.RateLimiter;
            if ((rateLimiter != null) && (await HandleLimit(data, rateLimiter).ConfigureAwait(false)))
                return;
            if (ExternalRootUri == null)
            {
                ExternalRootUriFromRequest = true;
                ExternalRootUri = data.Prefix;
            }
            //  Handle forced end points (internal end points that can't be overridden)
            data.SetResStatusCode(200);
            //  Who may show the responses in a frame (clickjacking protection, see HttpServerBaseParams.FrameAncestors)
            var fa = FrameAncestorsCsp;
            SetPolicyHeaders(data, fa);
            if (fa != null)
            {
                var xfo = FrameOptions;
                if (xfo != null)
                    data.SetResHeader("X-Frame-Options", xfo);
            }
            foreach (var h in SecurityHeaders)
                data.SetResHeader(h.Key, h.Value);
            var hsts = Hsts;
            if ((hsts != null) && data.IsHttps && IsHstsHost(data.Prefix))
                data.SetResHeader("Strict-Transport-Security", hsts);
            var localUrl = data.LocalUrl;
            if (ForcedEndPoints.TryGetValue(localUrl, out var fep))
            {
                var fepLimits = fep.Limits;
                if ((fepLimits != null) && await HandleEndPointLimits(data, fepLimits).ConfigureAwait(false))
                    return;
                var epTask = fep.Handler(data, session);
                if (!epTask.IsCompleted)
                    await epTask.ConfigureAwait(false);
                return;
            }
            //  Handle redirects
            var redirectFrom = RedirectSearch.StartsWithAny(localUrl);
            if (redirectFrom != null)
                if (HandleRedirect(redirectFrom, localUrl, data))
                    return;
            //  Get module handler
            bool isHead = data.IsHead;
            if (isHead && AllowAuthorizationAuth)
                data.SetResHeader("Access-Control-Allow-Headers", "Authorization");
            var url = data.Url;
            IHttpRequestHandler t = null;
            try
            {
                t = await GetHandler(data).ConfigureAwait(false);
            }
            catch (NoUserLoggedInException)
            {
                if (await HandleAuth(Array.Empty<String>(), data, session, localUrl, url, isHead).ConfigureAwait(false))
                    return;
                throw;
            }
            catch (UserNotAllowedException)
            {
                //  Signed in (or anonymous) but without the required tokens: forbidden (not a server error), with the reason
                await SetReason(data, 403, NotAllowedReason, DeniedRole).ConfigureAwait(false);
                return;
            }
            if (t == null)
            {
                //  Optional end points (internal end points that can be overridden)
                if (OptionalEndPoints.TryGetValue(localUrl, out var oep))
                {
                    var oepLimits = oep.Limits;
                    if ((oepLimits != null) && await HandleEndPointLimits(data, oepLimits).ConfigureAwait(false))
                        return;
                    var epTask = oep.Handler(data, session);
                    t = epTask.IsCompleted ? epTask.GetAwaiter().GetResult() : await epTask.ConfigureAwait(false);
                }
                if (t == null)
                {
                    //  No handler found!
                    await Set404(data).ConfigureAwait(false);
                    return;
                }
            }
            if (t == HttpServerTools.AlreadyHandled)
                return;
            var newData = t.Redirected;
            using var _ = newData as IDisposable;
            data = newData ?? data;
            //  Rate limiting (per address first: a single abusive client is rejected before it uses the shared service budget)
            rateLimiter = t.IpRateLimiter(data);
            if ((rateLimiter != null) && (await HandleLimit(data, rateLimiter).ConfigureAwait(false)))
                return;
            rateLimiter = t.ServiceRateLimiter;
            if (rateLimiter != null)
                if ((rateLimiter != null) && (await HandleLimit(data, rateLimiter).ConfigureAwait(false)))
                    return;
            rateLimiter = t.SessionRateLimiter(session);
            if ((rateLimiter != null) && (await HandleLimit(data, rateLimiter).ConfigureAwait(false)))
                return;
            //  Key API's (audited, or with WebApiIntrusionTrack) are tracked per client address
            var intrusions = Intrusions;
            if ((intrusions != null) && (t is ApiHttpEntry intrusionApi))
            {
                var track = intrusionApi.IntrusionTrack ?? intrusions.TrackAuditedApis;
                if (track)
                {
                    var delay = intrusions.OnApi(data, localUrl);
                    if (!delay.IsCompleted)
                        await delay.ConfigureAwait(false);
                }
            }
#if DEBUG
            //using var ___ = await DebugLock.Lock().ConfigureAwait(false); // Enabled this line to handle one request at a time
#endif//DEBUG

            var lang = session.Language ?? "";
            var translator = Translator;
            var haveTranslator = translator != null;
            try
            {
                //  Auth required
                var auth = t.Auth;
                if (auth != null)
                    if (await HandleAuth(auth, data, session, localUrl, url, isHead, t is ApiHttpEntry).ConfigureAwait(false))
                        return;
                //  Cross site request forgery: an api call of a signed in session from another site (see HttpServerBaseParams.CsrfProtection)
                if ((t is ApiHttpEntry) && IsCrossSiteRequest(data, session))
                {
                    await RefuseCrossSite(data).ConfigureAwait(false);
                    return;
                }
                using var __ = TrackHandle(t.Name);
                var etag = t.GetEtag(out bool useAsync, data);
                var ee = data.Etag;
                if (ee != null)
                    etag = etag == null ? ee : String.Concat(etag, '_', ee);
                var rcd = data.RequestCacheDuration ?? t.RequestCacheDuration;

                //  Get template and prevent caching for dynamic templates 
                var extPos = localUrl.LastIndexOf('.');
                var ext = extPos < 0 ? "" : GetLowerExt(localUrl, extPos + 1);

                //  Auto translation based on file extensions (todo: use mime instead?)
                LanguageTemplate.ExtBuilders.TryGetValue(ext, out var langTemplateBuilder);
                var isLanguageTemplate = langTemplateBuilder != null;
                bool useLanguageCache = t.IsLocalized || isLanguageTemplate;
                Temp textTemplate = null;
                TextTemplate cachedTemplate = null;
                LanguageTemplate langTemplate = null;
                bool isDynamicTemplate = false;
                bool createTemplate = false;
                bool createTranslation = false;
                var qs = data.QueryStringStart;
                if (etag != null) 
                {
                    var prevLm = etag;
                    var prevRcd = rcd;
                    if (isLanguageTemplate)
                        etag = String.Concat(etag, ' ', lang);
                    var allowVarTemplate = t.AllowTemplates;
                    if (isLanguageTemplate || allowVarTemplate)
                    {
                        textTemplate = GetTextTemplate(localUrl, allowVarTemplate, isLanguageTemplate);
                        if (textTemplate != null)
                        {
                            cachedTemplate = textTemplate.Get(out createTemplate, out createTranslation, out isDynamicTemplate, out langTemplate, etag, lang);
                            if (cachedTemplate != null) 
                            {
                                if (isDynamicTemplate)
                                {
                                    etag = null;
                                    rcd = 0;
                                }
                            }
                            if (qs > 0)
                            {
                                if (data.Url.FastSubEquals(qs, "raw"))
                                {
                                    if (session.IsValid(AuthTools.DevAuth))
                                    {
                                        textTemplate = null;
                                        cachedTemplate = null;
                                        etag = prevLm;
                                        rcd = prevRcd;
                                        useLanguageCache = false;
                                        createTemplate = false;
                                        createTranslation = false;
                                    }
                                }
                            }
                        }
                    }
                }
                //  Handle 304's
                if (etag != null)
                {
                    if (etag.FastEquals(data.IfNoneMatch))
                    {
                        data.SetResStatusCode(304);
                        return;
                    }
                }
                //  Handle cached requests
                //  The parts of the cache key (the key string is only created when a response is saved, a lookup builds it on the stack)
                String cacheKeyPart = null;
                String cacheKeyType = null;
                String cacheKeyAccept = null;
                String cacheKeyMethod = null;
                String cacheKeyLang = null;
                //  API entries: the complete cache key if it was created by the lookup, or the Accept header part of an API GET key (url \r accept)
                String cacheKeyFull = null;
                String cacheKeyApiAccept = null;
                bool cacheKeyApiGet = false;
                //  True if the response is cached in the session (else in the global cache). The session cache is only created when something is saved.
                bool sessionCache = false;
                //  The time is only used by the request cache (rcd is never changed from 0 to non zero below)
                DateTime now = default;
                long nowT = 0;
                if (rcd != 0)
                {
                    now = CoarseClock.UtcNow;     //  (expiry and last use of cache entries: a coarse clock is enough)
                    nowT = now.Ticks;
                    sessionCache = (rcd < 0) || isDynamicTemplate;
                    if (rcd < 0)
                        rcd = -rcd;
                    bool haveKey;
                    bool useCached = false;
                    HttpCacheEntry ce = null;
                    if (t is ApiHttpEntry apiEntry)
                    {
                        //  API entries write their key into the lookup buffer (no key strings on a hit), the same text as GetCacheKey
                        var keyLenTask = apiEntry.PrepareCacheKey(data);
                        var apiKeyLen = keyLenTask.IsCompletedSuccessfully ? keyLenTask.Result : await keyLenTask.ConfigureAwait(false);
                        haveKey = apiKeyLen > 0;
                        if (haveKey)
                        {
                            CacheTotal.Increment();
                            cacheKeyType = data.GetType().Name;
                            cacheKeyAccept = data.AcceptEncoding;
                            cacheKeyMethod = data.Method;
                            cacheKeyLang = (useLanguageCache && haveTranslator) ? lang : null;
                            //  The cache key doesn't include the etag, so an entry created from an older version of the source must not be served (it's replaced below)
                            useCached = sessionCache
                                ? TryGetCachedApi(new SessionCacheMap(session.Cache), apiEntry, data, apiKeyLen, cacheKeyType, cacheKeyAccept, cacheKeyMethod, cacheKeyLang, nowT, etag, out ce, out cacheKeyFull)
                                : TryGetCachedApi(new GlobalCacheMap(Cache), apiEntry, data, apiKeyLen, cacheKeyType, cacheKeyAccept, cacheKeyMethod, cacheKeyLang, nowT, etag, out ce, out cacheKeyFull);
                            if (!useCached && (cacheKeyFull == null))
                            {
                                //  A GET key (url \r accept) is written again when the response is saved
                                cacheKeyPart = data.Url;
                                cacheKeyApiAccept = data.ApiAccept;
                                cacheKeyApiGet = true;
                            }
                        }
                    }
                    else
                    {
                        var keyTask = t.GetCacheKey(data);
                        var key = (keyTask.IsCompletedSuccessfully ? keyTask.Result : await keyTask.ConfigureAwait(false)) ?? url;
                        haveKey = key.Length > 0;
                        if (haveKey)
                        {
                            CacheTotal.Increment();
                            cacheKeyPart = key;
                            cacheKeyType = data.GetType().Name;
                            cacheKeyAccept = data.AcceptEncoding;
                            cacheKeyMethod = data.Method;
                            cacheKeyLang = (useLanguageCache && haveTranslator) ? lang : null;
                            //  The cache key doesn't include the etag, so an entry created from an older version of the source must not be served (it's replaced below)
                            useCached = (sessionCache
                                    ? TryGetCached(new SessionCacheMap(session.Cache), key, cacheKeyType, cacheKeyAccept, cacheKeyMethod, cacheKeyLang, out ce)
                                    : TryGetCached(new GlobalCacheMap(Cache), key, cacheKeyType, cacheKeyAccept, cacheKeyMethod, cacheKeyLang, out ce))
                                && (nowT < ce.Expires) && ce.ETag.FastEquals(etag);
                        }
                    }
                    if (useCached)
                    {
                        //  A time stamp for the eviction (no locked exchange needed). The coarse clock changes every ~16 ms: only a changed time is written,
                        //  so parallel hits of an entry don't take the cache line that they all read (status, headers, data)
                        if (Volatile.Read(ref ce.LastUsed) != nowT)
                            Volatile.Write(ref ce.LastUsed, nowT);
                        using (TrackSendCached.Track())
                            await ce.SendCached(data, isHead).ConfigureAwait(false);
                        CacheHit.Increment();
                        return;
                    }
                    if (!haveKey)
                    {
                        //  An empty key means "don't cache" (ex: a POST body over 4096 bytes): no in memory compression (at Best level) and no cache entry under "" (modpass-1)
                        rcd = 0;
                    }
                }
                var output = data.OutputStream;
                var ccd = data.ClientCacheDuration ?? t.ClientCacheDuration;
                var dec = t.Decoder;


                //  Handle cached templates
                bool haveTemplate = cachedTemplate != null;
                IReadOnlyDictionary<String, String> vars = null;
                IReadOnlyDictionary<String, String> langVars = null;
                if (langTemplate != null)
                {
                    if (haveTemplate)
                        vars = GetRequestVars(true, data);
                    //  The translations are cached per language, the variables inside of them are substituted per request
                    langVars = await GetLangVars(langTemplate, cachedTemplate, lang, vars).ConfigureAwait(false);
                }
                //  Set mime unless it's already set
                var mime = data.GetResMime();
                var orgMime = mime;
                if (mime == null)
                    if (ext.Length > 0)
                        mime = MimeTypeMap.GetMimeType(ext).Item1;
                //  Handle mime transformers
                if (!t.IsDynamic)
                {
                    if ((mime != null) && (etag != null))
                    {
                        var trans = Transformers;
                        var mimeFirst = mime.SplitFirst(';', true);
                        if (trans.TryGetValue(mimeFirst, out var chain) || trans.TryGetValue(ext, out chain))
                        {
                            if (!data.Url.FastSubEquals(qs, "raw"))
                            {
                                var transformers = chain.Transformers;
                                var transformerLen = transformers.Length;
                                HttpRequestTransformerState state = null;
                                for (int transformerIndex = 0; transformerIndex < transformerLen; ++transformerIndex)
                                {
                                    try
                                    {
                                        state = state ?? new HttpRequestTransformerState(data, etag, mime, t, useAsync, ext);
                                        if (await transformers[transformerIndex](state).ConfigureAwait(false))
                                        {
                                            mime = state.Mime;
                                            t = state.Handler;
                                            useAsync = state.UseAsync;
                                            dec = t.Decoder;
                                            state = null;
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        TransformExceptions.OnException(ex);
                                    }
                                }
                            }
                        }
                    }
                }
                if ((mime != null) && (!mime.FastEquals(orgMime)))
                    data.SetResMime(mime);

                //  An api response that isn't stored in the request cache may be serialized into a pooled buffer (returned when i is disposed, after the response was written).
                //  rcd is never changed from 0 to non zero below.
                if ((rcd == 0) && (t is ApiHttpEntry))
                    data.ApiPooledEntry = (ApiHttpEntry)t;
                HttpRequestData handlerData;
                if (useAsync)
                {
                    if (t is ApiHttpEntry apiCall)
                    {
                        //  The same as t.GetAsync(data), with the invoker awaited here: one waiting method less (an object less) when the API method, or the read of its input, is pending
                        using (apiCall.StartInvoke(data, out var invoker))
                            handlerData = ApiHttpEntry.ToData(await invoker.Run(apiCall, data).ConfigureAwait(false), data);
                    }
                    else
                    {
                        handlerData = await t.GetAsync(data).ConfigureAwait(false);
                    }
                }
                else
                {
                    handlerData = t.Get(data);
                }
                using var i = handlerData;
                { 
                    if (haveTemplate)
                    {
                        dec = null;
                        var tvars = vars ?? GetRequestVars(isDynamicTemplate || isLanguageTemplate, data);
                        //  A response that isn't stored in the request cache is rendered into a pooled buffer (returned when i is disposed, after the response was written)
                        if ((rcd == 0) && i.CanTakeRented)
                        {
                            var mem = ApplyTemplateRented(cachedTemplate, tvars, langVars, out var rented);
                            i.ChangeMemRented(mem, rented);
                        }
                        else
                        {
                            i.ChangeMem(ApplyTemplate(cachedTemplate, tvars, langVars));
                        }
                    }

                    //  Get data (stream or memory)
                    /*using (var i =
                        useStream
                        ?
                        new Input(
                            useAsync
                            ?
                            (await t.GetStreamAsync(data).ConfigureAwait(false))
                            :
                            (haveTemplate 
                            ? ApplyTemplate(cachedTemplate, vars ?? GetRequestVars(isDynamicTemplate || isLanguageTemplate, data), langVars) : t.GetStream(data))
                            )
                        :
                        new Input(
                            useAsync
                            ?
                            (await t.GetDataAsync(data).ConfigureAwait(false))
                            :
                            t.GetData(data)
                            )
                        )
                    {*/
                    //  Create (and apply text template)
                    if (createTemplate)
                    {
                        if (textTemplate != null)
                        {
                            var ds = i.Stream;
                            using var dsMem = ds != null ? await ds.ReadAllUnmanagedMemoryAsync(true).ConfigureAwait(false) : null;
                            var fileData = dsMem?.Memory ?? i.Mem;
                            var preDecData = fileData;
                            IUnmanagedReadOnlyMemory<Byte> compMem = null;
                            if (dec != null)
                            {
                                compMem = dec.GetUnmanagedDecompressed(fileData.Span);
                                fileData = compMem.Memory;
                            }
                            using (compMem)
                            {
                                var text = Encoding.UTF8.GetString(fileData.Span);
                                if (isLanguageTemplate)
                                {
                                    langTemplate = langTemplateBuilder(text, haveTranslator, false); // TODO: Build 2 templates ans use different depending on allowing browser translation
                                    text = langTemplate.Text;
                                }
                                cachedTemplate = CreateTextTemplate(text, langTemplate);
                                if (cachedTemplate.HaveVars)
                                {
                                    //  Translated texts may contain dynamic variables (ex: "Welcome ${#Session.NickName}" inserted as "${#Vr1}"), the output of such a template depends on the request too
                                    isDynamicTemplate = IsDynamic(cachedTemplate) || HaveDynamicTranslationVars(langTemplate);
                                    vars = vars ?? GetRequestVars(isDynamicTemplate || isLanguageTemplate, data);
                                    langVars = langVars ?? (langTemplate == null ? null : await GetLangVars(langTemplate, cachedTemplate, lang, vars).ConfigureAwait(false));
                                    dec = null;
                                    textTemplate.Set(cachedTemplate, isDynamicTemplate, etag, langTemplate, lang);
                                    i.ChangeMem(ApplyTemplate(cachedTemplate, vars, langVars));
                                }
                                else
                                {
                                    textTemplate.Set(null, false, etag, null, null);
                                    i.ChangeMem(preDecData);
                                }
                            }
                        }
                    }else
                    {
                        if (createTranslation)
                        {
                            if (cachedTemplate.HaveVars)
                            {
                                vars = vars ?? GetRequestVars(isDynamicTemplate || isLanguageTemplate, data);
                                langVars = langVars ?? (langTemplate == null ? null : await GetLangVars(langTemplate, cachedTemplate, lang, vars).ConfigureAwait(false));
                                dec = null;
                                textTemplate.SetLangLm(etag, lang);
                                i.ChangeMem(ApplyTemplate(cachedTemplate, vars, langVars));
                            }
                            else
                            {
                                textTemplate.SetLangLm(etag, lang); // Should never reach this!?
                            }
                        }
                    }
                    if (etag != null)
                        data.SetResHeader("ETag", etag);
                    //data.SetResHeader("Last-Modified", lm);
                    //data.SetResHeader("Date", null);
                    if (isDynamicTemplate)
                        if (ccd > 1)
                            ccd = 1;
                    data.SetResHeader("Cache-Control", GetCacheControl(ccd));
                    //  A dynamic response (an api) can depend on the session language: the client sends the page language (X-Sw-Lang, core/net.js)
                    //  and the browser keeps one cached copy per language, so a language change doesn't show cached texts of the old language
                    if ((ccd > 0) && t.IsDynamic)
                        data.SetResHeader("Vary", "X-Sw-Lang");

                    //  Determine compression
                    var acc = data.AcceptEncoding;
                    //  The accepted encoders are only parsed / looked up when needed (the encoder choice is cached per Accept-Encoding value)
                    var comp = data.DisableResCompression ? null : t.Compression?.GetEncoder(acc, data);
                    data.CompEncoder = comp;
                    //  Handle pre-compressed data (use directly or decompress)
                    if (dec != null)
                    {
                        var acceptedEncoders = data.AcceptedEncoders;
                        //  If encoded as gzip..
                        if (dec.HttpCode.FastEquals("gzip"))
                        {
                            // ..and accept deflate
                            if (acceptedEncoders.Contains("deflate"))
                            {
                                //  Use gzip => deflate (this doesn't copy any data)
                                if (GZipToDeflate(i))
                                {
                                    data.SetResHeader("Content-Encoding", "deflate");
                                    //  No compression / caching required since we use the source data directly
                                    dec = null;
                                    comp = null;
                                    rcd = 0;
                                }
                            }
                        }
                        if (dec != null)
                        {
                            //  ..and we can send it as is, do it (and skip any caching)
                            if (acceptedEncoders.Contains(dec.HttpCode))
                            {
                                data.SetResHeader("Content-Encoding", dec.HttpCode);
                                //  No compression / caching required
                                dec = null;
                                comp = null;
                                rcd = 0;
                            }
                        }
                        //  If we have to decompress the input
                        if (dec != null)
                        {
                            if ((comp != null) || (rcd > 0))
                            {
                                //  Decompress to memory if we need to cache or compress
                                await Decompress(dec, i).ConfigureAwait(false);
                            }
                            else
                            {
                                //  Decompress to output directly if we shouldn't cache or compress
                                using (TrackDecompress.Track())
                                    await Decompress(dec, i, data.OutputStream).ConfigureAwait(false);
                                return;
                            }
                        }
                    }

                    //  Parse range header
                    var range = data.GetReqHeader("Range");
                    bool haveRange = false;
                    long skip = 0;
                    long limit = -1;
                    if (range != null)
                    { 
                        haveRange = ParseRange(range, ref skip, ref limit);
                        if (!haveRange)
                        {
                            data.SetResHeader("Accept-Ranges", "bytes");
                            data.SetResStatusCode(416);
                            return;
                        }
                    }

                    //  Tiny responses with a known length are sent uncompressed (pre-compressed data is already decompressed here)
                    if (comp != null)
                    {
                        var minComp = MinCompressSize;
                        if (minComp > 0)
                        {
                            var cs = i.Stream;
                            if (cs == null)
                            {
                                if (i.Mem.Length < minComp)
                                    comp = null;
                            }
                            else
                            {
                                if (cs.CanSeek && ((cs.Length - cs.Position) < minComp))
                                    comp = null;
                            }
                        }
                    }

                    //  Apply compression
                    if (comp != null)
                    {
                        if ((rcd > 0) && (limit < 0) && (skip == 0))
                        {
                            //  Compress to memory if we need to cache
                            var compType = await Compress(comp.Item1, rcd >= 5 ? CompEncoderLevels.Best : comp.Item2, i).ConfigureAwait(false);
                            if (compType != null)
                                data.SetResHeader("Content-Encoding", compType);
                        }
                        else
                        {
                            if (isHead)
                                return;
                            //  Compress to output directly if we shouldn't cache
                            var encoder = comp.Item1;
                            data.SetResHeader("Content-Encoding", encoder.HttpCode);
                            using (TrackCompress.Track())
                                await CompressToOutput(encoder, comp.Item2, i, data, session.Uid).ConfigureAwait(false);
                            return;
                        }
                    }

                    //  Cache (mapped / shared memory is never stored, see SaveToCache: no key and no save for it)
                    if ((rcd > 0) && ((i.Stream != null) || !i.IsMapped))
                        await SaveToCache(sessionCache ? session.SaveCache : null,
                            cacheKeyFull ?? (cacheKeyApiGet
                                ? MakeApiGetCacheKey(cacheKeyPart, cacheKeyApiAccept, cacheKeyType, cacheKeyAccept, cacheKeyMethod, cacheKeyLang)
                                : MakeCacheKey(cacheKeyPart, cacheKeyType, cacheKeyAccept, cacheKeyMethod, cacheKeyLang)),
                            now.AddSeconds(rcd), nowT, etag, i, data, data.LocalUrl).ConfigureAwait(false);

                    //  Get length
                    var s = i.Stream;
                    long length = -1;
                    if (s != null)
                    {
                        if (s.CanSeek)
                            length = s.Length - s.Position;
                    }
                    else
                    {
                        length = i.Mem.Length;
                    }

                    //  Write range headers
                    if (haveRange)
                    {
                        if (length < 0)
                        {
                            data.SetResHeader("Accept-Ranges", "none");
                            data.SetResStatusCode(416);
                            return;
                        }
                        if (limit < 0)
                        {
                            data.SetResHeader("Content-Range", "bytes " + skip + "-" + (length - 1) + "/" + length);
                        }
                        else
                        {
                            if ((skip + limit) > length)
                            {
                                data.SetResStatusCode(416);
                                return;
                            }
                            data.SetResHeader("Content-Range", "bytes " + skip + "-" + (skip + limit - 1) + "/" + length);
                        }
                        data.SetResStatusCode(206);
                    }
                    if (isHead)
                    {
                        if (length >= 0)
                        {
                            length -= skip;
                            if (length < 0)
                                length = 0;
                            if ((limit >= 0) && (length > limit))
                                length = limit;
                            data.SetResContentLength(length);
                        }
                        return;
                    }
                    //  Write final
                    //var output = res.OutputStream;
                    if (s != null)
                    {
                        //  Stream to stream
                        if (s.CanSeek)
                        {
                            if (skip > length)
                                skip = length;
                            if (skip > 0)
                            {
                                length -= skip;
                                s.Position += skip;
                            }
                            if (limit >= 0)
                            {
                                if (limit < length)
                                    length = limit;
                                else
                                    limit = length;
                            }
                            data.SetResContentLength(length);
                        }
                        else
                        {
                            var buf = Dummy;
                            var blen = buf.Length;
                            while (skip > 0)
                            {
                                var take = skip;
                                if (take > blen)
                                    take = blen;
                                var n = await s.ReadAsync(buf, 0, (int)take).ConfigureAwait(false);
                                if (n <= 0)
                                    break;
                                skip -= n;
                            }
                        }
                        if (limit >= 0)
                        {
                            const int bufferSize = 81920;
                            byte[] buffer = ArrayPoolStream.Rent(bufferSize);
                            try
                            {
                                long read = 0;
                                while (read < limit)
                                {
                                    var take = limit - read;
                                    if (take > bufferSize)
                                        take = bufferSize;
                                    var n = await s.ReadAsync(buffer, 0, (int)take).ConfigureAwait(false);
                                    if (n <= 0)
                                        break;
                                    read += n;
                                    await output.WriteAsync(buffer, 0, n).ConfigureAwait(false);
                                }
                            }
                            finally
                            {
                                ArrayPoolStream.Return(buffer);
                            }
                        }
                        else
                        {
                            await s.CopyToAsync(output).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        //  Memory to stream
                        var b = i.Mem;
                        var len = b.Length;
                        if (skip > 0)
                        {
                            if (skip > len)
                                skip = len;
                            len -= (int)skip;
                            b = b.Slice((int)skip, len);
                        }
                        if (limit >= 0)
                        {
                            if (limit < len)
                            {
                                len = (int)limit;
                                b = b.Slice(0, len);
                            }
                        }
                        data.SetResContentLength(len);
                        if (!b.IsEmpty)
                            await output.WriteAsync(b).ConfigureAwait(false);
                    }
                }

            }
            catch (Exception ex)
            {
                await OnException(ex, data).ConfigureAwait(false);
            }
        }


        static bool ParseRange(String range, ref long skip, ref long limit)
        {
            var key = range.SplitFirst('=', out var value, true);
            if (value == null)
                return false;
            var rangeT = key.FastToLower();
            if (!rangeT.FastEquals("bytes"))
                return false;
            var start = value.SplitFirst('-', out var end, false);
            if (!long.TryParse(start, out var rangeStart))
                return false;
            if (rangeStart < 0)
                return false;
            if (end != null)
            {
                if (end.Length > 0)
                {
                    if (!long.TryParse(end, out var rangeEnd))
                        return false;
                    var rangeLen = rangeEnd - rangeStart + 1;
                    if (rangeLen < 0)
                        return false;
                    skip = rangeStart;
                    limit = rangeLen;
                    return true;
                }
            }
            skip = rangeStart;
            return true;
        }

        async Task OnException(Exception ex, HttpServerRequest data)
        {
            //  The client closed the connection (aborted fetch, closed tab, lost network): not a failure of the server
            if (IsClientGone(ex))
            {
                OnClientGone(ex, data?.Url);
                return;
            }
            var le = ListenerExceptionType;
            if ((le != null) && (le.IsAssignableFrom(ex.GetType())))
            {
                ListenerExceptions.OnException(ex);
            }
            else
            {
                bool isHead = data.IsHead;
                var session = data.Session;
                var translator = session == null ? null : data.Translator;
                var re = ex as HttpResponseException;
                String denied = null;
                //  Auth refusals thrown by a handler (ex: an API that checks per item access) are 401 / 403, not server errors
                if (re == null)
                {
                    if (ex is UserNotAllowedException)
                    {
                        re = new HttpResponseException(403, NotAllowedReason);
                        denied = DeniedRole;
                    }
                    else if (ex is NoUserLoggedInException)
                    {
                        re = new HttpResponseException(401, SignInReason);
                        denied = DeniedSignIn;
                    }
                    //  A refusal (user mistake or changed state) declared by the exception type: its status, and its message as the reason
                    else if ((ex is IHttpRefusal hr) && (hr.ResponseCode >= 400) && (hr.ResponseCode < 500))
                        re = new HttpResponseException(hr.ResponseCode, ex.Message) { Outcome = hr.Outcome };
                }
                if (re != null)
                {
                    data.SetResStatusCode(re.ResponseCode);
                    await IntrusionError(data, re.ResponseCode).ConfigureAwait(false);
                    //  A text written for people: the client shows it as the reason (instead of a generic sentence for the status)
                    if (re.IsReason)
                        data.SetResHeader(ReasonHeader, "1");
                    if (denied != null)
                        data.SetResHeader(DeniedHeader, denied);
                    //  What the refusal means (AlreadyDone / Refused / Gone / Denied): said by the server, never guessed by the client from the status
                    SetOutcome(data, re.ResponseCode, re.Outcome, denied);
                    if (!isHead)
                    {
                        //  The message is intended for the client, normal messages are unchanged by SafeMessage
                        var text = re.SafeMessage();
                        var tr = re.Translate;
                        if ((translator != null) && (tr != null))
                            text = await translator.TranslateSafe(text, session.Language, tr, "This is an exception message thrown by a web server, the value at the end in the enclosing [ ] are the error code, keep as is", TranslationEffort.Medium, TranslationCacheRetention.Short).ConfigureAwait(false);
                        data.SetResText(text);
                    }
                }
                else
                {
                    HandlerExceptions.OnException(ex);
#if DEBUG
                    Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Handler for \"{data.Url}\" failed!", ex);
#endif//DEBUG
                    data.SetResStatusCode(500);
                    //  Sensitive information (paths, connection strings, private ips, sql etc) is removed from the message
                    if (!isHead)
                        data.SetResText(await translator.TranslateSafe(ex.SafeMessage() + " [500]", session?.Language, "en", "This is an exception message thrown by a web server", TranslationEffort.Medium, TranslationCacheRetention.Short).ConfigureAwait(false));
                }
            }

        }

        #region Cert

        /// <summary>
        /// Called whenever a new certificate have been found.
        /// Implementations should do whatever necessary for the new certificate to take effect.
        /// </summary>
        /// <param name="cert">Certificate provider</param>
        /// <param name="pre">The prefix</param>
        /// <returns></returns>
        protected abstract Task<bool> OnNewCert(ICertificateProvider cert, String pre);

        readonly int CertRetryMinutes;
        /// <summary>
        /// Number of minutes to wait before retrying to get a certificate if it failed during start up.
        /// </summary>
        protected readonly int FirstCertRetryMinutes;


        /// <summary>
        /// The thumb print of the bound certificate, implementations should set this (<see cref="SwitchCert"/> skips rebinding if the new certificate has the same thumb print).
        /// </summary>
        protected String CurrentCertThumbPrint;

        /// <summary>
        /// Call to initiate a certificate switch: gets the certificate and calls <see cref="OnNewCert"/> if the thumb print changed.
        /// If getting the certificate fails a retry is scheduled (after CertRetryMinutes).
        /// </summary>
        /// <param name="cert">Certificate provider</param>
        /// <param name="pre">The prefix</param>
        /// <returns>A task that completes when done (exceptions are logged, not thrown)</returns>
        protected async Task SwitchCert(ICertificateProvider cert, String pre)
        {
            var msg = Msg;
            try
            {
                var newCert = await cert.GetCert().ConfigureAwait(false);
                var newThumb = newCert.Thumbprint;
                if (CurrentCertThumbPrint.FastEquals(newThumb))
                    return;
                //CurrentCertThumbPrint = newThumb;
            }
            catch (Exception ex)
            {
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to get certificate for {pre.ToQuoted()}, continue to use current", ex);
                var retry = DateTime.UtcNow.AddMinutes(CertRetryMinutes);
                msg?.AddMessage(MessageLevels.Info, $"{Prefix}Will try to get new certificate at {retry.ToString("o")}");
                Scheduler.AddTask(retry, () => SwitchCert(cert, pre), "Retry cert " + pre.ToQuoted());
                return;
            }

            try
            {
                var ok = await OnNewCert(cert, pre).ConfigureAwait(false);
                if (ok)
                    msg?.AddMessage(MessageLevels.Info, $"{Prefix}Rebound certificate for {pre.ToQuoted()}");
            }
            catch (Exception ex)
            {
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Certificate binding failure for {pre.ToQuoted()}", ex);
            }
        }

        /// <summary>
        /// Call this whenever a certificate has been changed, starts a certificate switch in the background (see <see cref="SwitchCert"/>).
        /// </summary>
        /// <param name="cert">Certificate provider</param>
        /// <param name="pre">The prefix</param>
        protected void OnCertChanged(ICertificateProvider cert, String pre)
        {
            Msg?.AddMessage(MessageLevels.Info, $"{Prefix}Certificate for {pre.ToQuoted()} changed, rebinding certs.");
            TaskExt.StartNewAsyncChain(() => SwitchCert(cert, pre).ConfigureAwait(false));
        }


        #endregion// Cert

        #region Firewall

        readonly IFirewallHandler FirewallHandler;
        readonly Stack<String> FirewallRules;

        /// <summary>
        /// Set the prefixes the server listens on (implementations call this when they start).
        /// Default ports are removed from the prefixes (the instances are modified) and firewall rules are added for prefixes that ask for it.
        /// </summary>
        /// <param name="prefixes">The normalized prefixes (see <see cref="HttpServerPrefix.FixPrefix"/>)</param>
        /// <param name="haveFirewall">True if firewall rules should be added</param>
        protected void SetPrefixes(IEnumerable<HttpServerPrefix> prefixes, bool haveFirewall)
        {
            var pp = prefixes.ToArray();
            foreach (var prefix in pp)
            {
                var n = prefix.Prefix;
                if (n.FastStartsWith("http://"))
                {
                    n = n.Replace(":80/", "/");
                    if (n.FastEndsWith(":80"))
                        n = n.Substring(0, n.Length - 3);
                    prefix.Prefix = n;
                    continue;
                }
                if (n.FastStartsWith("https://"))
                {
                    n = n.Replace(":443/", "/");
                    if (n.FastEndsWith(":443"))
                        n = n.Substring(0, n.Length - 4);
                    prefix.Prefix = n;
                    continue;
                }
            }
            Prefixes = pp;
            Hosts.SetPrefixes(pp);
            var msg = Msg;
            if (haveFirewall)
            {
                var firewallHandler = FirewallHandler;
                if (firewallHandler == null)
                {
                    msg?.AddMessage(Prefix + "No firewall handler supplied! No firewall rules will be added!", MessageLevels.Warning);
                }
                else
                {
                    msg?.AddMessage(Prefix + "Adding/updating firewall rules");
                    using var t = msg?.Tab();
                    {
                        var remove = FirewallRules;
                        foreach (var prefix in pp)
                        {
                            if (!prefix.AddToFirewall)
                                continue;
                            var name = prefix.FirewallName?.Trim();
                            if (String.IsNullOrEmpty(name))
                                name = HttpServerPrefix.DefaultFirewallName;
                            var port = new Uri(prefix.Prefix.Replace("*", "localhost")).Port;
                            Dictionary<String, String> fwVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                { "port", port.ToString() },
                            };
                            name = EnvInfo.ResolveText(name, true, fwVars);
                            firewallHandler.AddOrSet(name, port, msg, Prefix);
                            remove?.Push(name);
                        }
                    }
                }
            }
        }

        #endregion//Firewall



        /// <summary>
        /// The prefixes the server listens on.
        /// </summary>
        public IEnumerable<String> AllPrefixes => Prefixes.Select(x => x.Prefix);

        /// <summary>
        /// The root for absolute links that leave the request (ex: links in e-mails and text messages), ex: "https://host/".
        /// The prefix of the request when it is one of the listener prefixes as is (a fixed host name, the client can't change it), else
        /// (a wildcard listener prefix: the host part is the client supplied Host header, so anyone could make a mailed link point to
        /// their own site) the configured <see cref="ExternalRootUri"/>; the prefix of the request only when no root is configured.
        /// </summary>
        /// <param name="request">The request, null for none</param>
        /// <returns>The root (ends with "/"), "" if nothing is known</returns>
        public String GetLinkRoot(HttpServerRequest request)
        {
            var p = request?.Prefix;
            if (p != null)
                foreach (var x in Prefixes ?? [])
                    if (String.Equals(x.Prefix, p, StringComparison.OrdinalIgnoreCase))
                        return p;
            var ext = ExternalRootUri;
            if ((ext != null) && !ExternalRootUriFromRequest)
                return ext;
            return p ?? ext ?? "";
        }

        #region Trusted proxies

        /// <summary>
        /// The networks of the proxies that may tell the client address (see <see cref="HttpServerBaseParams.TrustedProxies"/>), empty = none
        /// </summary>
        readonly System.Net.IPNetwork[] TrustedProxyNets;

        /// <summary>
        /// True if any trusted proxy is configured (<see cref="IsTrustedProxy(System.Net.IPAddress)"/> is false for every address otherwise)
        /// </summary>
        internal bool HaveTrustedProxies => (TrustedProxyNets?.Length ?? 0) != 0;

        static readonly String[] DefaultTrustedProxies = ["loopback"];

        int UntrustedForwardWarned;

        /// <summary>
        /// Called when a connection that isn't a trusted proxy sends a forwarding header (it's ignored): a warning is logged once per process,
        /// so an operator notices a proxy that is missing from <see cref="HttpServerBaseParams.TrustedProxies"/>
        /// (a client can send the header too, so it isn't a problem by itself).
        /// </summary>
        /// <param name="peer">The address of the connection</param>
        internal void OnUntrustedForwardingHeader(System.Net.IPAddress peer)
        {
            if (Interlocked.Exchange(ref UntrustedForwardWarned, 1) != 0)
                return;
            Msg?.AddMessage(String.Concat(Prefix, "An X-Forwarded-For header from ", peer?.ToString(), " was ignored: it isn't a trusted proxy. If it's a proxy of this server, add its address to TrustedProxies (logged once)"), MessageLevels.Warning);
        }

        static readonly System.Net.IPNetwork[] LoopbackNets = [System.Net.IPNetwork.Parse("127.0.0.0/8"), System.Net.IPNetwork.Parse("::1/128")];

        static readonly System.Net.IPNetwork[] PrivateNets =
        [
            System.Net.IPNetwork.Parse("10.0.0.0/8"),
            System.Net.IPNetwork.Parse("172.16.0.0/12"),
            System.Net.IPNetwork.Parse("192.168.0.0/16"),
            System.Net.IPNetwork.Parse("169.254.0.0/16"),
            System.Net.IPNetwork.Parse("fc00::/7"),
            System.Net.IPNetwork.Parse("fe80::/10"),
        ];

        /// <summary>
        /// Parse the trusted proxy entries (addresses, networks, "loopback", "private"); an invalid entry is reported and ignored
        /// </summary>
        System.Net.IPNetwork[] ParseTrustedProxies(String[] entries)
        {
            var res = new List<System.Net.IPNetwork>();
            foreach (var x in entries ?? DefaultTrustedProxies)
            {
                var e = x?.Trim();
                if (String.IsNullOrEmpty(e))
                    continue;
                if (String.Equals(e, "loopback", StringComparison.OrdinalIgnoreCase))
                {
                    res.AddRange(LoopbackNets);
                    continue;
                }
                if (String.Equals(e, "private", StringComparison.OrdinalIgnoreCase))
                {
                    res.AddRange(PrivateNets);
                    continue;
                }
                if (System.Net.IPNetwork.TryParse(e, out var n))
                {
                    res.Add(n);
                    continue;
                }
                if (System.Net.IPAddress.TryParse(e, out var a))
                {
                    res.Add(new System.Net.IPNetwork(a, a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
                    continue;
                }
                Msg?.AddMessage("Invalid trusted proxy \"" + e + "\" (use an address, a network like 10.0.0.0/8, \"loopback\" or \"private\"), ignored", MessageLevels.Warning);
            }
            return res.ToArray();
        }

        /// <summary>
        /// True if a connection from this address may tell the address of the client (a trusted proxy, see <see cref="HttpServerBaseParams.TrustedProxies"/>)
        /// </summary>
        /// <param name="ip">The address of the connection (IPv4 addresses mapped to IPv6 are handled as IPv4)</param>
        /// <returns>True if trusted</returns>
        public bool IsTrustedProxy(System.Net.IPAddress ip)
        {
            if (!HaveTrustedProxies)
                return false;
            if (ip == null)
                return false;
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            foreach (var n in TrustedProxyNets)
                if (n.Contains(ip))
                    return true;
            return false;
        }

        #endregion//Trusted proxies

        /// <summary>
        /// The prefixes the server listens on (set by <see cref="SetPrefixes"/>).
        /// </summary>
        protected HttpServerPrefix[] Prefixes { get; private set; }

        /// <inheritdoc/>
        public PerfMonitor PerfMon { get; private set; } = new PerfMonitor("HttpServer");

        readonly HttpServerBaseParams BaseParams;

        /// <summary>
        /// Responses with a known length below this are sent uncompressed, 0 = always compress, see <see cref="HttpServerBaseParams.MinCompressSize"/>
        /// </summary>
        readonly long MinCompressSize;

        #region Auth

        readonly String AuthRedirect;
        /// <summary>
        /// True if users may authenticate using the Authorization header (and API key headers), see <see cref="HttpServerBaseParams.AllowAuthorizationAuth"/>.
        /// </summary>
        public readonly bool AllowAuthorizationAuth;
        readonly String LogoutRedirect;

        /// <summary>
        /// The message handler, may be null.
        /// </summary>
        protected readonly IMessageHost Msg;
        /// <summary>
        /// The auth manager, null if there is none (end points requiring auth are then inaccessible).
        /// </summary>
        public readonly AuthManager Auth;

        #endregion Auth

        #region Modules

        int ModuleOrder;

        void OnModuleChange()
        {
            var m = Modules;
            lock (m)
            {
                var keys = m.Keys;
                var c = keys.Count;
                List<IHttpServerModule> mods = new (c);
                IHttpServerModule[] allMods = new IHttpServerModule[c];
                List<Tuple<String, IHttpServerModule>> prefixes = new(c + c);
                int i = -1;
                //  A module that is removed in between comes last, until the remover updates
                foreach (var mod in keys.OrderBy(x => m.TryGetValue(x, out var order) ? order : int.MaxValue))
                {
                    ++i;
                    allMods[i] = mod;
                    var pres = mod.OnlyForPrefixes;
                    if (pres != null)
                    {
                        var pl = pres.Length;
                        if (pl > 0)
                        {
                            StringTree seen = null;
                            if (pl > 1)
                                Array.Sort(pres, (a, b) => (a?.Length ?? -1) - (b?.Length ?? -1));
                            if (!String.IsNullOrEmpty(pres[0]))
                            {
                                for (int pi = 0; pi < pl; ++pi)
                                {
                                    var pre = pres[pi];
                                    if (pre == null)
                                        continue;
                                    if (seen?.StartsWithAny(pre) != null)
                                        continue;
                                    seen = StringTree.Add(pre, false, seen);
                                    prefixes.Add(Tuple.Create(pre, mod));
                                }
                                continue;
                            }
                        }
                    }
                    mods.Add(mod);
                }
                OrderedMods = mods.ToArray();
                AllMods = allMods;
                //  Most modules have no prefixes: the lookup is only built when a prefix was added or removed
                if (!prefixes.SequenceEqual(PrefixModsSource))
                {
                    PrefixMods = prefixes.Count > 0 ? StringPrefixLookup.BuildList(prefixes) : null;
                    PrefixModsSource = prefixes;
                }
            }
        }

        /// <summary>
        /// Add a module, modules are queried for handlers in the order they were added (modules with prefixes are queried first, for matching urls).
        /// </summary>
        /// <param name="module">The module</param>
        /// <returns>True if added, false if it was already added</returns>
        public bool AddModule(IHttpServerModule module)
        {
            var m = Modules;
            if (!m.TryAdd(module, Interlocked.Increment(ref ModuleOrder)))
                return false;
            OnModuleChange();
            return true;
        }

        /// <summary>
        /// Remove a module.
        /// </summary>
        /// <param name="module">The module</param>
        /// <returns>True if removed, false if it wasn't added</returns>
        public bool RemoveModule(IHttpServerModule module)
        {
            var m = Modules;
            if (!m.TryRemove(module, out var x))
                return false;
            OnModuleChange();
            return true;
        }

        //  Only used when a module is added or removed: this type is precompiled, a LowAllocConcurrentDictionary with these types isn't
        readonly ConcurrentDictionary<IHttpServerModule, int> Modules = new ConcurrentDictionary<IHttpServerModule, int>();


        /// <summary>
        /// All mods in order that doesn't respond to certain prefixes only
        /// </summary>
        IHttpServerModule[] OrderedMods;
        /// <summary>
        /// All mods in order
        /// </summary>
        IHttpServerModule[] AllMods;
        /// <summary>
        /// A tree with modules that respond to certain prefixes only
        /// </summary>
        StringPrefixLookup<IReadOnlyList<IHttpServerModule>> PrefixMods;
        /// <summary>
        /// What <see cref="PrefixMods"/> was built from (the prefixes and their modules, in order)
        /// </summary>
        List<Tuple<String, IHttpServerModule>> PrefixModsSource = [];

        /// <summary>
        /// True if a module serves the language / country flag images under "iso_data/" (the optional IsoData module, a prefix module).
        /// The flag columns of the debug tables (<see cref="ActiveSessions"/>, the cache entries) are empty without one, so a page never
        /// requests a flag that can't load (S7a-B-2: every row asked for "iso_data/language/en.svg" and got a 404).
        /// </summary>
        bool HaveIsoFlags => PrefixMods?.StartsWithAny("iso_data/language/") != null;

        #endregion //Modules


        #region RawModules

        int RawModuleOrder;

        void OnRawModuleChange()
        {
            var m = RawModules;
            lock (m)
            {
                var c = m.Count;
                List<IHttpServerRawModule> RawMods = new(c);
                IHttpServerRawModule[] allRawMods = new IHttpServerRawModule[c];
                List<Tuple<String, IHttpServerRawModule>> prefixes = new(c + c);
                int i = -1;
                foreach (var x in m.OrderBy(x => x.Value))
                {
                    ++i;
                    var RawMod = x.Key;
                    allRawMods[i] = RawMod;
                    var pres = RawMod.OnlyForPrefixes;
                    if (pres != null)
                    {
                        var pl = pres.Length;
                        if (pl > 0)
                        {
                            StringTree seen = null;
                            if (pl > 1)
                                Array.Sort(pres, (a, b) => (a?.Length ?? -1) - (b?.Length ?? -1));
                            if (!String.IsNullOrEmpty(pres[0]))
                            {
                                for (int pi = 0; pi < pl; ++pi)
                                {
                                    var pre = pres[pi];
                                    if (pre == null)
                                        continue;
                                    if (seen?.StartsWithAny(pre) != null)
                                        continue;
                                    seen = StringTree.Add(pre, false, seen);
                                    prefixes.Add(Tuple.Create(pre, RawMod));
                                }
                                continue;
                            }
                        }
                    }
                    RawMods.Add(RawMod);
                }
                OrderedRawMods = RawMods.ToArray();
                AllRawMods = allRawMods;
                HaveRawModules = allRawMods.Length > 0;
                PrefixRawMods = prefixes.Count > 0 ? StringPrefixLookup.BuildList(prefixes) : null;
            }
        }

        /// <summary>
        /// Add a raw module, raw modules get to handle requests before sessions are resolved (and before any other processing).
        /// </summary>
        /// <param name="RawModule">The module</param>
        /// <returns>True if added, false if it was already added</returns>
        public bool AddRawModule(IHttpServerRawModule RawModule)
        {
            var m = RawModules;
            if (!m.TryAdd(RawModule, Interlocked.Increment(ref RawModuleOrder)))
                return false;
            OnRawModuleChange();
            return true;
        }

        /// <summary>
        /// Remove a raw module.
        /// </summary>
        /// <param name="RawModule">The module</param>
        /// <returns>True if removed, false if it wasn't added</returns>
        public bool RemoveRawModule(IHttpServerRawModule RawModule)
        {
            var m = RawModules;
            if (!m.TryRemove(RawModule, out var x))
                return false;
            OnRawModuleChange();
            return true;
        }

        readonly ConcurrentDictionary<IHttpServerRawModule, int> RawModules = new ConcurrentDictionary<IHttpServerRawModule, int>();

        /// <summary>
        /// All RawMods in order that doesn't respond to certain prefixes only
        /// </summary>
        IHttpServerRawModule[] OrderedRawMods;

        /// <summary>
        /// All RawMods in order
        /// </summary>
        IHttpServerRawModule[] AllRawMods;

        /// <summary>
        /// A tree with RawModules that respond to certain prefixes only
        /// </summary>
        StringPrefixLookup<IReadOnlyList<IHttpServerRawModule>> PrefixRawMods;

        bool HaveRawModules;

        #endregion //RawModules


        #region Session

        readonly String SessionCookieName;

        readonly String DeviceIdCookieName;
        readonly String DeviceIdCookieNameEquals;


        readonly long SessionCookieLifetime;

        /// <summary>
        /// The longest time a sign in lasts in ticks, 0 for no limit (<see cref="HttpServerBaseParams.MaxSignInHours"/>)
        /// </summary>
        readonly long MaxSignInTicks;

        /// <summary>
        /// The roles a session only gets after a passkey sign in, null for none (<see cref="HttpServerBaseParams.PassKeyRoles"/>)
        /// </summary>
        readonly IReadOnlySet<String> PassKeyRoles;

        /// <summary>
        /// How long (seconds) after the user signed in or last confirmed who it is a session may make account take over changes without asking again,
        /// 0 turns the check off: nothing is ever refused (<see cref="HttpServerBaseParams.ConfirmSeconds"/>)
        /// </summary>
        public readonly int ConfirmSeconds;

        /// <summary>
        /// Did the signed in user of a session sign in, or confirm who it is (<see cref="HttpSession.SetConfirmed"/>), within <see cref="ConfirmSeconds"/>.
        /// API keys never count as confirmed. Header auth always does: the header carries the credentials, so each request signs in again.
        /// When the check is off (<see cref="ConfirmSeconds"/> is 0) everything counts as confirmed, as if the check didn't exist.
        /// </summary>
        /// <param name="session">The session</param>
        /// <returns>True if the session may make account take over changes (add / remove a passkey, delete the account) now</returns>
        public bool IsConfirmed(HttpSession session)
        {
            var max = ConfirmSeconds;
            if (max <= 0)
                return true;
            var a = session?.Auth;
            if ((a == null) || a.IsApiKey)
                return false;
            var at = session.ConfirmedTicks;
            return (at != 0) && ((DateTime.UtcNow.Ticks - at) <= (max * TimeSpan.TicksPerSecond));
        }

        /// <summary>
        /// Refuse an account take over change (add / remove a passkey, delete the account) when the session's user didn't sign in or confirm who it is
        /// within <see cref="ConfirmSeconds"/>, see <see cref="IsConfirmed"/>
        /// </summary>
        /// <param name="session">The session</param>
        /// <exception cref="ConfirmRequiredException">428: the user must confirm who it is first</exception>
        public void ThrowIfNotConfirmed(HttpSession session)
        {
            if (!IsConfirmed(session))
                throw new ConfirmRequiredException();
        }

        /// <summary>
        /// The reason pushed to a session whose sign in reached <see cref="HttpServerBaseParams.MaxSignInHours"/>
        /// </summary>
        public const String SignInExpiredReason = "Your sign in has expired: sign in again";

        /// <summary>
        /// Sign out a session whose sign in is older than <see cref="HttpServerBaseParams.MaxSignInHours"/> (API keys and header auth never expire here)
        /// </summary>
        /// <param name="session">The session of the request</param>
        /// <param name="nowTicks">Now (UTC ticks)</param>
        /// <returns>True if the session was signed out</returns>
        internal bool ExpireSignIn(HttpSession session, long nowTicks)
        {
            var max = MaxSignInTicks;
            if (max <= 0)
                return false;
            var a = session.Auth;
            var at = session.SignedInTicks;
            if ((a == null) || a.IsApiKey || (at == 0) || ((nowTicks - at) <= max))
                return false;
            RunOnLogout(session, SignInExpiredReason);
            session.SetAuth(null);
            session.InvalidateCache();
            return true;
        }
        readonly long SessionExtendLifetime;


        /// <summary>
        /// Total number of session that have been established since the service started
        /// </summary>
        public long CreateSessionCount => Interlocked.Read(ref TotalSessionCount);

        /// <summary>
        /// Number of active sessions right now
        /// </summary>
        public long ActiveSessionCount => Interlocked.Read(ref CurrentSessionCount);

        /// <summary>
        /// Number of sessions that have a user logged in
        /// </summary>
        public long ActiveSessionWithUserCount => Interlocked.Read(ref SessionUserCount);

        /// <summary>
        /// Number of unique users that are logged in
        /// </summary>
        public long ActiveUserCount => Interlocked.Read(ref UserCount);


        /// <summary>
        /// Total number of session that have been established since the service started
        /// </summary>
        long TotalSessionCount;

        /// <summary>
        /// Number of active sessions right now
        /// </summary>
        long CurrentSessionCount;

        /// <summary>
        ///     Number of expired sessions
        /// </summary>
        long ExpiredCount;

        /// <summary>
        /// Number of sessions that have a user logged in
        /// </summary>
        long SessionUserCount;

        /// <summary>
        /// Number of unique users that are logged in
        /// </summary>
        long UserCount;



        readonly ConcurrentQueue<HttpSession> ExpiredSessions = new ConcurrentQueue<HttpSession>();

        /// <summary>
        /// The cookie path and attributes for http requests ("/;HttpOnly;SameSite=Lax" by default, see <see cref="HttpServerBaseParams.CookieSameSite"/> and <see cref="HttpServerBaseParams.CorsCookies"/>)
        /// </summary>
        readonly String CookieOptions;

        /// <summary>
        /// The cookie path and attributes for https requests (<see cref="CookieOptions"/> with "Secure")
        /// </summary>
        readonly String CookieOptionsSecure;

        /// <summary>
        /// Get the cookie path and attributes to use for a request ("Secure" is added for https requests, also when a trusted proxy ended the TLS, and always if <see cref="HttpServerBaseParams.SecureCookies"/> is true)
        /// </summary>
        /// <param name="req">The request</param>
        /// <returns>The cookie path and attributes</returns>
        String GetCookieOptions(HttpServerRequest req)
            => (AlwaysSecureCookies || req.IsHttps) ? CookieOptionsSecure : CookieOptions;

        /// <summary>
        /// <see cref="HttpServerBaseParams.SecureCookies"/>
        /// </summary>
        readonly bool AlwaysSecureCookies;

        /// <summary>
        /// The Content-Security-Policy header value sent with every response ("frame-ancestors 'self'" by default), null to not send one (see <see cref="HttpServerBaseParams.FrameAncestors"/>)
        /// </summary>
        readonly String FrameAncestorsCsp;

        /// <summary>
        /// The X-Frame-Options header value sent with every response ("SAMEORIGIN" or "DENY"), null to not send one (see <see cref="HttpServerBaseParams.FrameAncestors"/>)
        /// </summary>
        readonly String FrameOptions;

        /// <summary>
        /// The security headers sent with every response (nosniff, Referrer-Policy, Cross-Origin-Opener-Policy, Permissions-Policy, see <see cref="HttpServerBaseParams"/>)
        /// </summary>
        readonly KeyValuePair<String, String>[] SecurityHeaders;

        /// <summary>
        /// The Strict-Transport-Security header value (https responses to a domain name only, see <see cref="HttpServerBaseParams.StrictTransportSecurity"/>), null for none
        /// </summary>
        readonly String Hsts;

        /// <summary>
        /// Per prefix: true if the host is a domain name that may get HSTS (see <see cref="IsHstsHost(string)"/>)
        /// </summary>
        readonly System.Collections.Concurrent.ConcurrentDictionary<String, bool> HstsHosts = new(StringComparer.Ordinal);

        /// <summary>
        /// True if the host of a request prefix may get HSTS: a domain name, not an ip address, "localhost", a ".local", ".localhost", ".lan", ".internal" or ".home.arpa" name, or a single label
        /// (a LAN or test server with its own certificate must never be locked to https by a browser).
        /// </summary>
        /// <param name="prefix">The request prefix, ex: "https://www.example.com/"</param>
        /// <returns>True if HSTS may be sent</returns>
        public static bool IsHstsHostName(String prefix)
        {
            if (!Uri.TryCreate(prefix, UriKind.Absolute, out var u))
                return false;
            var h = u.Host.TrimEnd('.').ToLowerInvariant();
            if ((u.HostNameType != UriHostNameType.Dns) || (h.IndexOf('.') < 0))
                return false;
            return !(h.EndsWith(".localhost", StringComparison.Ordinal) || h.EndsWith(".local", StringComparison.Ordinal) || h.EndsWith(".lan", StringComparison.Ordinal)
                || h.EndsWith(".internal", StringComparison.Ordinal) || h.EndsWith(".home.arpa", StringComparison.Ordinal));
        }

        bool IsHstsHost(String prefix)
        {
            if (prefix == null)
                return false;
            var c = HstsHosts;
            if (c.TryGetValue(prefix, out var ok))
                return ok;
            ok = IsHstsHostName(prefix);
            //  The Host header is client controlled: only a bounded number of prefixes are remembered
            if (c.Count < 1024)
                c.TryAdd(prefix, ok);
            return ok;
        }


        readonly FastMemCache<String, String> AcceptLangCache = new FastMemCache<string, string>(TimeSpan.FromHours(24), StringComparer.Ordinal);

        async Task<String> GetAcceptLang(String lang)
        {
            var langSet = TargetLanguagesSet;
            if (langSet == null)
            {
                await GetSupportedLanguages().ConfigureAwait(false);
                langSet = TargetLanguagesSet;
            }
            if (langSet != null)
            {
                try
                {
                    var langs = lang.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var ll = langs.Length;
                    List<String> extra = new(ll);
                    HashSet<String> tested = new(ll, StringComparer.Ordinal);
                    for (int i = 0; i < ll; ++i)
                    {
                        var testCode = langs[i].SplitFirst(';', false);
                        if (!tested.Add(testCode))
                            continue;
                        if (langSet.Contains(testCode))
                            return testCode;
                        var bc = testCode.SplitFirst('-');
                        if (bc.FastEquals(testCode))
                            continue;
                        extra.Add(bc);
                    }
                    ll = extra.Count;
                    for (int i = 0; i < ll; ++i)
                    {
                        var testCode = extra[i];
                        if (!tested.Add(testCode))
                            continue;
                        if (langSet.Contains(testCode))
                            return testCode;
                    }
                }
                catch
                {
                }
            }
            return "en";
        }

        /// <summary>
        /// Get the best supported language for an Accept-Language header value (cached for 24 hours per header value).
        /// </summary>
        /// <param name="acceptLanguageValue">The header value, may be null</param>
        /// <returns>The language code, "en" if none of the languages are supported</returns>
        protected ValueTask<String> GetAcceptLanguage(String acceptLanguageValue)
            => AcceptLangCache.GetOrUpdateAsync(String.IsNullOrEmpty(acceptLanguageValue) ? "en" : acceptLanguageValue, GetAcceptLangFunc ??= GetAcceptLang);

        /// <summary>
        /// <see cref="GetAcceptLang"/> as a delegate, made once (a method group of an instance method is a new delegate per call, this runs per request)
        /// </summary>
        Func<String, Task<String>> GetAcceptLangFunc;


        /// <summary>
        /// Get the session token from a Cookie header without allocating (see <see cref="GetCookieValue"/>).
        /// </summary>
        ReadOnlyMemory<Char> ExtractSessionCookie(String cookieString) => GetCookieValue(cookieString, SessionCookieName);

        /// <summary>
        /// Get the value of a cookie from a Cookie header without allocating.
        /// The name is only matched at a cookie boundary (the start of the header or after a ';' and optional white space), ex: "xName=1" doesn't match "Name".
        /// </summary>
        /// <param name="cookieString">The Cookie header value, may be null</param>
        /// <param name="cookieName">The (case sensitive) name of the cookie</param>
        /// <returns>The (trimmed) value of the first cookie with that name, empty if not found</returns>
        public static ReadOnlyMemory<Char> GetCookieValue(String cookieString, String cookieName)
        {
            if ((cookieString == null) || String.IsNullOrEmpty(cookieName))
                return default;
            var sp = cookieString.AsSpan();
            var len = sp.Length;
            var nl = cookieName.Length;
            int pos = 0;
            while (pos < len)
            {
                while ((pos < len) && ((sp[pos] == ' ') || (sp[pos] == '\t')))
                    ++pos;
                var e = sp.Slice(pos).IndexOf(';');
                var end = e < 0 ? len : pos + e;
                var cookie = sp.Slice(pos, end - pos);
                if ((cookie.Length > nl) && (cookie[nl] == '=') && cookie.StartsWith(cookieName, StringComparison.Ordinal))
                {
                    var vs = pos + nl + 1;
                    while ((vs < end) && Char.IsWhiteSpace(sp[vs]))
                        ++vs;
                    var ve = end;
                    while ((ve > vs) && Char.IsWhiteSpace(sp[ve - 1]))
                        --ve;
                    return cookieString.AsMemory(vs, ve - vs);
                }
                pos = end + 1;
            }
            return default;
        }

        //readonly ConcurrentDictionary<String, HttpSession> Sessions = new (StringComparer.Ordinal);

        /// <summary>
        /// The active sessions, keyed by the session token (the secret value of the session cookie).
        /// This is the only place where the tokens are kept: never enumerate the keys to expose them, use <see cref="HttpSession.TokenHash"/> to identify a session.
        /// </summary>
        readonly LowAllocConcurrentDictionary<ReadOnlyMemory<Char>, HttpSession> Sessions = new(128, ReadOnlyMemoryComparer.GetEqualityComparer<Char>());

        /// <summary>
        /// The active sessions, keyed by <see cref="HttpSession.TokenHash"/> (the safe session id), kept in sync with <see cref="Sessions"/>
        /// (a session is added after it was added to <see cref="Sessions"/> and removed when it is removed from it, so it may briefly be missing or remain).
        /// </summary>
        readonly System.Collections.Concurrent.ConcurrentDictionary<String, HttpSession> SessionsByHash = new(StringComparer.Ordinal);

        /// <summary>
        /// Find an active session from its safe id (<see cref="HttpSession.TokenHash"/>, as shown in logs, audits and debug views).
        /// </summary>
        /// <param name="tokenHash">The hash of the session token, see <see cref="HttpSession.HashToken(ReadOnlySpan{char})"/></param>
        /// <returns>The session, or null if there is no active session with that id (it ended, expired or its token was rotated by a sign in)</returns>
        public HttpSession FindSessionByTokenHash(String tokenHash)
        {
            if (String.IsNullOrEmpty(tokenHash))
                return null;
            return SessionsByHash.TryGetValue(tokenHash, out var s) ? s : null;
        }

        ValueTask<HttpSession> GetSession(HttpServerRequest req)
        {
            using var _ = TrackGetSession.Track();
            var sn = SessionCookieName;
            if (sn == null)
            {
                //  Session cookies are disabled, every request gets a new session (same as a client that doesn't store cookies)
                return CreateSession(req, req.GetReqHeader("Cookie"), false);
            }
            var cookieString = req.GetReqHeader("Cookie");
            var sessionTokenMemory = ExtractSessionCookie(cookieString);// req.GetReqCookie(sn, cookieString);
            if (!sessionTokenMemory.IsEmpty)
            {
                if (Sessions.TryGetValue(sessionTokenMemory, out var session))
                {
                    session.Touch(CoarseClock.UtcNowTicks, req);     //  (an expiry time: a coarse clock is enough)
                    return ValueTask.FromResult(session);
                }
                //  A recently rotated token, don't set a session cookie (it could overwrite the new session cookie of the client)
                if (RotatedTokens.TryGetValue(sessionTokenMemory, out var graceEnd) && (DateTime.UtcNow.Ticks <= graceEnd))
                    return CreateSession(req, cookieString, false);
            }
            return CreateSession(req, cookieString);

        }

        /// <summary>
        /// Cached delegate for HttpSession.OnAuthLogout (a method group conversion allocates a new delegate every time)
        /// </summary>
        Action<HttpSession, String> RunOnLogoutAction;

        /// <summary>
        /// Create a new session, may be called for every request by clients that doesn't store cookies, so keep it lean.
        /// Doesn't allocate a task unless the accept language lookup is incomplete.
        /// </summary>
        /// <param name="req">The request</param>
        /// <param name="cookieString">The Cookie header of the request</param>
        /// <param name="setSessionCookie">True to set the session cookie on the response</param>
        /// <returns>The new session, or null if the client address is banned by the probe trap (no session is created for it)</returns>
        [SkipLocalsInit]
        async ValueTask<HttpSession> CreateSession(HttpServerRequest req, String cookieString, bool setSessionCookie = true)
        {
            //  A banned address gets no session (checked before any work, nothing is looked up when no address is banned)
            var probeTrap = ProbeTrap;
            if ((probeTrap != null) && probeTrap.IsBanned(req))
                return null;
            var langTask = GetAcceptLanguage(req.GetReqHeader("Accept-Language"));
            var lang = langTask.IsCompletedSuccessfully ? langTask.Result : await langTask.ConfigureAwait(false);
            var ip = req.GetIpAddress();
            var dn = DeviceIdCookieName;
            String deviceId = req.GetReqCookie(dn, cookieString);
            var cookieOpt = GetCookieOptions(req);
            var ua = req.GetReqHeader("User-Agent") ?? "";
            var prot = req.ProtocolVersion;
            var extLife = SessionExtendLifetime;
            var rateLimiterParams = SessionLimits;
            var onLogout = RunOnLogoutAction ??= RunOnLogout;
            var prefix = req.Prefix;
            HttpSession session;
            String sessionToken;
            var now = DateTime.UtcNow;
            var nowTicks = now.Ticks;
            var sessions = Sessions;
            //  One rng for both the device id and session token
            using (var rng = SecureRng.Get())
            {
                if (deviceId == null)
                {
                    Span<Byte> span = stackalloc Byte[16 + 8];
                    rng.GetBytes(span[..16]);
                    BitConverter.TryWriteBytes(span[16..], nowTicks);
                    deviceId = Convert.ToBase64String(span);
                    req.UpdateCookie(HttpServerTools.MakeCookie(dn, deviceId, DateTime.MaxValue, cookieOpt));
                }
                do
                {
                    sessionToken = rng.GetGuid24();
                    session = new HttpSession(rateLimiterParams, sessionToken, nowTicks, extLife, ua, ip, prot, deviceId, prefix)
                    {
                        LanguageTimeStamp = now,
                        Language = lang,
                    };
                    session.OnAuthLogout += onLogout;
                } while (!sessions.TryAdd(sessionToken.AsMemory(), session));
            }
            SessionsByHash[session.TokenHash] = session;
            if (setSessionCookie)
            {
                var exp = new DateTime(nowTicks + SessionCookieLifetime, DateTimeKind.Utc);
                req.UpdateCookie(HttpServerTools.MakeCookie(SessionCookieName, sessionToken, exp, cookieOpt));
            }
            try
            {
                OnSessionStart?.Invoke(session);
            }
            catch (Exception ex)
            {
                SessionStartErrors.OnException(ex);
            }
            Interlocked.Increment(ref CurrentSessionCount);
            Interlocked.Increment(ref TotalSessionCount);
            return session;
        }

        /// <summary>
        /// Close (remove) a session, the user is logged out of the session.
        /// </summary>
        /// <param name="session">The session, may be null</param>
        /// <returns>True if the session was active and has been removed</returns>
        public bool CloseSession(HttpSession session) => CloseSession(session, null);

        /// <summary>
        /// Close (remove) a session, the user is logged out of the session.
        /// </summary>
        /// <param name="session">The session, may be null</param>
        /// <param name="reason">The logout reason pushed to the session ("user.logout"), null for "Session expired"</param>
        /// <returns>True if the session was active and has been removed</returns>
        public bool CloseSession(HttpSession session, String reason)
        {
            if (session == null)
                return false;
            //  Lock so that the token can't be rotated concurrently
            lock (session.TokenLock)
            {
                if (!Sessions.TryRemove(session.Token.AsMemory(), out session))
                    return false;
                SessionsByHash.TryRemove(new KeyValuePair<String, HttpSession>(session.TokenHash, session));
            }
            Interlocked.Decrement(ref CurrentSessionCount);
            //  Remember who was signed in (the sign out clears the auth), so the active sessions table can still name the user of an ended session
            var user = session.Auth?.Username;
            if (user != null)
                ClosedSessionUsers.AddOrUpdate(session, user);
            RunOnSessionRemove(session, reason);
            ExpiredSessions.Enqueue(session);
            return true;
        }

        /// <summary>
        /// The user name that was signed in to a closed session (see <see cref="CloseSession(HttpSession, string)"/>), released with the session
        /// </summary>
        readonly System.Runtime.CompilerServices.ConditionalWeakTable<HttpSession, String> ClosedSessionUsers = new();

        #endregion//Session

        static IHttpServerEndPoint GetEp(HashSet<String> seen, String url, String root)
        {
            if (root != null)
            {
                if (!url.FastStartsWith(root))
                    return null;
                var rl = root.Length;
                if (url.IndexOf('/', rl) >= 0)
                    return null;
            }
            if (!seen.Add(url))
                return null;
            var extP = url.LastIndexOf('.');
            if (extP < 0)
            {
                //  An extension-less forced / optional end point (login, logout, basic_auth, serverTime, auth/redirect ...) is API like but not in the API module
                return new HttpServerEndPoint(url, "POST", 0, 0, HttpCompressionPriority.DefaultMethods, null, null, HttpServerEndpointTypes.Builtin, "Handled by " + typeof(HttpServerBase).FullName, null, HttpServerTools.StartedTime, HttpServerTools.StartedETag, HttpServerTools.JsonMime, null);
            }
            else
            {
                var ext = url.Substring(extP + 1);
                var mime = MimeTypeMap.GetMimeType(ext);
                return new HttpServerEndPoint(url, "GET", 25, 30, mime.Item2 ? HttpCompressionPriority.DefaultMethods : null, mime.Item2 ? "br" : null, url.FastIndexOf("_debug") < 0 ? null : DebugAuth, HttpServerEndpointTypes.File, "Generated by " + typeof(HttpServerBase).FullName, null, HttpServerTools.StartedTime, HttpServerTools.StartedETag, mime.Item1, null);
            }
        }

        /// <summary>
        /// Enumerate all end points (forced end points, module end points and optional end points).
        /// </summary>
        /// <param name="root">If null all endpoints are returned (recursively), else only the end points directly in this folder</param>
        /// <returns>End point information</returns>
        public IEnumerable<IHttpServerEndPoint> EnumEndPoints(String root = null)
        {
            using (PerfMon.Track(nameof(EnumEndPoints)))
            {
                if (!String.IsNullOrEmpty(root))
                    root = HttpServerTools.FixEnumRoot(root);
                HashSet<String> seen = new(StringComparer.Ordinal);
                foreach (var x in ForcedEndPoints)
                {
                    var t = GetEp(seen, x.Key, root);
                    if (t != null)
                        yield return t;
                }
                foreach (var x in AllMods)
                {
                    foreach (var y in x.EnumEndPoints(root))
                    {
                        if (seen.Add(y.Uri))
                            yield return y;
                    }
                }
                foreach (var x in OptionalEndPoints)
                {
                    var t = GetEp(seen, x.Key, root);
                    if (t != null)
                        yield return t;
                }
            }
        }


        #region Pause

        /// <summary>
        /// Pause the server (requests get a "paused" response).
        /// </summary>
        public abstract void Pause();
        /// <summary>
        /// Continue a paused server.
        /// </summary>
        public abstract void Continue();

        /// <summary>
        /// True while the server is paused.
        /// </summary>
        protected volatile bool IsPaused;


        #endregion // Pause

        static String MakeAbs(String relativeOrAbsolute, String prefix)
        {
            if (String.IsNullOrEmpty(relativeOrAbsolute))
                return prefix;
            if (relativeOrAbsolute.FastIndexOf("://") > 0)
                return relativeOrAbsolute;
            return prefix + relativeOrAbsolute;
        }



        readonly HttpServerHosts Hosts = new HttpServerHosts();


        // TODO: Optimize (remove uri?)
        /*protected HttpServerHostInfo GetHost(out String prefix, out String url, Uri uri)
        {
            var hostName = uri.Host.FastToLower();
            var rootUrl = String.Concat(uri.Scheme, "://", hostName, ':', uri.Port, uri.LocalPath);
            url = rootUrl;
            var ul = url.Length;
            if ((ul <= 0) || (url[ul - 1] == '/'))
                url += "index.html";
            if (!Hosts.TryGetValue(hostName, out var host))
                host = CreateHost(hostName);
            prefix = host.Prefixes.StartsWithAny(url);
            url += uri.Query;
            return host;
        }*/


        /// <summary>
        /// Resolve the host of a url, decodes the url and inserts index.html for directory requests
        /// </summary>
        /// <param name="prefix">The prefix (the host name)</param>
        /// <param name="queryStart">The index of the '?' that starts the query string, -1 if there is no query string</param>
        /// <param name="didIndex">True if "index.html" was added to the url</param>
        /// <param name="url">The url, replaced with the decoded url (with index.html inserted if needed)</param>
        /// <returns>The host</returns>
        public HttpServerHostInfo GetHost(out String prefix, out int queryStart, out bool didIndex, ref String url)
            => Hosts.GetHost(out prefix, out queryStart, out didIndex, ref url);


        /*
        protected HttpServerHostInfo GetHost(out String prefix, out int queryStart, ref String url)
        {
            var s = url.AsSpan();
            var start = s.IndexOf("://", StringComparison.Ordinal) + 3;
            var end = s.Slice(start).IndexOfAny(HostEnd);
            if (end < 0)
                end = url.Length;
            else
                end += start;
            
            var hostName = url.FastToLower(start, end - start);
            if (!Hosts.TryGetValue(hostName, out var host))
                host = CreateHost(hostName);
            prefix = host.Prefix ?? host.Prefixes.StartsWithAny(url);
            ++end;
            queryStart = s.Slice(end).IndexOf('?');
            if (queryStart < 0)
            {
                var ul = url.Length;
                if (url[ul - 1] == '/')
                    url += "index.html";
            }else
            {
                queryStart += end;
                if (url[queryStart - 1] == '/')
                {
                    url = String.Concat(url.Substring(0, queryStart), "index.html", url.Substring(queryStart));
                    queryStart += 10;
                }
            }
            return host;
        }
        */

        #region Error tracking




        /// <inheritdoc/>
        public virtual IEnumerable<Stats> GetStats()
        {
            const String sys = "HttpServer";
            foreach (var e in ListenerExceptions.GetStats(sys, "Listener."))
                yield return e;
            foreach (var e in HandlerExceptions.GetStats(sys, "Handler."))
                yield return e;
            foreach (var e in RequestExceptions.GetStats(sys, "Request."))
                yield return e;
            foreach (var e in SessionStartErrors.GetStats(sys, "OnSessionStart."))
                yield return e;
            foreach (var e in LoginErrors.GetStats(sys, "OnLogin."))
                yield return e;
            foreach (var e in LogoutErrors.GetStats(sys, "OnLogout."))
                yield return e;
            foreach (var e in GetIntrusionStats(sys))
                yield return e;
            foreach (var e in GetProbeTrapStats(sys))
                yield return e;
            var spReports = Interlocked.Read(ref ScriptPolicyReports);
            if (spReports > 0)
                yield return new Stats(sys, "ScriptPolicy.Reports", spReports, "Number of script policy violation reports sent by browsers (csp-report)");
            var spEntryPoints = Interlocked.Read(ref ScriptPolicyEntryPoints);
            if (spEntryPoints > 0)
                yield return new Stats(sys, "ScriptPolicy.EntryPoints", spEntryPoints, "Number of script policy reports about the page entry points (body onload, the older form of data-sw-main, run by sw/core.js without inline script), not logged");
            foreach (var e in NotFoundPageErrors.GetStats(sys, "NotFoundPage."))
                yield return e;
            foreach (var e in TransformExceptions.GetStats(sys, "Transform."))
                yield return e;
            foreach (var e in LanguageValueExceptions.GetStats(sys, "TemplateLanguage."))
                yield return e;
            foreach (var e in RequestStats.GetStats(sys, "", "Requests per second", "Input bytes per request", "Bytes per second"))
                yield return e;
            var total = CacheTotal.Value;
            var hit = CacheHit.Value;
            var ratio = (double)((Decimal)hit * 100M / (Decimal)(total <= 0 ? 1 : total));
            yield return new Stats(sys, "Cache.Ratio", ratio, "Cache hit ratio, how many time a cached resource was returned", TableDataNumberAttribute.Percentage);
            yield return new Stats(sys, "Cache.Request", total, "Total number of request that could have hit the cache");
            yield return new Stats(sys, "Session.Total", Interlocked.Read(ref TotalSessionCount), "Total number of session that have been established since the service started");
            yield return new Stats(sys, "Session.Current", Interlocked.Read(ref CurrentSessionCount), "Number of active sessions right now");
            yield return new Stats(sys, "Session.Expired", Interlocked.Read(ref ExpiredCount), "Number of expired sessions that are kept for 5 minutes extra for debug / tracking purposes");
            yield return new Stats(sys, "Session.Authenticated", Interlocked.Read(ref SessionUserCount), "Number of active sessions that have a user logged in");
            yield return new Stats(sys, "Session.Users", Interlocked.Read(ref UserCount), "Number of unique active users ");
            yield return new Stats(sys, "ClientGone", Interlocked.Read(ref ClientGoneCount), ClientGoneDesc);
            yield return new Stats(sys, "ExternalRootUri", ExternalRootUri, "The site root, used when creating absolute links that are not initiated by a request, for emails etc", TableDataUrlAttribute.Default);
        }

        /// <summary>
        /// The description of the "ClientGone" statistics (not a problem: the client left).
        /// </summary>
        public const String ClientGoneDesc = "Number of requests whose client closed the connection before the response was sent (an aborted request, a closed tab, a lost network): not a server failure";

        long ClientGoneCount;

        /// <summary>
        /// The Windows (http.sys) error codes of a client that closed the connection: 22 ERROR_BAD_COMMAND (a write after the client reset the connection), 64 ERROR_NETNAME_DELETED ("The specified network name is no longer available"),
        /// 995 ERROR_OPERATION_ABORTED, 1229 ERROR_CONNECTION_INVALID, 1236 ERROR_CONNECTION_ABORTED, 10053 / 10054 (a socket aborted / reset by the peer).
        /// </summary>
        static readonly HashSet<int> ClientGoneCodes = [22, 64, 995, 1229, 1236, 10053, 10054];

        /// <summary>
        /// True if an exception means that the client closed the connection (an aborted fetch, a closed tab, a lost network) while the request was handled
        /// or the response was written: that is not a failure of the server, so it is counted as "ClientGone" (statistics) and logged as a debug line,
        /// never as a problem.
        /// Recognises (also as an inner exception): an <see cref="System.Net.HttpListenerException"/> with a "client gone" error code (22, 64, 995, 1229, 1236, 10053, 10054),
        /// a <see cref="System.Net.Sockets.SocketException"/> connection reset / aborted / shut down, and the Kestrel connection reset / aborted exceptions.
        /// </summary>
        /// <param name="ex">The exception</param>
        /// <returns>True if the client is gone</returns>
        public static bool IsClientGone(Exception ex)
        {
            for (int depth = 0; (ex != null) && (depth < 8); ++depth, ex = ex.InnerException)
            {
                if (ex is System.Net.HttpListenerException hl)
                {
                    if (ClientGoneCodes.Contains(hl.NativeErrorCode) || ClientGoneCodes.Contains(hl.ErrorCode))
                        return true;
                    continue;
                }
                if (ex is System.Net.Sockets.SocketException se)
                {
                    switch (se.SocketErrorCode)
                    {
                        case System.Net.Sockets.SocketError.ConnectionReset:
                        case System.Net.Sockets.SocketError.ConnectionAborted:
                        case System.Net.Sockets.SocketError.Shutdown:
                        case System.Net.Sockets.SocketError.OperationAborted:
                            return true;
                    }
                    continue;
                }
                //  Kestrel (AspHttpServer), by name: no reference to asp.net core here
                var n = ex.GetType().FullName;
                if (String.Equals(n, "Microsoft.AspNetCore.Connections.ConnectionResetException", StringComparison.Ordinal)
                    || String.Equals(n, "Microsoft.AspNetCore.Connections.ConnectionAbortedException", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Count a request whose client closed the connection (see <see cref="IsClientGone"/>), nothing else: not a problem and not logged
        /// (clients end long polls such as GetMessages all the time), the "ClientGone" statistics is the only trace.
        /// </summary>
        /// <param name="ex">The exception</param>
        /// <param name="url">The url of the request (if known)</param>
        protected void OnClientGone(Exception ex, String url)
        {
            Interlocked.Increment(ref ClientGoneCount);
        }


        readonly Type ListenerExceptionType;
        /// <summary>
        /// Exceptions thrown by the listener (connection problems).
        /// </summary>
        protected readonly ExceptionTracker ListenerExceptions = new ExceptionTracker();
        /// <summary>
        /// Exceptions thrown by request handlers.
        /// </summary>
        protected readonly ExceptionTracker HandlerExceptions = new ExceptionTracker();
        /// <summary>
        /// Exceptions thrown while handling requests (outside of handlers).
        /// </summary>
        protected readonly ExceptionTracker RequestExceptions = new ExceptionTracker();
        /// <summary>
        /// Exceptions thrown by session close events.
        /// </summary>
        protected readonly ExceptionTracker SessionCloseExceptions = new ExceptionTracker();

        #endregion//Error tracking

        static readonly Byte[] Dummy = GC.AllocateUninitializedArray<Byte>(16384);

        #region Compression


        static bool GZipToDeflate(HttpRequestData i)
        {
            var s = i.Stream;
            if (s != null)
            {
                if (!s.CanSeek)
                    return false;
                i.ChangeStream(new TransformGZipToDeflateStream(s, true));
                return true;
            }
            i.ChangeMem(TransformGZipToDeflateStream.GetDeflateData(i.Mem));
            return true;
        }

        async Task<String> Compress(ICompEncoder encoder, CompEncoderLevels level, HttpRequestData i)
        {
            var s = i.Stream;
            if (s != null)
            {
                i.ChangeMem(await encoder.GetCompressedAsync(s, level, true).ConfigureAwait(false));
                return encoder.HttpCode;
            }
            var b = i.Mem;
            var compData = encoder.GetCompressed(b.Span, level, true);
            var size = compData.Length;
            if ((size > 0) && (size < b.Length))
            {
                i.ChangeMem(compData);
                return encoder.HttpCode;
            }
            return null;
        }


        /// <summary>
        /// The max size of data in memory that <see cref="CompressToOutput"/> compresses to a pooled buffer (sent with a Content-Length)
        /// </summary>
        const int MaxBufferedCompressSize = 256 << 10;

        /// <summary>
        /// The compressed bytes of recent uncached responses (per session), see <see cref="CompressToOutput"/>
        /// </summary>
        readonly CompressedOutputCache CompressedOutputs = new();

        /// <summary>
        /// Compress the data of a response that isn't cached to the output.
        /// Data in memory (up to <see cref="MaxBufferedCompressSize"/>) is compressed to a pooled buffer first, so the response gets a Content-Length
        /// (not a chunked response: no chunk framing, and HttpListener doesn't send a last chunk in a call of its own) and is written at once.
        /// </summary>
        async Task CompressToOutput(ICompEncoder encoder, CompEncoderLevels level, HttpRequestData i, HttpServerRequest data, long session)
        {
            var output = data.OutputStream;
            if (i.Stream == null)
            {
                var mem = i.Mem;
                var len = mem.Length;
                if (len <= MaxBufferedCompressSize)
                {
                    //  The same data as a recent response to this session: send the same compressed bytes
                    ulong key = 0;
                    var cacheable = len <= CompressedOutputCache.MaxLength;
                    if (cacheable)
                    {
                        key = CompressedOutputCache.GetKey(mem.Span, session, encoder, level);
                        var cached = CompressedOutputs.TryGet(key, mem.Span, session, encoder, level);
                        if (cached != null)
                        {
                            data.SetResContentLength(cached.Length);
                            if (cached.Length > 0)
                                await output.WriteAsync(cached).ConfigureAwait(false);
                            return;
                        }
                    }
                    //  Room for incompressible data (the encoders add less than this to the input)
                    var max = len + (len >> 3) + 1024;
                    var buf = ArrayPoolStream.Rent(max);
                    try
                    {
                        int n;
                        try
                        {
                            n = encoder.Compress(mem.Span, buf.AsSpan(0, max), level);
                        }
                        catch (ArgumentException)
                        {
                            //  Didn't fit: streamed below
                            n = -1;
                        }
                        if (n >= 0)
                        {
                            if (cacheable)
                                CompressedOutputs.Add(key, mem.Span, buf.AsSpan(0, n), session, encoder, level);
                            data.SetResContentLength(n);
                            if (n > 0)
                                await output.WriteAsync(buf.AsMemory(0, n)).ConfigureAwait(false);
                            return;
                        }
                    }
                    finally
                    {
                        ArrayPoolStream.Return(buf);
                    }
                }
            }
            await Compress(encoder, level, i, output).ConfigureAwait(false);
        }

        Task Compress(ICompEncoder encoder, CompEncoderLevels level, HttpRequestData i, Stream output)
        {
            var s = i.Stream;
            return s == null ? encoder.CompressAsync(i.Mem, output, level) : encoder.CompressAsync(s, output, level);
        }


        async Task Decompress(ICompDecoder decoder, HttpRequestData i)
        {
            var s = i.Stream;
            i.ChangeMem(s == null ? decoder.GetDecompressed(i.Mem.Span) : await decoder.GetDecompressedAsync(s).ConfigureAwait(false));
        }

        Task Decompress(ICompDecoder decoder, HttpRequestData i, Stream output)
        {
            var s = i.Stream;
            return s == null ? decoder.DecompressAsync(i.Mem, output) : decoder.DecompressAsync(s, output);
        }

        #endregion//Compression

        #region Cache


        /// <summary>
        /// TODO: Prune cache (remove expired and unused entriesd)
        /// </summary>
        readonly LowAllocConcurrentDictionary<String, HttpCacheEntry> Cache = new(StringComparer.Ordinal);

        /// <summary>
        /// Set an entry in a session cache, or in the global cache if sessionCache is null
        /// </summary>
        void SetCached(ConcurrentDictionary<String, HttpCacheEntry> sessionCache, String cacheKey, HttpCacheEntry entry)
        {
            if (sessionCache != null)
                sessionCache[cacheKey] = entry;
            else
                Cache[cacheKey] = entry;
        }

        static ReadOnlyMemory<Byte> CloneMemory(ReadOnlyMemory<Byte> mem)
        {
            var t = GC.AllocateUninitializedArray<Byte>(mem.Length);
            mem.Span.CopyTo(t);
            return t;
        }

        /// <summary>
        /// Save a response in the request cache
        /// </summary>
        /// <param name="sessionCache">The cache of the session to save in, null to save in the global cache (<see cref="Cache"/>)</param>
        /// <param name="cacheKey">The cache key</param>
        /// <param name="expires">When the entry expires</param>
        /// <param name="nowT">The time now (ticks)</param>
        /// <param name="etag">The etag of the source</param>
        /// <param name="i">The response data</param>
        /// <param name="req">The request (the response headers to cache)</param>
        /// <param name="localUrl">The local url (used by the invalidation)</param>
        async Task SaveToCache(ConcurrentDictionary<String, HttpCacheEntry> sessionCache, String cacheKey, DateTime expires, long nowT, String etag, HttpRequestData i, HttpServerRequest req, String localUrl)
        {
            using (PerfMon.Track(nameof(SaveToCache)))
            {
                var exp = expires.Ticks;
                var s = i.Stream;
                if (s != null)
                {
                    var nd = await s.ReadAllMemoryAsync().ConfigureAwait(false);
                    i.ChangeMem(nd);
                    SetCached(sessionCache, cacheKey, new HttpCacheEntry(nowT, exp, etag, req, GetCacheHeaders(req), nd, localUrl));
                    return;
                }
                var mem = i.Mem;
                if (!i.IsMapped)
                {
                    SetCached(sessionCache, cacheKey, new HttpCacheEntry(nowT, exp, etag, req, GetCacheHeaders(req), i.Mem, localUrl));
                    return;
                }
                //  Really save?
                //var t = CloneMemory(mem);
                //i.ChangeMem(t);
                //cache[cacheKey] = new HttpCacheEntry(nowT, exp, etag, req, t, localUrl);
            }
        }

        /// <summary>
        /// Invalidate the cache, this does not invalidate per session cache entries
        /// </summary>
        [WebApi("admin/{0}")]
        [WebApiAuth(Roles.Ops)]
        public void InvalidateCache()
        {
            Cache.Clear();
        }

        /// <summary>
        /// Invalidate the global cache and the cache of every session: the call to use after a change that the cached answers of an api
        /// depend on. An api with [WebApiRequestCache] that takes an HttpServerRequest (or is per user) is cached per SESSION, which
        /// <see cref="InvalidateCache(Func{string, bool})"/> alone doesn't reach (AS7-12).
        /// </summary>
        /// <param name="shouldInvalidate">A function to determine if the entry should be cleared, the string is the local url (null: every entry)</param>
        public void InvalidateCacheEverywhere(Func<String, bool> shouldInvalidate = null)
        {
            if (shouldInvalidate == null)
            {
                InvalidateCache();
                InvalidateAllSessionCaches();
                return;
            }
            InvalidateCache(shouldInvalidate);
            InvalidateAllSessionCaches(shouldInvalidate);
        }

        /// <summary>
        /// Invalidate the cached answers of apis, globally and in every session: call it from a create / update / delete api (UX guide
        /// FBK-10) with the names of the apis whose answers the change makes stale (ex: the table api of the rows), so the next read,
        /// the page's refresh right after the change, gets the new data instead of an answer cached by [WebApiRequestCache].
        /// An entry matches when the last segment of its local url is one of the names (case insensitive), ex: "PhonesTable" matches
        /// "Api/Hypnos/PhonesTable". Apis without a request cache have nothing to invalidate (the call is cheap: one pass over the caches).
        /// </summary>
        /// <param name="apiNames">The api names (method names, or the last segment of the url of the api)</param>
        public void InvalidateApiCache(params String[] apiNames)
        {
            if ((apiNames == null) || (apiNames.Length <= 0))
                return;
            InvalidateCacheEverywhere(url => IsApiUrl(url, apiNames));
        }

        /// <summary>
        /// True when the last segment of the local url is one of the names (case insensitive)
        /// </summary>
        static bool IsApiUrl(String localUrl, String[] apiNames)
        {
            if (String.IsNullOrEmpty(localUrl))
                return false;
            var s = localUrl.AsSpan();
            var q = s.IndexOf('?');
            if (q >= 0)
                s = s.Slice(0, q);
            s = s.TrimEnd('/');
            var i = s.LastIndexOf('/');
            if (i >= 0)
                s = s.Slice(i + 1);
            foreach (var n in apiNames)
                if ((n != null) && s.Equals(n, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>
        /// Invalidate the cache if the predicate returns true, this does not invalidate per session cache entries
        /// (see <see cref="InvalidateCacheEverywhere"/>)
        /// </summary>
        /// <param name="shouldInvalidate">A function to determine if the entry should be cleared, the string is the local url</param>
        public void InvalidateCache(Func<String, bool> shouldInvalidate)
        {
            var c = Cache;
            List<String> l = [];
            foreach (var x in c)
            {
                if (!shouldInvalidate(x.Value.LocalUrl))
                    continue;
                l.Add(x.Key);
            }
            foreach (var x in l)
                c.TryRemove(x, out var _);
        }

        /// <summary>
        /// Invalidate all session caches, this does not invalidate the "global" cache
        /// </summary>
        [WebApi("admin/{0}")]
        [WebApiAuth(Roles.Ops)]
        public void InvalidateAllSessionCaches()
        {
            foreach (var s in Sessions.Values)
                s.InvalidateCache();
        }

        /// <summary>
        /// Invalidate all session caches if the predicate returns true, this does not invalidate the "global" cache
        /// </summary>
        /// <param name="shouldInvalidate">A function to determine if the entry should be cleared, the string is the local url</param>
        public void InvalidateAllSessionCaches(Func<String, bool> shouldInvalidate)
        {
            foreach (var s in Sessions.Values)
                s.InvalidateCache(shouldInvalidate);
        }

        /// <summary>
        /// Invalidate all user session caches, this does not invalidate the "global" cache
        /// </summary>
        /// <param name="userGuid">The user to invalidate caches for</param>
        public void InvalidateUserSessionCaches(String userGuid)
        {
            if (!UserSessions.TryGetValue(userGuid, out var userData))
                return;
            foreach (var s in userData.Sessions.Keys)
                s.InvalidateCache();
        }

        /// <summary>
        /// Invalidate all user session caches the predicate returns true, this does not invalidate the "global" cache
        /// </summary>
        /// <param name="userGuid">The user to invalidate caches for</param>
        /// <param name="shouldInvalidate">A function to determine if the entry should be cleared, the string is the local url</param>
        public void InvalidateUserSessionCaches(String userGuid, Func<String, bool> shouldInvalidate)
        {
            if (!UserSessions.TryGetValue(userGuid, out var userData))
                return;
            foreach (var s in userData.Sessions.Keys)
                s.InvalidateCache(shouldInvalidate);
        }

        #endregion//Cache

        /// <summary>
        /// Get push messages for the current session, blocks until a message is pushed or the keep alive time has passed (long polling).
        /// Every concurrent request (ex: one per browser tab) gets the messages.
        /// </summary>
        /// <param name="events">The message types to fetch and the change counter</param>
        /// <param name="request">The request</param>
        /// <returns>List of messages and the new change counter, null if nothing changed</returns>
        [WebApi("application/{0}")]
        public async Task<MessageStreamResponse> GetMessages(MessageStreamRequest events, HttpServerRequest request)
        {
            if (StopMessages)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                return null;
            }
            var res = await request.Session.GetMessages(events).ConfigureAwait(false);
            if (res != null)
                res.Prefix = request.Prefix;
            return res;
        }



        #region Language


        /// <summary>
        /// Get a list of the supported languages
        /// </summary>
        /// <returns>The list of supported languages.
        /// null = No language support</returns>
        [WebApi("application/{0}")]
        [WebApiClientCache(1)]
        [WebApiRequestCacheStatic]
        public async Task<String[]> GetSupportedLanguages()
        {
            var t = Translator;
            var l = TargetLanguages;
            if (l == null) 
            {
                if (t != null)
                    l = (await t.GetSupportedTargetLanguages().ConfigureAwait(false))?.ToArray() ?? Array.Empty<String>();
                else
                    l = IsoLanguage.Common;
                TargetLanguages = l;
                TargetLanguagesSet = ReadOnlyData.Set(l);
            }
            if (l == null)
                return null;
            return l.Length <= 0 ? null : l;
        }

        readonly FastMemCache<String, LanguageInfo[]> LocalizedLanguagesCache = new FastMemCache<string, LanguageInfo[]>(TimeSpan.FromDays(1));

        /// <summary>
        /// Get a list of the supported languages, with meta information localized to the session language.
        /// </summary>
        /// <param name="context">The request</param>
        /// <returns>The list of supported languages.
        /// null = No language support</returns>
        [WebApi("application/{0}")]
        [WebApiClientCache(1)]
        [WebApiRequestCacheStatic]
        public ValueTask<LanguageInfo[]> GetLocalizedLanguages(HttpServerRequest context)
            => LocalizedLanguagesCache.GetOrUpdateAsync(context.Session.Language, async cl =>
                {
                    var langs = await GetSupportedLanguages().ConfigureAwait(false);
                    if (langs == null)
                        return null;
                    if (langs.Length <= 0)
                        return Array.Empty<LanguageInfo>();
                    cl = context.Session.Language;
                    var d = await langs.ConvertAsyncValue(lang => GetLocalizedLanguage(lang, cl)).ConfigureAwait(false);
                    return d;
                });

        readonly FastMemCache<String, LanguageInfo> LocalizedLangCache = new FastMemCache<string, LanguageInfo>(TimeSpan.FromDays(1));

        /// <summary>
        /// Get localized language information (cached for a day).
        /// </summary>
        /// <param name="info">The ISO code of the language to describe</param>
        /// <param name="toLanguage">The language to localize the information to</param>
        /// <returns>The language information</returns>
        public ValueTask<LanguageInfo> GetLocalizedLanguage(String info, String toLanguage)
            => LocalizedLangCache.GetOrUpdateAsync(String.Concat(info, '_', toLanguage), cl =>
                OneLang(Translator, info, toLanguage)
            );


        static async Task<LanguageInfo> OneLang(ITranslator tr, String iso, String currentLang)
        {
            var li = IsoLanguage.TryGetName(iso);
            if (li == null)
                return new LanguageInfo(iso, iso, iso, iso, null);
            var name = li.Name.SplitFirst(',', false);
            var com = li.Comment;
            if (tr == null)
                return new LanguageInfo(iso, name, name, name, com);
            var context =
                String.IsNullOrEmpty(com)
                ?
                String.Concat("This is the english name of the language \"", name, "\" with the ISO code \"", iso, '"')
                :
                String.Concat("This is the english name of the language \"", name, "\" with the ISO code \"", iso, "\" and comment: ", com)
                ;
            //  TranslateSafe: a translation that fails (ex: the translator is down) keeps the english text, so one failure never fails the whole list
            var n = await tr.TranslateSafe(name, currentLang, "en", context, TranslationEffort.High, TranslationCacheRetention.Long).ConfigureAwait(false);
            var ln = await tr.TranslateSafe(name, iso, "en", context, TranslationEffort.High, TranslationCacheRetention.Long).ConfigureAwait(false);
            if (!String.IsNullOrEmpty(com))
                com = await tr.TranslateSafe(com, currentLang, "en",
                    String.Concat("This are the comments (remarks) for the language \"", name, "\" with the ISO code \"", iso, '"'),
                    TranslationEffort.High, TranslationCacheRetention.Long).ConfigureAwait(false);
            return new LanguageInfo(iso, name, n, ln, com);
        }

        /// <summary>
        /// The languages a user can switch to (the language choice of the app shell's settings menu): the localized languages when this
        /// service translates its texts (it has a translator), else null (without a translator the texts stay as written, so the shell
        /// offers no choice).
        /// </summary>
        /// <param name="context">The request</param>
        /// <returns>The languages (see <see cref="GetLocalizedLanguages"/>), null when the service doesn't translate</returns>
        [WebApi("application/{0}")]
        [WebApiClientCache(1)]
        public async Task<LanguageInfo[]> GetSelectableLanguages(HttpServerRequest context)
        {
            if (Translator == null)
                return null;
            var l = await GetLocalizedLanguages(context).ConfigureAwait(false);
            return (l == null || l.Length <= 1) ? null : l;
        }


        /// <summary>
        /// Change the language of the session (and the preferred language of the logged in user, if any).
        /// A refresh message is sent to the session, or to all sessions of the user if the user's language was changed.
        /// </summary>
        /// <param name="languageCode">The new language code, must be one of <see cref="GetSupportedLanguages"/>.
        /// A two letter ISO 639-1 code with an optional hyphen followed by an ISO 3166 Alpha 2 country code.
        /// Examples:
        /// "fr", "en-US", "en-GB", "es-ES", "es-MX"
        /// </param>
        /// <param name="context">The request</param>
        /// <returns>True</returns>
        /// <exception cref="Exception">Thrown if the language isn't supported</exception>
        [WebApi("application/{0}")]
        public async Task<bool> SetLanguage(String languageCode, HttpServerRequest context)
        {
            await GetSupportedLanguages().ConfigureAwait(false);
            if (!TargetLanguagesSet.Contains(languageCode))
                throw new Exception("Language " + languageCode + " is not supported!");
            var s = context.Session;
            s.Language = languageCode;
            s.LanguageTimeStamp = DateTime.UtcNow;
            s.InvalidateCache();
            var auth = s.Auth;
            if (auth == null)
            {
                s.PushMessage(MessageRefresh);
                return true;
            }
            if (await auth.Auth.SetLanguage(auth.Guid, languageCode).ConfigureAwait(false))
                PushMessageUser(s, MessageRefresh);
            else
                s.PushMessage(MessageRefresh);
            return true;
        }

        /// <summary>
        /// Get the current language of the session.
        /// </summary>
        /// <param name="context">The request</param>
        /// <returns>The language code</returns>
        [WebApiClientCache(1)]
        [WebApi("application/{0}")]
        public String GetLanguage(HttpServerRequest context)
            => context.Session.Language;


        /// <summary>
        /// null = No lang support
        /// </summary>
        String[] TargetLanguages;
        IReadOnlySet<String> TargetLanguagesSet;



        /// <summary>
        /// Check if a language is supported
        /// </summary>
        /// <param name="lang">The ISO 639-1 language code of the language with an optional two letter ISO 3166-A2 country code separated by a hyphen ('-')</param>
        /// <returns>True if language is supported</returns>
        public async Task<bool> IsSupportedLanguage(String lang)
        {
            await GetSupportedLanguages().ConfigureAwait(false);
            var s = TargetLanguagesSet;
            if (s == null)
                return false;
            return s.Contains(lang);
        }


        #endregion//Language


        bool StopMessages;

        /// <summary>
        /// Called by <see cref="Dispose"/> (after the shutdown message has been pushed), override to dispose the listener.
        /// </summary>
        protected virtual void OnDispose()
        {
        }

        /// <summary>
        /// Stop the server: stops message polling, pushes "server.shutdown" to all sessions, calls <see cref="OnDispose"/> and removes added firewall rules (if configured).
        /// </summary>
        public void Dispose()
        {
            StopMessages = true;
            PushMessageAllSessions(MessageServerShutDown);
            OnDispose();
            PruneTask.Dispose();
            Jobs.Dispose();
            var firewallRules = FirewallRules;
            if (firewallRules != null)
            {
                if (firewallRules.Count > 0)
                {
                    var msg = Msg;
                    msg?.AddMessage(Prefix + "Deleting firewall rules");
                    using (msg?.Tab())
                    {
                        var firewallHandler = FirewallHandler;
                        while (firewallRules.TryPop(out var rule))
                            firewallHandler.Remove(rule, msg, Prefix);
                    }
                }
            }
            Interlocked.Exchange(ref SvgFaviconBitmapRenderer, null)?.Dispose();
            DataRefsGlobal.Dispose();
            DataRefsAnyUser.Dispose();
        }


        /// <summary>
        /// Raise <see cref="OnCancel"/>.
        /// </summary>
        protected void InvokeCancel() => OnCancel?.Invoke();


        /// <summary>
        /// Called when incoming request should exit as quick as possible
        /// </summary>
        public event Action OnCancel;

        #region Debug


        /// <summary>
        /// The legacy menu path of the http server debug tables (Development / Web server), kept for other services.
        /// The framework's own tables use the main menu folders below.
        /// </summary>
        public const String MenuPath = "Debug/Http Server/{0}";

        /// <summary>
        /// Main menu folder id: run time information (logs, performance, statistics, sessions, audit), mostly for Ops.
        /// </summary>
        public const String MenuMonitoring = "Monitoring";

        /// <summary>
        /// Main menu folder id: operational tools (caches, folder sync, reverse proxy ...), mostly for Ops.
        /// </summary>
        public const String MenuOperations = "Operations";

        /// <summary>
        /// Main menu folder id: user, API key and password administration (shown as "Administration").
        /// </summary>
        public const String MenuAdministration = "Admin";

        /// <summary>
        /// Main menu folder id: reference data (countries, currencies, languages, MIME types ...).
        /// </summary>
        public const String MenuData = "Data";

        /// <summary>
        /// Main menu folder id: developer tools (shown as "Development"); the id stays "Debug" so items of other services that use "Debug/..." land here.
        /// </summary>
        public const String MenuDevelopment = "Debug";


        /// <summary>
        /// Send a message to the current session, just use for testing.
        /// If the server is compiled using debug, "Test", "TestA", "TestB", "TestC" can be used and will be sent to clients.
        /// </summary>
        /// <param name="message">The message text to send (no data is possible)</param>
        /// <param name="request"></param>
        [WebApi("application/debug/{0}")]
        [WebApiAuth(Roles.Debug)]
        public void SendSessionMessage(String message, HttpServerRequest request) => request.Session.PushMessage(new PushMessage(message));

        /// <summary>
        /// Send a message to the current user (all sessions where the current user is logged in), just use for testing
        /// If the server is compiled using debug, "Test", "TestA", "TestB", "TestC" can be used and will be sent to clients.
        /// </summary>
        /// <param name="message">The message text to send (no data is possible)</param>
        /// <param name="request"></param>
        [WebApi("application/debug/{0}")]
        [WebApiAuth(Roles.Debug)]
        public void SendUserMessage(String message, HttpServerRequest request) => request.Server.PushMessageUser(request.Session, new PushMessage(message));

        /// <summary>
        /// Send a message to all session with a logged in user, just use for testing
        /// If the server is compiled using debug, "Test", "TestA", "TestB", "TestC" can be used and will be sent to clients.
        /// </summary>
        /// <param name="message">The message text to send (no data is possible)</param>
        /// <param name="request"></param>
        [WebApi("application/debug/{0}")]
        [WebApiAuth(Roles.Debug)]
        public void SendAllUsersMessage(String message, HttpServerRequest request) => request.Server.PushMessageAllUsers(new PushMessage(message));

        /// <summary>
        /// Send a message to all sessions, just use for testing
        /// If the server is compiled using debug, "Test", "TestA", "TestB", "TestC" can be used and will be sent to clients.
        /// </summary>
        /// <param name="message">The message text to send (no data is possible)</param>
        /// <param name="request"></param>
        [WebApi("application/debug/{0}")]
        [WebApiAuth(Roles.Debug)]
        public void SendAllSessionsMessage(String message, HttpServerRequest request) => request.Server.PushMessageAllSessions(new PushMessage(message));

        /// <summary>
        /// Get all active (and recently expired) sessions, the tokens are redacted.
        /// </summary>
        /// <param name="r">Table parameters</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The table data</returns>
        //  The summary (and remarks) of a menu table is its menu tool tip (WebMenuTable without a description: XmlDoc().ToTitle()), so it
        //  stays the original user sentence (S5-A-12, D26). Developer notes:
        //  - Sessions are identified by the session id (TokenHash, the hash of the token), the tokens themselves are never shown.
        //  - An active session of a signed in user (other than your own) can be ended with its "End session" action (EndSession); the
        //    caller's own session has IsCurrent true (a hidden column, for a "you" mark); ended and expired sessions stay listed
        //    (Expired) for a while. The latest activity is first by default.
        //  - The response is cached per session for 4 seconds (the method takes a HttpServerRequest, the end action depends on the
        //    caller's session).
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        [WebApiClientCache(5)]
        [WebApiRequestCache(4)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, MenuMonitoring + "/{0}", "Active sessions", null, "IconTableSession", 20)]
        public TableData ActiveSessions(TableDataRequest r, HttpServerRequest context)
        {
            var n = DateTime.UtcNow;
            HashSet<HttpSession> seen = new HashSet<HttpSession>(ReferenceEqualityComparer.Instance);
            var own = context?.Session;
            var flags = HaveIsoFlags;
            //  Default order: the latest activity first (SessionDebugData has a TableDataDefaultOrder).
            //  Sessions are identified by the hash of the token (TokenHash), the token itself is never part of the table (so filtering and sorting can't reveal it)
            return TableDataTools.Get(r, 5000, Sessions.Values.Where(seen.Add).Select(x => GetSessionDebugData(x, n, own, flags))
                .Concat(ExpiredSessions.Where(seen.Add).Select(x => GetEndedSessionDebugData(x, n, flags))));
        }

        /// <summary>
        /// The debug data of an active session (with the end token when it can be ended by the caller, and the ban info)
        /// </summary>
        SessionDebugData GetSessionDebugData(HttpSession x, DateTime n, HttpSession own, bool flags) => SetSecurityInfo(new SessionDebugData(x, n, false, null, flags)
        {
            //  End session: only active sessions with a signed in user, never the caller's own (sign out instead).
            //  Ending an anonymous session is pointless: the browser just starts a new one with its next request (ex: the
            //  signed out page of a user whose session was ended polls the user state, so it shows up as a new anonymous session)
            EndToken = (x == own) || (x.Auth == null) ? null : SessionEndToken(x),
            IsCurrent = x == own,
        }, x, n.Ticks);

        /// <summary>
        /// The debug data of an ended (or expired) session, with the ban info (a ban of its address can still be lifted)
        /// </summary>
        SessionDebugData GetEndedSessionDebugData(HttpSession x, DateTime n, bool flags)
            => SetSecurityInfo(new SessionDebugData(x, n, true, ClosedSessionUsers.TryGetValue(x, out var u) ? u : null, flags), x, n.Ticks);

        /// <summary>
        /// Get the details of a session from its id (the hash of the session token, as shown in logs, audits and the active sessions table).
        /// Active sessions are found directly, recently ended or expired sessions (still listed by the active sessions table) are searched.
        /// </summary>
        /// <param name="tokenHash">The session id (<see cref="HttpSession.TokenHash"/>, 32 chars)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The session details</returns>
        /// <exception cref="HttpResponseException">400: the id is missing or malformed; 404: no active or recently ended session has that id (it may have expired, or the user signed in, which gives the session a new id)</exception>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        [WebApiClientCache(2)]
        [WebApiRequestCache(2)]
        public SessionDebugData SessionDetails(String tokenHash, HttpServerRequest context)
        {
            tokenHash = tokenHash?.Trim();
            if (String.IsNullOrEmpty(tokenHash) || (tokenHash.Length != HttpSession.TokenHashLength))
                throw new HttpResponseException(400, "A session id (" + HttpSession.TokenHashLength + " chars) is required");
            var n = DateTime.UtcNow;
            var flags = HaveIsoFlags;
            var s = FindSessionByTokenHash(tokenHash);
            if (s != null)
                return GetSessionDebugData(s, n, context?.Session, flags);
            foreach (var x in ExpiredSessions)
            {
                if (String.Equals(x.TokenHash, tokenHash, StringComparison.Ordinal))
                    return GetEndedSessionDebugData(x, n, flags);
            }
            throw new HttpResponseException(404, "No active or recently ended session has that id (it may have expired, or a sign in gave it a new id)");
        }


        /// <summary>
        /// Show a table with active users and their sessions.
        /// </summary>
        /// <param name="r">Table parameters</param>
        /// <returns>The table data</returns>
        /// <remarks>Sessions are shown by their id (the hash of the session token, <see cref="HttpSession.TokenHash"/>), never by the token.</remarks>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        [WebApiClientCache(5)]
        [WebApiRequestCache(4)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, MenuMonitoring + "/{0}", "Active users", null, "IconTableUsers", 21)]
        public TableData ActiveUsers(TableDataRequest r)
        {
            var nt = DateTime.UtcNow.Ticks;
            return TableDataTools.Get(r, 5000, UserSessions.Values.Select(x => new UserDebugData(x, nt)));

        }

        /// <summary>
        /// Get the entries of the global request cache.
        /// </summary>
        /// <param name="r">Table parameters</param>
        /// <returns>The table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        [WebApiClientCache(5)]
        [WebApiRequestCache(4)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, MenuOperations + "/{0}", "Cache entries", null, "IconTableCache", 10)]
        public TableData CacheEntries(TableDataRequest r)
        {
            var n = DateTime.UtcNow;
            var flags = HaveIsoFlags;
            return TableDataTools.Get(r, 5000, Cache.Select(x => new CacheData(x, n, flags)));
        }

        /// <summary>
        /// Get the entries of the request cache of the current session.
        /// </summary>
        /// <param name="r">Table parameters</param>
        /// <param name="context">The request</param>
        /// <returns>The table data</returns>
        /// <remarks>The response is cached per session for 4 seconds (the method takes a <see cref="HttpServerRequest"/>, so the request cache is per session).</remarks>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        [WebApiClientCache(5)]
        [WebApiRequestCache(4)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, MenuOperations + "/{0}", "Session cache entries", null, "IconTableCache", 11)]
        public TableData SessionCacheEntries(TableDataRequest r, HttpServerRequest context)
        {
            var n = DateTime.UtcNow;
            var flags = HaveIsoFlags;
            return TableDataTools.Get(r, 5000, context.Session.Cache.Nullable().Select(x => new CacheData(x, n, flags)));
        }


        /// <summary>
        /// The mime mappings (extension to mime type) used by the web server.
        /// </summary>
        /// <param name="r">Table parameters</param>
        /// <returns>The table data</returns>
        [WebApi("debug/data/{0}")]
        [WebApiAuth(Roles.DevAdminOps)]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, MenuData + "/{0}", "MIME mapping", null, "icons/file_types.svg", 20)]
        public TypedTableData<MimeTypeMap.ExtensionEntry> MimeMappingTable(TableDataRequest r)
            => TableDataTools.GetTyped(r, 30000, MimeTypeMap.AllExtensionEntries);

        /// <summary>
        /// All mime types that the web server recognizes.
        /// </summary>
        /// <param name="r">Table parameters</param>
        /// <returns>The table data</returns>
        [WebApi("debug/data/{0}")]
        [WebApiAuth(Roles.DevAdminOps)]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, MenuData + "/{0}", "MIME types", null, "icons/world.svg", 21)]
        public TypedTableData<MimeTypeMap.MimeEntry> MimeTypesTable(TableDataRequest r)
            => TableDataTools.GetTyped(r, 30000, MimeTypeMap.AllMimeEntries);


        #endregion //Debug



    }

}
