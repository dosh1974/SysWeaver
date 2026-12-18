using System;

namespace SysWeaver.Net
{
    /// <summary>
    /// Parameters common to all <see cref="HttpServerBase"/> implementations (sessions, auth, templates, languages, rate limits etc).
    /// </summary>
    public class HttpServerBaseParams
    {

        /// <inheritdoc/>
        public override string ToString() => String.Concat("Session keep alive for: ", SessionExtendLifetime, " minutes, session cookie lifetime: ", SessionCookieLifetime, " minutes");

        /// <summary>
        /// Enable performance monitoring (not read by <see cref="HttpServerBase"/>, implementations may use it).
        /// </summary>
        public bool PerMon = true;

        /// <summary>
        /// The session cookie name, EnvInfo variables may be used (ex: "[AppName]"), an empty string uses the default.
        /// Non-ASCII chars are escaped. Setting this to null disables the session cookie, every request then gets a new session (as for a client that doesn't store cookies).
        /// </summary>
        public String SessionCookieName = "SysWeaver.Session.[AppName]";

        /// <summary>
        /// The device id cookie name, EnvInfo variables may be used, an empty string uses the default.
        /// The device id is a random value that is stored in a cookie (max one year) and reported in the session data.
        /// </summary>
        public String DeviceIdCookieName = "SysWeaver.DeviceId";

        /// <summary>
        /// Lifetime of the session cookie in minutes (capped to one year), at least 10 * <see cref="SessionExtendLifetime"/> + 30 minutes.
        /// The server side session expires earlier if it's not used (see <see cref="SessionExtendLifetime"/>), a cookie of an expired session is useless (a new session is created).
        /// The cookie is only set when a session starts (or its token is rotated, ex: at a sign in), so this is also the longest time a continuously used session can live.
        /// Default 7 days (it used to be one year).
        /// </summary>
        public int SessionCookieLifetime = 7 * 24 * 60;

        /// <summary>
        /// The SameSite attribute of the session and device id cookies: "Lax" (default), "Strict" or empty (no attribute, the browser default).
        /// "Lax": the cookies are sent for requests from this site and for top level navigations from other sites (ex: a link in an email opens the app signed in),
        /// but not for requests that other sites make (images, forms, fetch, frames on another site): a basic cross site request forgery protection.
        /// "Strict": the cookies are not even sent when following a link from another site (the user appears signed out on the first page).
        /// Ignored when <see cref="CorsCookies"/> is true (that uses "SameSite=None;Secure").
        /// The "Secure" attribute is added for https requests (see <see cref="SecureCookies"/>).
        /// </summary>
        public String CookieSameSite = "Lax";

        /// <summary>
        /// If true the session and device id cookies always get the "Secure" attribute (the browser only sends them over https).
        /// If false (the default) "Secure" is added when the request is https: the connection is https, or a trusted proxy (<see cref="TrustedProxies"/>)
        /// says that the client used https ("X-Forwarded-Proto: https").
        /// Set it to true when the server is only reached through a proxy that ends TLS and doesn't send these headers.
        /// </summary>
        public bool SecureCookies;

        /// <summary>
        /// Who may show the pages of this server in a frame (clickjacking protection): the value of the Content-Security-Policy "frame-ancestors" directive that is sent with every response.
        /// "'self'" (default): only pages of this site (same scheme, host and port) may frame it (also sends "X-Frame-Options: SAMEORIGIN" for old browsers).
        /// "'none'": never in a frame (also sends "X-Frame-Options: DENY").
        /// A space separated list of sources allows other sites, ex: "'self' https://portal.mydomain.com https://*.mydomain.com" (no X-Frame-Options is sent then).
        /// Null, empty or "*" sends no header (anyone may frame the site, the old behaviour).
        /// </summary>
        public String FrameAncestors = "'self'";

        /// <summary>
        /// If true (the default) every response has "X-Content-Type-Options: nosniff": browsers never guess another content type than the one sent
        /// (an uploaded text file can't run as a script, a json answer can't be read as html).
        /// </summary>
        public bool NoSniff = true;

        /// <summary>
        /// The Referrer-Policy header of every response, null or empty sends none (the browser's default).
        /// Default "strict-origin-when-cross-origin": other sites only see the origin of a page that links to them, never its path or query
        /// (where tokens of links may be), and nothing is sent from https to http.
        /// </summary>
        public String ReferrerPolicy = "strict-origin-when-cross-origin";

        /// <summary>
        /// The Cross-Origin-Opener-Policy header of every response, null or empty sends none.
        /// Default "same-origin-allow-popups": a page of another site that opened this one (or that this one navigated to) gets no handle to its window,
        /// while popups this site opens (ex: the sign in window of an external authorizer) still work.
        /// </summary>
        public String CrossOriginOpenerPolicy = "same-origin-allow-popups";

        /// <summary>
        /// The Permissions-Policy header of every response, null or empty (the default) sends none.
        /// Ex: "camera=(), microphone=(), geolocation=(), payment=()" turns these browser features off for the site and every frame in it;
        /// leave out the features the site uses (ex: "camera=(self)" for a page that takes pictures).
        /// </summary>
        public String PermissionsPolicy;

        /// <summary>
        /// The Strict-Transport-Security (HSTS) header, sent with https responses only, and only when the host is a domain name (not an ip address,
        /// "localhost", a ".local", ".localhost", ".lan", ".internal" or ".home.arpa" name or a name without a dot), so a LAN or test server with its own certificate is never locked to it.
        /// After one https visit the browser only uses https for the host (an active attacker can't strip https), until the max-age has passed.
        /// Default "max-age=15552000" (180 days). Add "; includeSubDomains" when every sub domain is https. Null or empty sends none.
        /// </summary>
        public String StrictTransportSecurity = "max-age=15552000";

        /// <summary>
        /// The script policy (Content-Security-Policy directives about scripts) of every response, null or empty for none.
        /// Default: "script-src 'self' 'wasm-unsafe-eval' 'report-sample'; object-src 'none'; base-uri 'self'" ('report-sample' makes the reports show the start of a blocked inline script). Scripts only from this site (no inline scripts, no eval, no
        /// script urls, no plugins, no base url changes), so a script injected into a page (cross site scripting) doesn't run.
        /// The pages' entry point (`&lt;body data-sw-main="xMain()"&gt;`, or the older `onload="xMain()"`) keeps working: sw/core.js calls the function itself.
        /// Only reported unless <see cref="ScriptPolicyEnforced"/> (the browsers send what it would block to "csp-report", the server logs each kind once).
        /// </summary>
        public String ScriptPolicy = "script-src 'self' 'wasm-unsafe-eval' 'report-sample'; object-src 'none'; base-uri 'self'";

        /// <summary>
        /// Extra script sources added to the script-src directive of <see cref="ScriptPolicy"/>, ex: "https://maps.googleapis.com" for a page that loads a script
        /// from another site, or "'unsafe-eval'" for pages that need eval. Null (the default) for none.
        /// </summary>
        public String[] ScriptSources;

        /// <summary>
        /// If true the browsers enforce <see cref="ScriptPolicy"/> (Content-Security-Policy), if false (the default) they only report what it would block
        /// (Content-Security-Policy-Report-Only, see the "script policy would block" warnings in the log). Turn it on when the log shows no such warnings
        /// for the pages of the site.
        /// </summary>
        public bool ScriptPolicyEnforced;

        /// <summary>
        /// Number of minutes to keep the session alive after some form of interaction (at least 1).
        /// Sessions with 3 or fewer requests that have no strongly authenticated user expire after 30 seconds of inactivity.
        /// </summary>
        public int SessionExtendLifetime = 15;

        /// <summary>
        /// The longest time (hours) a sign in lasts, also for a session that is used all the time (it stays signed in by <see cref="SessionExtendLifetime"/>
        /// while it's used): after it the user is signed out and signs in again (the page says "Your sign in has expired"). Limits how long a stolen
        /// session (or a forgotten shared computer) can be used. 0 (the default) for no limit; ex: 168 (a week) for a site with sensitive data.
        /// Doesn't apply to API keys and header auth (they are checked on every request).
        /// </summary>
        public int MaxSignInHours;

        /// <summary>
        /// Roles (tokens, ex: "admin", "debug", "ops", "usermanagement") that a session only gets when the user signed in with a passkey: a sign in with a password
        /// (or a link, a code, a one time token) gives the session the other roles of the user, these are held back (`HttpSession.WithheldTokens`, shown on the
        /// profile page with how to get them: add a passkey, then sign in with it). A stolen or phished password then never reaches the powerful pages.
        /// Null or empty (the default) holds back nothing. Needs the passkey service (SysWeaver.MicroService.PassKey). API keys and header auth are not affected.
        /// </summary>
        public String[] PassKeyRoles;

        /// <summary>
        /// How long (seconds) after the user signed in, or last confirmed who it is (its password with Api/auth/Confirm, or a passkey with
        /// Api/auth/passkey/Verify), the session may make the changes that take over an account without asking again: add a passkey (also with a
        /// QR code), remove a passkey, ask to delete the account or the password. Older sessions get 428 "Confirm it is you" (<see cref="ConfirmRequiredException"/>)
        /// and the page asks for the password or a passkey first. Someone at an unlocked, signed in device can then not add their own passkey.
        /// 0 or less never asks (not recommended). The default is 120 (2 minutes).
        /// </summary>
        public int ConfirmSeconds = 120;

        /// <summary>
        /// If non-null, the page (relative to the site root) to redirect to when a protected resource is requested without any auth.
        /// {0} is replaced with the url encoded original url (the query string of the redirect is removed if the original resource isn't a ".html" page).
        /// If null, a 401 response is sent instead.
        /// </summary>
        public String AuthRedirect = "auth/Login.html?to={0}";

        /// <summary>
        /// Set to false to disable any form of auth using the Authorization header (Basic, Bearer) and the "x-api-key" / "x-goog-api-key" headers.
        /// A user authenticated this way is stored in the session (the session cookie can be used for subsequent requests).
        /// </summary>
        public bool AllowAuthorizationAuth = true;
        
        /// <summary>
        /// The url to redirect to after logouts (currently not used by <see cref="HttpServerBase"/>).
        /// </summary>
        public String LogoutRedirect = "LoggedOut.html";


        /// <summary>
        /// Optional "Key=Value" strings that are available as variables ("${Key}") in text templates.
        /// </summary>
        public String[] Variables;

        /// <summary>
        /// Remove any added firewall rules upon exit
        /// </summary>
        public bool RemoveFirewallOnExit = true;

        /// <summary>
        /// Number of minutes to wait before retrying to get a certificate if it failed during start up.
        /// </summary>
        public int FirstCertRetryMinutes = 5;

        /// <summary>
        /// If true the server starts even if the certificate of a https prefix can't be retrieved during start up (the failure is logged),
        /// a new attempt is made after <see cref="FirstCertRetryMinutes"/> (and then every <see cref="CertRetryMinutes"/>) until it succeeds, the prefix is then bound to the certificate.
        /// If false the server fails to start (the exception is thrown).
        /// </summary>
        public bool StartWithoutCert = true;

        /// <summary>
        /// Number of minutes to wait before retrying to get a certificate if it fails during an update.
        /// </summary>
        public int CertRetryMinutes = 60;


        /// <summary>
        /// An optional array of patterns for files that should be used as text templates (in addition to the built-in ones, ex: "index.html").
        /// These files must contain text stored as UTF-8.
        /// Patterns can use wildcards '*' (matches zero or more) or '?' (matches one).
        /// If the pattern starts with '$' the rest of the pattern is a regular expression.
        /// If the pattern starts with '#' the match should be case insensitive.
        /// If the pattern starts with '$#' the rest of the pattern is a regular expression matched case insensitive.
        /// </summary>
        public String[] Templates;

        /// <summary>
        /// The external root uri (ex: "https://www.mydomain.com/"), used when building absolute links for use outside of a request (ex: in emails).
        /// If null, the local prefix (set by the implementation) or the prefix of the first request that is handled is used (see <see cref="HttpServerBase.ExternalRootUri"/>).
        /// </summary>
        [EditType(EditTypes.Url)]
        public String ExternalRootUri;

        /// <summary>
        /// The proxies that may tell the address of the client (the "X-Forwarded-For" header) and that the client used https ("X-Forwarded-Proto"):
        /// when the connection comes from one of them, <see cref="HttpServerRequest.GetIpAddress"/> is the forwarded client address (and
        /// <see cref="HttpServerRequest.IsForwarded"/> is true). The standard "Forwarded" header is never read (proxies pass a client's one on unchanged).
        /// Every entry is an address ("10.0.0.5", "fd00::1"), a network ("10.0.0.0/8", "fd00::/8"), "loopback" (127.0.0.0/8, ::1)
        /// or "private" (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 169.254.0.0/16, fc00::/7, fe80::/10).
        /// Null (the default) = "loopback" only (a proxy on the same machine). A proxy on another machine must be listed, by its address
        /// (preferred) or network: a client that connects directly from a trusted address can set the headers itself, so only trust addresses where
        /// every machine is a proxy. A forwarding header from an address that isn't trusted is ignored (a warning is logged once).
        /// An empty array = never (the address of the connection is always used).
        /// </summary>
        public String[] TrustedProxies;

        /// <summary>
        /// If true and a translator exists, enable automatic translations of web assets and API responses.
        /// </summary>
        public bool AutoTranslate;

        /// <summary>
        /// Array of languages that are allowed (can be specified in a session).
        /// Auto translation is only valid to one of these (cross sectioned with the supported languages in the translator).
        /// </summary>
        public String[] AllowedLanguages;

        /// <summary>
        /// Allow the session and device id cookies to be sent cross origin ("SameSite=None;Secure", needed when the site is shown in an iframe on another site).
        /// If false the cookies use "HttpOnly" and the SameSite attribute of <see cref="CookieSameSite"/> ("Secure" is added for https requests).
        /// When the site is shown in a frame on another site, also allow that site in <see cref="FrameAncestors"/>.
        /// </summary>
        public bool CorsCookies;

        /// <summary>
        /// Optional, request limiter for the whole server, this applies to ALL calls
        /// </summary>
        public HttpRateLimiterParams ServerLimits;

        /// <summary>
        /// Optional, request limiter for each individual session
        /// </summary>
        public HttpRateLimiterParams SessionLimits;

        /// <summary>
        /// Cross site request forgery protection: an api call (and "logout") of a signed in session (not an API key, no Authorization or API key header)
        /// that the browser says comes from another site is refused (403), unless it has the <see cref="HttpServerBase.ApiRequestHeader"/> header
        /// (added by Sw.Net to every same origin request; another site can't send it without a preflight the server never allows).
        /// "From another site": "Sec-Fetch-Site" is "cross-site" or "same-site" (another sub domain), or, for a browser that doesn't send it,
        /// the "Origin" (or else "Referer") host isn't this site. Requests without any of these headers (other clients) are allowed.
        /// Default true.
        /// </summary>
        public bool CsrfProtection = true;

        /// <summary>
        /// The probe trap: a request that hits no end point for an url that only probes ask for (".env", ".git/config" etc) gets a slow, hostile answer
        /// and the client address is banned for a while, see <see cref="HttpProbeTrapParams"/>. Enabled by default, null disables it.
        /// </summary>
        public HttpProbeTrapParams ProbeTrap = new HttpProbeTrapParams();

        /// <summary>
        /// Request limiter for the whole server of the "auth/redirect" end point (sign in with a one time token from an external authorizer), null for no limit.
        /// Default: 300 requests per minute (at most 20 delayed, for at most 5 seconds).
        /// </summary>
        public HttpRateLimiterParams AuthRedirectLimits = new HttpRateLimiterParams
        {
            Count = 300,
            Duration = 60,
            MaxQueue = 20,
            MaxDelay = 5,
        };

        /// <summary>
        /// Request limiter per client address (IPv6 addresses grouped by their /64 prefix) of the "auth/redirect" end point, null for no limit.
        /// Default: 20 requests per minute (at most 10 delayed, for at most 10 seconds), the same as the sign in API.
        /// </summary>
        public HttpRateLimiterParams AuthRedirectIpLimits = new HttpRateLimiterParams
        {
            Count = 20,
            Duration = 60,
            MaxQueue = 10,
            MaxDelay = 10,
        };

        /// <summary>
        /// The simple intrusion detection: error responses (scanning) and calls to key API's (sign in, audited API's) per client address,
        /// intrusion attempts are audited and shown as problems, see <see cref="IntrusionDetection"/>. Enabled by default, null uses the defaults.
        /// </summary>
        public IntrusionDetectionParams IntrusionDetection;

        /// <summary>
        /// Responses with a known length (in memory or a seekable stream) that are smaller than this number of bytes are sent uncompressed (no Content-Encoding header),
        /// since compressing a few bytes costs more than it saves (the compressed output is often larger than the input).
        /// Pre-compressed data that the client doesn't accept is still decompressed.
        /// Zero (or a negative value) disables this, compressible responses are then always compressed.
        /// </summary>
        public int MinCompressSize = 128;

        /// <summary>
        /// If true, the web client of a DEBUG build also sends api arguments with the release ("optimized") encodings: GET with the json,
        /// "_u" (base64url UTF-8) or "_d" (base64url deflated) query when small enough, else POST (see core/net.js Sw.Net.Send).
        /// Release builds always do this (the client's debug-only code is stripped); by default debug builds POST every argument (easier to read in the browser tools),
        /// so encoding problems that only happen in release builds are not seen while debugging. Set this to true to test the release encodings in a debug build.
        /// Published to the client as the template variable "Client.OptimizedSend" ("true" / "false") in the templated "app/manifest.json" ("sysweaver_optimized_send").
        /// </summary>
        public bool OptimizedSend;

        /// <summary>
        /// The page the application shell (index.html) opens for a signed in user (after signing in, and when the site is opened while signed in),
        /// a local url relative to the site root, ex: "mediaPlayer/index.html". Null or empty: the first main menu item ("Home").
        /// A deep link (the "#" of the shell) still wins, and the start page item stays in the menu.
        /// Published to the shell as the template variable "Client.StartPage" (the meta tag "sysweaver-start-page" of index.html).
        /// </summary>
        public String StartPage;

        /// <summary>
        /// The page the application shell (index.html) opens when nobody is signed in, a local url relative to the site root, ex: "mediaPlayer/index.html"
        /// (the page must be visible without signing in). Null or empty: the first main menu item ("Welcome").
        /// Published to the shell as the template variable "Client.AnonymousStartPage" (the meta tag "sysweaver-anonymous-start-page" of index.html).
        /// </summary>
        public String AnonymousStartPage;

    }

}



