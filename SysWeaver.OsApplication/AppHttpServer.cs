using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Net;
using SysWeaver.Security;
using SysWeaver.Translation;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// A response of the <see cref="AppHttpServer"/>
    /// </summary>
    public sealed class AppHttpResponse
    {
        /// <summary>
        /// The http status code
        /// </summary>
        public int Status = 200;

        /// <summary>
        /// The response headers (a name may occur more than once, ex: Set-Cookie)
        /// </summary>
        public readonly List<KeyValuePair<String, String>> Headers = new List<KeyValuePair<String, String>>();

        /// <summary>
        /// The response body, null if none (positioned at the start when returned by <see cref="AppHttpServer.Process"/>)
        /// </summary>
        public MemoryStream Body;

        /// <summary>
        /// The standard reason phrase of the status code
        /// </summary>
        public String ReasonPhrase => GetReasonPhrase(Status);

        /// <summary>
        /// Get the standard reason phrase of a status code, ex: "Not Found" for 404
        /// </summary>
        public static String GetReasonPhrase(int status) => status switch
        {
            100 => "Continue",
            101 => "Switching Protocols",
            200 => "OK",
            201 => "Created",
            202 => "Accepted",
            204 => "No Content",
            206 => "Partial Content",
            301 => "Moved Permanently",
            302 => "Found",
            303 => "See Other",
            304 => "Not Modified",
            307 => "Temporary Redirect",
            308 => "Permanent Redirect",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            406 => "Not Acceptable",
            408 => "Request Timeout",
            409 => "Conflict",
            410 => "Gone",
            411 => "Length Required",
            412 => "Precondition Failed",
            413 => "Content Too Large",
            415 => "Unsupported Media Type",
            416 => "Range Not Satisfiable",
            422 => "Unprocessable Content",
            429 => "Too Many Requests",
            500 => "Internal Server Error",
            501 => "Not Implemented",
            502 => "Bad Gateway",
            503 => "Service Unavailable",
            504 => "Gateway Timeout",
            _ => "Status " + status,
        };

        internal MemoryStream GetBody() => Body ??= new MemoryStream();
    }

    /// <summary>
    /// An http server without a listener: serves the web UI of a desktop application (<see cref="AppHost"/>) to its embedded browser, that hands every
    /// request for the application's origin (<see cref="AppHttpServerParams.Origin"/>) to <see cref="Process"/>. No port is opened, so no certificate,
    /// firewall rule or url reservation is needed and nothing else on the computer can connect to it.
    /// Requests run through the normal server pipeline (modules, api's, sessions, caching, authentication), responses are buffered in memory.
    /// </summary>
    public sealed class AppHttpServer : HttpServerBase
    {
        /// <summary>
        /// Create the server
        /// </summary>
        /// <param name="msg">Optional message host used for logging</param>
        /// <param name="translator">The translator used to translate responses</param>
        /// <param name="audit">The api audit service</param>
        /// <param name="auth">The authentication manager</param>
        /// <param name="p">The parameters, <see cref="AppHttpServerParams.Origin"/> null for the default origin of the application</param>
        public AppHttpServer(IMessageHost msg, ITranslator translator, IApiAuditService audit, AuthManager auth, AppHttpServerParams p)
            : base(msg, translator, audit, auth, null, p, null)
        {
            p = p ?? new AppHttpServerParams();
            var o = p.Origin?.Trim();
            if (String.IsNullOrEmpty(o))
                o = AppHttpServerParams.DefaultOrigin(EnvInfo.AppName);
            o = HttpServerPrefix.FixPrefix(o);
            if (!o.StartsWith("https://", StringComparison.Ordinal) && !o.StartsWith("http://", StringComparison.Ordinal))
                throw new Exception(Prefix + "The origin must be a http or https url, found " + o.ToQuoted());
            var prefix = new HttpServerPrefix { Prefix = o, AddToFirewall = false };
            SetPrefixes([prefix], false);
            o = prefix.Prefix;
            Origin = o;
            LocalUri = o;
            if (ExternalRootUri == null)
                ExternalRootUri = o;
            msg?.AddMessage(MessageLevels.Info, $"{Prefix}Serving \"{o}\" in process (no port is opened)");
        }

        /// <summary>
        /// The origin (prefix) of the application, ex: "https://myapp.localhost/"
        /// </summary>
        public readonly String Origin;

        /// <summary>
        /// True if a url is on the origin of this server
        /// </summary>
        public bool IsOwnUrl(String url) => (url != null) && url.StartsWith(Origin, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Handle a request
        /// </summary>
        /// <param name="method">The http method, ex: "GET"</param>
        /// <param name="url">The absolute url as the browser sent it (encoded)</param>
        /// <param name="headers">The request headers</param>
        /// <param name="body">The request body, null if none (not disposed)</param>
        /// <returns>The response</returns>
        public async Task<AppHttpResponse> Process(String method, String url, IReadOnlyList<KeyValuePair<String, String>> headers, Stream body)
        {
            var res = new AppHttpResponse();
            if (IsPaused)
            {
                res.Status = 503;
                SetText(res, await GetListenerText(GetHeader(headers, "Accept-Language"), true).ConfigureAwait(false));
                return res;
            }
            var decoded = url;
            var host = GetHost(out var prefix, out var queryStart, out var didIndex, ref decoded);
            if (prefix == null)
            {
                res.Status = 404;
                SetText(res, await GetListenerText(GetHeader(headers, "Accept-Language"), false).ConfigureAwait(false));
                return res;
            }
            using (var req = new AppHttpServerRequest(method ?? "GET", url, decoded, prefix, this, host, queryStart, didIndex, headers, body, res))
            {
                try
                {
                    await Handle(req).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    RequestExceptions.OnException(ex);
#if DEBUG
                    Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Request failed!", ex);
#endif//DEBUG
                    res.Status = 500;
                }
            }
            if (res.Status <= 0)
                res.Status = 200;
            if (res.Body != null)
                res.Body.Position = 0;
            return res;
        }

        static String GetHeader(IReadOnlyList<KeyValuePair<String, String>> headers, String name)
        {
            if (headers == null)
                return null;
            foreach (var h in headers)
                if (String.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase))
                    return h.Value;
            return null;
        }

        static void SetText(AppHttpResponse res, String text)
        {
            res.Headers.Add(new KeyValuePair<String, String>("Content-Type", HttpServerTools.TextMime));
            var b = System.Text.Encoding.UTF8.GetBytes(text ?? "");
            res.Body = new MemoryStream(b, 0, b.Length, false, true);
        }

        /// <inheritdoc/>
        protected override Task<bool> OnNewCert(ICertificateProvider cert, String pre) => Task.FromResult(false);

        /// <inheritdoc/>
        public override void Pause()
        {
            if (IsPaused)
                return;
            Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Pausing");
            RunBeforePause();
            IsPaused = true;
            InvokeCancel();
        }

        /// <inheritdoc/>
        public override void Continue()
        {
            if (!IsPaused)
                return;
            Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Resuming");
            IsPaused = false;
            RunAfterContinue();
        }
    }
}
