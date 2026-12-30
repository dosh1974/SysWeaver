using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using SysWeaver.Compression;
using SysWeaver.Data;
using SysWeaver.Translation;

namespace SysWeaver.Net
{

    /// <summary>
    /// The http methods that the server distinguishes.
    /// </summary>
    public enum HttpServerMethods
    {
        /// <summary>
        /// A GET request.
        /// </summary>
        GET,
        /// <summary>
        /// A POST request.
        /// </summary>
        POST,
        /// <summary>
        /// A HEAD request (no response body is sent).
        /// </summary>
        HEAD,
        /// <summary>
        /// Any other method (see <see cref="HttpServerRequest.Method"/> for the actual method).
        /// </summary>
        Other,
    }


    /// <summary>
    /// A request being handled by an <see cref="HttpServerBase"/>, an abstraction over the listener's request and response (HttpListener, Kestrel or in-memory).
    /// </summary>
    /// <remarks>
    /// <see cref="Url"/> and <see cref="LocalUrl"/> are url decoded (path and query), <see cref="RawUrl"/> is the url as received from the listener.
    /// Not thread safe unless stated, a request is normally handled by a single logical flow.
    /// </remarks>
    public abstract class HttpServerRequest : ITranslationContext, IDisposable, SysWeaver.Auth.IAuthorizedRequest
    {

        /// <summary>
        /// The authorization of the session (<see cref="HttpSession.Auth"/>), null if there is no session or no one is signed in.
        /// Web api methods of services that can't reference the http server take <see cref="SysWeaver.Auth.IAuthorizedRequest"/> as their trailing parameter.
        /// </summary>
        SysWeaver.Auth.Authorization SysWeaver.Auth.IAuthorizedRequest.CallerAuth => Session?.Auth;

        /// <summary>
        /// The client address (<see cref="GetIpAddress"/>), null when it's unknown ("?"), for services that can't reference the http server.
        /// </summary>
        String SysWeaver.Auth.IAuthorizedRequest.CallerIp
        {
            get
            {
                var ip = GetIpAddress();
                return String.IsNullOrEmpty(ip) || (ip == "?") ? null : ip;
            }
        }

        /// <summary>
        /// Sign in a user on the session (<see cref="HttpSession.SetAuth(SysWeaver.Auth.Authorization)"/>; <see cref="HttpServerBase.RunOnLogin(HttpSession, HttpServerRequest)"/>
        /// rotates the session token; the session cache is invalidated), for services that can't reference the http server.
        /// </summary>
        Task<bool> SysWeaver.Auth.IAuthorizedRequest.SignIn(SysWeaver.Auth.Authorization auth) => InternalSignIn(auth, null);

        /// <summary>
        /// The passkey the session signed in with (<see cref="HttpSession.SignInPassKey"/>), for services that can't reference the http server.
        /// </summary>
        String SysWeaver.Auth.IAuthorizedRequest.CallerPassKey => Session?.SignInPassKey;

        /// <summary>
        /// Sign in a user on the session again, keeping the passkey it signed in with (<see cref="HttpSession.SetPassKeyAuth"/>), see the other SignIn.
        /// </summary>
        Task<bool> SysWeaver.Auth.IAuthorizedRequest.SignIn(SysWeaver.Auth.Authorization auth, String passKey) => InternalSignIn(auth, passKey);

        async Task<bool> InternalSignIn(SysWeaver.Auth.Authorization auth, String passKey)
        {
            var s = Session;
            if ((s == null) || (auth == null) || (s.Auth != null))
                return false;
            if (String.IsNullOrEmpty(passKey))
                s.SetAuth(auth);
            else
                s.SetPassKeyAuth(auth, passKey);
            await Server.RunOnLogin(s, this).ConfigureAwait(false);
            s.InvalidateCache();
            return true;
        }

        /// <summary>
        /// Dispose <see cref="Custom"/> if it's disposable (and return a request body kept by the server's cache key look up).
        /// </summary>
        public virtual void Dispose()
        {
            if (ApiBodyRead)
            {
                //  A body kept by the server's cache key look up (not taken by an invoker), unless Custom was replaced since (then disposed below)
                ApiBodyRead = false;
                if (Custom is Byte[] b)
                {
                    Custom = null;
                    ArrayPoolStream.Return(b);
                    return;
                }
            }
            var c = Custom as IDisposable;
            if (c != null)
                c.Dispose();
        }

        /// <inheritdoc/>
        public override string ToString() => Url;

        /// <summary>
        /// The http method used, ex: "GET".
        /// </summary>
        public readonly String Method;

        /// <summary>
        /// The http method used as an enum
        /// </summary>
        public readonly HttpServerMethods HttpMethod;

        /// <summary>
        /// True if this is a HEAD request
        /// </summary>
        public readonly bool IsHead;

        /// <summary>
        /// The absolute url (url decoded, with "index.html" inserted for directory requests), ex: "https://host/folder/index.html?x=1".
        /// </summary>
        public readonly String Url;
        /// <summary>
        /// The prefix used (one of the listening prefixes with any wildcard replaced by the requested host name), ex: "https://host/".
        /// For wildcard prefixes the host part comes from the client (the Host header), so don't trust it for building links outside of the request.
        /// </summary>
        public readonly String Prefix;
        /// <summary>
        /// The local url after stripping the prefix and query parameters (url decoded), ex: "folder/index.html".
        /// </summary>
        public readonly String LocalUrl;
        /// <summary>
        /// The server instance
        /// </summary>
        public readonly HttpServerBase Server;
        
        
        /// <summary>
        /// The If-None-Match header value
        /// </summary>
        public abstract String IfNoneMatch { get; }
        
        /// <summary>
        /// The compression header
        /// </summary>
        public abstract String AcceptEncoding { get; }


        /// <summary>
        /// The accepted encoders (lower cased encoding names from the Accept-Encoding header, computed on first use).
        /// </summary>
        public IReadOnlySet<String> AcceptedEncoders
        {
            get
            {
                var l = LazyAcceptedEncoders;
                if (l != null)
                    return l;
                l = HttpCompressionPriority.GetAcceptedEncoders(AcceptEncoding);
                LazyAcceptedEncoders = l;
                return l;
            }
        }

        IReadOnlySet<String> LazyAcceptedEncoders;



        /// <summary>
        /// The index in to the <see cref="Url"/> string where the first query char is located (after the '?'), or 0 if there are no query parameters.
        /// </summary>
        public readonly int QueryStringStart;


        /// <summary>
        /// Get the query string (everything after '?', url decoded) or the supplied default if no query is present.
        /// </summary>
        /// <param name="def">The value to return if there is no query string</param>
        /// <returns>The query string</returns>
        public virtual String GetQuery(String def = "")
        {
            var i = QueryStringStart;
            if (i <= 0)
                return def;
            return Url.Substring(i);
        }

        /// <summary>
        /// Get the raw query string (everything after '?') or the supplied default if no query is present.
        /// The default implementation returns the decoded query (same as <see cref="GetQuery"/>).
        /// </summary>
        /// <param name="def">The value to return if there is no query string</param>
        /// <returns>The query string</returns>
        public virtual String GetRawQuery(String def = "") => GetQuery(def);

        /// <summary>
        /// The compression encoder and level selected for the response (set by the server before the handler data is read), null if the handler has no compression or the client accepts none of its encoders.
        /// It's not cleared when the response ends up not compressed by the server (pre-compressed data sent as is or decompressed, or data smaller than <see cref="HttpServerBaseParams.MinCompressSize"/>).
        /// </summary>
        public Tuple<ICompEncoder, CompEncoderLevels> CompEncoder;

        /// <summary>
        /// Set by a handler (before the server reads the handler data) to send the response uncompressed, even if the handler has compression.
        /// Used by raw API's that return a MemoryFile, when the mime type of the file isn't compressible.
        /// </summary>
        public bool DisableResCompression;

        /// <summary>
        /// The session, set by the server (see <see cref="Init"/>) before any module handler is called. May be null for raw modules and manually created requests.
        /// </summary>
        public HttpSession Session { get; private set; }

        /// <summary>
        /// Host information, may be null for manually created requests.
        /// </summary>
        public readonly HttpServerHostInfo Host;


        /// <summary>
        /// Map a http method to the enum (ordinal, a switch is a length check and a few char compares, no hashing)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static HttpServerMethods GetHttpMethod(String httpMethod) => httpMethod switch
        {
            "GET" => HttpServerMethods.GET,
            "POST" => HttpServerMethods.POST,
            "HEAD" => HttpServerMethods.HEAD,
            _ => HttpServerMethods.Other,
        };

        /// <summary>
        /// Local urls are cached (most requests are for a limited set of urls), so that the same local url doesn't allocate a new string for every request.
        /// Bounded (4096 urls of at most 256 chars, the urls are controlled by the clients), a url is cached the second time it's seen.
        /// </summary>
        /// <remarks>
        /// A direct mapped table (<see cref="SpanStringCacheTable"/>): a hit is faster than the Substring it replaces (on .NET 10 and 11),
        /// a concurrent dictionary with a span look up was not.
        /// </remarks>
        static readonly SpanStringCacheTable LocalUrlCache = new SpanStringCacheTable(4096, 256);

        /// <summary>
        /// Get a part of the url, a cached string if the same local url has been seen before (the same result as Substring, also the same exceptions)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static String GetLocalUrl(String url, int start, int length)
        {
            if (((uint)start > (uint)url.Length) || ((uint)length > (uint)(url.Length - start)))
                return url.Substring(start, length);
            if ((start == 0) && (length == url.Length))
                return url;
            return LocalUrlCache.Get(url.AsSpan(start, length));
        }

        /// <summary>
        /// True if "index.html" was added automatically
        /// </summary>
        public readonly bool DidIndex;


        /// <summary>
        /// The absolute url as received from the listener (not url decoded by the server, no "index.html" inserted), used for parsing <see cref="QueryParameters"/>.
        /// </summary>
        /// <remarks>
        /// The scheme and authority are the same as in <see cref="Url"/> (NetHttpServer: Uri.AbsoluteUri, AspHttpServer: the display url with the path escaped).
        /// For requests created from code (<see cref="ManualHttpServerRequest"/>, <see cref="ReplaceUrl"/>) it's normally the same as <see cref="Url"/>.
        /// </remarks>
        public readonly String RawUrl;

        /// <summary>
        /// Create a request.
        /// </summary>
        /// <param name="httpMethod">The http method, ex: "GET"</param>
        /// <param name="rawUrl">The url as received from the listener</param>
        /// <param name="url">The decoded url (see <see cref="HttpServerBase.GetHost"/>)</param>
        /// <param name="prefix">The prefix of the url, must not be longer than the url (path part)</param>
        /// <param name="server">The server</param>
        /// <param name="host">The host</param>
        /// <param name="queryStart">The index of the '?' in the url, -1 if there is no query string</param>
        /// <param name="didIndex">True if "index.html" was added to the url</param>
        protected HttpServerRequest(String httpMethod, String rawUrl, String url, String prefix, HttpServerBase server, HttpServerHostInfo host, int queryStart, bool didIndex)
        {
            RawUrl = rawUrl;
            DidIndex = didIndex;
            Method = httpMethod;
            var m = GetHttpMethod(httpMethod);
            HttpMethod = m;
            IsHead = m == HttpServerMethods.HEAD;
            Url = url;
            Prefix = prefix;
            var pl = prefix.Length;
            QueryStringStart = queryStart + 1;
            var l = (queryStart < 0 ? url.Length : queryStart) - pl;
            LocalUrl = GetLocalUrl(url, pl, l);
            Server = server;
            Host = host;
        }
       

        /// <summary>
        /// Get all request headers
        /// </summary>
        public abstract IEnumerable<KeyValuePair<String, IReadOnlyList<String>>> AllReqHeaders { get; }


        /// <summary>
        /// Get all response headers
        /// </summary>
        public abstract IEnumerable<KeyValuePair<String, IReadOnlyList<String>>> AllResHeaders { get; }


        /// <summary>
        /// Set the session of the request (used by the server).
        /// </summary>
        /// <param name="session">The session</param>
        public void Init(HttpSession session)
        {
            Session = session;
        }

        /// <summary>
        /// Custom data, disposed (if disposable) when the request is disposed.
        /// </summary>
        public Object Custom;

        /// <summary>
        /// The Accept header as read by <see cref="ApiHttpEntry.GetCacheKey(HttpServerRequest)"/>, reused (and released) when the API result is encoded,
        /// so the header is read once per API request. Only valid if <see cref="ApiAcceptRead"/> is true.
        /// </summary>
        internal String ApiAccept;

        /// <summary>
        /// True if <see cref="ApiAccept"/> holds the Accept header of this request.
        /// </summary>
        internal bool ApiAcceptRead;

        /// <summary>
        /// The request body read by the POST cache key of <see cref="ApiHttpEntry.PrepareCacheKey(HttpServerRequest)"/> (the server's lookup), kept for the invoker:
        /// a buffer rented using <see cref="ArrayPoolStream.Rent(int)"/> (null for an empty body), <see cref="ApiBodyLength"/> bytes. Only valid if <see cref="ApiBodyRead"/> is true.
        /// Kept in <see cref="Custom"/> (no field of its own: every request object would grow), taken by the invoker (<see cref="TakeApiBody"/>) before the api is called,
        /// else returned to the pool when the request is disposed (a cache hit: no object per request for the body).
        /// </summary>
        internal Byte[] ApiBody => ApiBodyRead ? Custom as Byte[] : null;

        /// <summary>
        /// The number of bytes in <see cref="ApiBody"/>.
        /// </summary>
        internal int ApiBodyLength;

        /// <summary>
        /// True if the request body was read into <see cref="ApiBody"/> (the input stream is consumed).
        /// </summary>
        internal bool ApiBodyRead;

        /// <summary>
        /// Keep the request body read by the cache key (the ownership of the buffer is transferred to the request).
        /// </summary>
        /// <param name="body">The body</param>
        internal void SetApiBody(ApiIoParams.RentedBody body)
        {
            Custom = body.Buffer;
            ApiBodyLength = body.Length;
            ApiBodyRead = true;
        }

        /// <summary>
        /// Take the request body read by the cache key (only if <see cref="ApiBodyRead"/> is true), the caller returns it (see <see cref="ApiIoParams.RentedBody.Return"/>).
        /// </summary>
        /// <returns>The body (default for an empty body)</returns>
        internal ApiIoParams.RentedBody TakeApiBody()
        {
            var b = new ApiIoParams.RentedBody(ApiBody, ApiBodyLength);
            Custom = null;
            ApiBodyLength = 0;
            ApiBodyRead = false;
            return b;
        }

        /// <summary>
        /// The Content-Encoding header as read by the POST cache key of <see cref="ApiHttpEntry.GetCacheKey(HttpServerRequest)"/>, reused (and released) when the body is deserialized,
        /// so the header is read once per cached API POST. Only valid if <see cref="ApiContentRead"/> is true.
        /// </summary>
        internal String ApiContentEncoding;

        /// <summary>
        /// The Content-Type header as read by the POST cache key of <see cref="ApiHttpEntry.GetCacheKey(HttpServerRequest)"/>, reused (and released) when the body is deserialized.
        /// Only valid if <see cref="ApiContentRead"/> is true.
        /// </summary>
        internal String ApiContentType;

        /// <summary>
        /// True if <see cref="ApiContentEncoding"/> and <see cref="ApiContentType"/> hold the headers of this request.
        /// </summary>
        internal bool ApiContentRead;

        /// <summary>
        /// Set by the server to the api it invokes when the response isn't stored in the request cache: the result of that api (only) may then be serialized
        /// into a pooled buffer (<see cref="ApiRentedOutput"/>) that is returned to the pool when the response has been written (see <see cref="HttpRequestData"/>).
        /// Cleared when used, an api invoked from code (<see cref="ApiHttpEntry.InvokeAsync"/>) never uses it.
        /// </summary>
        internal ApiHttpEntry ApiPooledEntry;

        /// <summary>
        /// The pooled buffer that the api result was serialized into (see <see cref="ApiPooledEntry"/>), taken (and owned) by the <see cref="HttpRequestData"/> of the response.
        /// </summary>
        internal Byte[] ApiRentedOutput;


        /// <summary>
        /// The state that few requests use, in a separate object (created on first use) so that every request object is smaller (ex: 48 bytes less per request)
        /// </summary>
        sealed class RequestExtras
        {
            public NameValueCollection Iqp;
            public IReadOnlyDictionary<String, String> IqpL;
            public String ProxyIp;
            public PeriodicCancellationTokenSource Ts;
            public volatile ConcurrentDictionary<String, Object> CustomData;
            public ConcurrentDictionary<String, Object> Data;
        }

        volatile RequestExtras Extras;

        RequestExtras GetExtras()
        {
            var e = Extras;
            if (e != null)
                return e;
            e = new RequestExtras();
            return Interlocked.CompareExchange(ref Extras, e, null) ?? e;
        }

        /// <summary>
        /// Parse (on first use) and return the query parameters (from <see cref="RawUrl"/>).
        /// URL encoded characters in the names and values are decoded.
        /// </summary>
        public NameValueCollection QueryParameters => Extras?.Iqp ?? (GetExtras().Iqp = GetQueryParameters());

        NameValueCollection GetQueryParameters()
        {
            var u = RawUrl;
            var l = u.IndexOf('?');
            if (l < 0)
                return new NameValueCollection();
            return HttpUtility.ParseQueryString(u.Substring(l + 1));
        }

        /// <summary>
        /// Parse and return a query parameter dictionary (keys are all lowercase), if a key occurs multiple times the values are comma separated, if keys only differ in case the last one is used.
        /// URL encoded characters in the values are decoded.
        /// </summary>
        public IReadOnlyDictionary<String, String> QueryParamsLowercase => Extras?.IqpL ?? (GetExtras().IqpL = HttpServerTools.GetQueryParamsLowerKey(QueryParameters));



        /// <summary>
        /// Throw an exception if the client connection has been lost.
        /// </summary>
        /// <exception cref="HttpListenerException">Thrown if <see cref="IsDead"/> returns true</exception>
        public void ThrowIfDead()
        {
            if (IsDead())
                throw new HttpListenerException(1, "Client connection lost!");
        }


        /// <summary>
        /// The request body.
        /// </summary>
        public abstract Stream InputStream { get; }
        /// <summary>
        /// The response body stream (write after the status code and headers have been set).
        /// </summary>
        public abstract Stream OutputStream { get; }

        /// <summary>
        /// The Content-Length of the request (implementation specific value if unknown).
        /// </summary>
        public abstract long ReqContentLength { get; }
        /// <summary>
        /// Get a request header.
        /// </summary>
        /// <param name="name">The header name (case insensitive)</param>
        /// <returns>The value, null if not present</returns>
        public abstract String GetReqHeader(String name);
        /// <summary>
        /// Get a response header that has been set.
        /// </summary>
        /// <param name="name">The header name (case insensitive)</param>
        /// <returns>The value, null if not set</returns>
        public abstract String GetResHeader(String name);

        /// <summary>
        /// The http protocol version of the request, ex: "1.1".
        /// </summary>
        public abstract String ProtocolVersion { get; } 

        /// <summary>
        /// Set the Content-Type of the response.
        /// </summary>
        /// <param name="mime">The mime type</param>
        public abstract void SetResMime(String mime);

        /// <summary>
        /// Get the Content-Type of the response.
        /// </summary>
        /// <returns>The mime type, null if not set</returns>
        public abstract String GetResMime();

        /// <summary>
        /// Set the Content-Length of the response.
        /// </summary>
        /// <param name="length">The length in bytes</param>
        public abstract void SetResContentLength(long length);
        /// <summary>
        /// True when the intrusion detection already tracked (and delayed) the error response of this request
        /// </summary>
        internal bool IntrusionTracked;

        /// <summary>
        /// Set the status code of the response.
        /// </summary>
        /// <param name="statusCode">The http status code</param>
        public abstract void SetResStatusCode(int statusCode);

        /// <summary>
        /// Get the status code of the response.
        /// </summary>
        /// <returns>The http status code</returns>
        public abstract int GetResStatusCode();

        /// <summary>
        /// Set (replace) a response header.
        /// </summary>
        /// <param name="header">The header name</param>
        /// <param name="value">The value (implementations may remove the header for null or empty values)</param>
        public abstract void SetResHeader(String header, String value);

        /// <summary>
        /// Let the document of this response run its inline scripts (script elements and event handler attributes): adds 'unsafe-inline' to the script-src
        /// directive of the script policy headers that are set (Content-Security-Policy and Content-Security-Policy-Report-Only).
        /// For documents that a user or an AI wrote (ex: a generated dashboard), not for the pages of the site: the author of such a document can
        /// store a script file of this site anyway, so blocking inline scripts doesn't protect it, it only breaks single file pages.
        /// </summary>
        public void AllowInlineScripts()
        {
            AllowInlineScripts("Content-Security-Policy");
            AllowInlineScripts("Content-Security-Policy-Report-Only");
        }

        void AllowInlineScripts(String header)
        {
            var v = GetResHeader(header);
            if (String.IsNullOrEmpty(v))
                return;
            var n = AddUnsafeInline(v);
            if (!ReferenceEquals(n, v))
                SetResHeader(header, n);
        }

        /// <summary>
        /// Add 'unsafe-inline' to the script-src directive of a policy
        /// </summary>
        /// <param name="policy">The policy (Content-Security-Policy value)</param>
        /// <returns>The policy with inline scripts allowed, the same instance if it has no script-src directive or already allows them</returns>
        public static String AddUnsafeInline(String policy)
        {
            if (String.IsNullOrEmpty(policy))
                return policy;
            var d = policy.Split(';');
            for (int i = 0; i < d.Length; ++i)
            {
                var x = d[i].Trim();
                if (!x.StartsWith("script-src", StringComparison.OrdinalIgnoreCase))
                    continue;
                if ((x.Length > 10) && !Char.IsWhiteSpace(x[10]))
                    continue;
                if (x.Contains("'unsafe-inline'", StringComparison.OrdinalIgnoreCase))
                    return policy;
                d[i] = String.Concat(d[i].TrimEnd(), " 'unsafe-inline'");
                return String.Join(';', d);
            }
            return policy;
        }
        
        /// <summary>
        /// Write data to the response body.
        /// Prefer the Byte[] overload if possible, ASP.NET streams do NOT implement the Span and Memory versions efficiently as of now!
        /// TODO: Check if .NET11 fixes this! If so revert code that uses workarounds!
        /// </summary>
        /// <param name="data">The data to write</param>
        public abstract void SetResBody(ReadOnlySpan<Byte> data);

        /// <summary>
        /// Write data to the response body.
        /// Prefer the Byte[] overload if possible, ASP.NET streams do NOT implement the Span and Memory versions efficiently as of now!
        /// TODO: Check if .NET11 fixes this! If so revert code that uses workarounds!
        /// </summary>
        /// <param name="data">The data to write</param>
        /// <returns>A task that completes when the data has been written</returns>
        public abstract Task SetResBodyAsync(ReadOnlyMemory<Byte> data);

        /// <summary>
        /// Write data to the response body.
        /// </summary>
        /// <param name="data">The buffer</param>
        /// <param name="offset">The offset of the first byte to write</param>
        /// <param name="length">The number of bytes to write</param>
        public abstract void SetResBody(Byte[] data, int offset, int length);
        /// <summary>
        /// Write data to the response body.
        /// </summary>
        /// <param name="data">The buffer</param>
        /// <param name="offset">The offset of the first byte to write</param>
        /// <param name="length">The number of bytes to write</param>
        /// <returns>A task that completes when the data has been written</returns>
        public abstract Task SetResBodyAsync(Byte[] data, int offset, int length);


        /// <summary>
        /// Check if the client connection has been lost.
        /// </summary>
        /// <returns>True if the client is gone</returns>
        public abstract bool IsDead();

        /// <summary>
        /// Get a request cookie.
        /// </summary>
        /// <param name="name">The cookie name</param>
        /// <param name="cookieString">The Cookie header, if already read (avoids reading it again), else null</param>
        /// <returns>The value, null if not present</returns>
        public abstract String GetReqCookie(String name, String cookieString = null);

        /// <summary>
        /// Add a Set-Cookie header to the response.
        /// </summary>
        /// <param name="str">The Set-Cookie value (see <see cref="HttpServerTools.MakeCookie(String, String, DateTime, String)"/>)</param>
        public abstract void UpdateCookie(String str);

        /// <summary>
        /// Get the IP of the current client connection (closest to the server, proxies are not resolved).
        /// </summary>
        /// <returns>The address</returns>
        public abstract IPAddress GetIP();

        /// <summary>
        /// Get the client IP address as text, "?" if unknown.
        /// When the connection comes from a trusted proxy (<see cref="HttpServerBaseParams.TrustedProxies"/>) the client address is taken from its
        /// "X-Forwarded-For" header (the "Forwarded" header is never read): then <see cref="IsForwarded"/> is true and <see cref="ProxyIpAddress"/> is the
        /// address of the proxy. Else this is the address of the connection (see <see cref="GetIP"/>).
        /// </summary>
        /// <returns>The address as text</returns>
        /// <remarks>IPv4 addresses mapped to IPv6 (ex: "::ffff:192.168.1.5") are returned as IPv4 addresses (ex: "192.168.1.5").</remarks>
        public String GetIpAddress()
        {
            ResolveClientIp();
            return LazyClientIp;
        }

        /// <summary>
        /// True if the client address (<see cref="GetIpAddress"/>) was told by a trusted proxy (an "X-Forwarded-For" header), false if it
        /// is the address of the connection.
        /// </summary>
        public bool IsForwarded
        {
            get
            {
                ResolveClientIp();
                return Extras?.ProxyIp != null;
            }
        }

        /// <summary>
        /// The address of the proxy the request came through (the connection) when <see cref="IsForwarded"/> is true, else null.
        /// </summary>
        public String ProxyIpAddress
        {
            get
            {
                ResolveClientIp();
                return Extras?.ProxyIp;
            }
        }

        String LazyClientIp;

        /// <summary>
        /// The address key of the client (<see cref="HttpIpRateLimiters.GetKey(string)"/>: the address, or the /64 network of an IPv6 address),
        /// used by the rate limiters, the intrusion detection and the probe trap.
        /// Nothing is kept in the request (no object per request): the key of an IPv4 address is the address text itself, the key of an IPv6 address is taken from a small table of recent addresses.
        /// </summary>
        public String ClientKey => HttpIpRateLimiters.GetKeyCached(GetIpAddress());

        /// <summary>
        /// True if the client used https: the connection is https, or the connection comes from a trusted proxy (<see cref="HttpServerBaseParams.TrustedProxies"/>)
        /// that ended the TLS and says so ("https" as the first "X-Forwarded-Proto" value; the "Forwarded" header is never read).
        /// </summary>
        public bool IsHttps
        {
            get
            {
                if (Prefix?.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ?? false)
                    return true;
                //  Without trusted proxies the connection address isn't needed (reading it creates the connection info object of an ASP.NET Core request)
                var server = Server;
                if ((server == null) || !server.HaveTrustedProxies)
                    return false;
                var peer = GetIP();
                if ((peer == null) || !server.IsTrustedProxy(peer))
                    return false;
                var xfp = GetReqHeader("X-Forwarded-Proto");
                if (String.IsNullOrWhiteSpace(xfp))
                    return false;
                var c = xfp.IndexOf(',');
                return (c < 0 ? xfp.AsSpan() : xfp.AsSpan(0, c)).Trim().Equals("https", StringComparison.OrdinalIgnoreCase);
            }
        }

        static String IpText(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4().ToString() : ip.ToString();

        /// <summary>
        /// Find the client address once per request: the connection, or (from a trusted proxy) the first address from the right of the forwarded chain
        /// that is not a trusted proxy itself (the addresses to the left of it could be set by the client).
        /// The standard "Forwarded" header (RFC 7239) is never read: the proxies in use write "X-Forwarded-For" and pass a "Forwarded" header of the
        /// client on unchanged, so reading it let a client choose its own address.
        /// </summary>
        void ResolveClientIp()
        {
            if (LazyClientIp != null)
                return;
            var peer = GetIP();
            if (peer == null)
            {
                LazyClientIp = "?";
                return;
            }
            var server = Server;
            if ((server == null) || !server.IsTrustedProxy(peer))
            {
                //  A forwarding header from a connection that isn't a trusted proxy is ignored (a missing proxy is reported once)
                if ((server != null) && (GetReqHeader("X-Forwarded-For") != null))
                    server.OnUntrustedForwardingHeader(peer);
                LazyClientIp = IpText(peer);
                return;
            }
            var xff = GetReqHeader("X-Forwarded-For");
            if (String.IsNullOrWhiteSpace(xff))
            {
                LazyClientIp = IpText(peer);
                return;
            }
            //  From the right (the last proxy) to the left, on the header text itself (no split, list or substrings)
            IPAddress client = null;
            var rest = xff.AsSpan();
            for (; ; )
            {
                var c = rest.LastIndexOf(',');
                var a = ParseForwardedAddress(c < 0 ? rest : rest.Slice(c + 1));
                if (a == null)
                    break;     //  (an unknown or obfuscated entry: no address further left can be trusted)
                client = a;
                if (!server.IsTrustedProxy(a) || (c < 0))
                    break;
                rest = rest.Slice(0, c);
            }
            if (client == null)
            {
                LazyClientIp = IpText(peer);
                return;
            }
            GetExtras().ProxyIp = IpText(peer);
            LazyClientIp = IpText(client);
        }

        /// <summary>
        /// Parse an entry of the "X-Forwarded-For" header: "1.2.3.4", "1.2.3.4:5678", "\"[2001:db8::1]:4711\"", "2001:db8::1"
        /// </summary>
        /// <param name="s">The entry (the text between two commas)</param>
        /// <returns>The address, null if the entry is not an address (ex: "unknown")</returns>
        static IPAddress ParseForwardedAddress(ReadOnlySpan<Char> s)
        {
            s = s.Trim().Trim('"').Trim();
            if (s.IsEmpty)
                return null;
            if (s[0] == '[')
            {
                var e = s.IndexOf(']');
                if (e < 0)
                    return null;
                s = s.Slice(1, e - 1);
            }
            else
            {
                var c = s.IndexOf(':');
                if ((c > 0) && (s.Slice(c + 1).IndexOf(':') < 0))
                    s = s.Slice(0, c);     //  (one colon: an IPv4 address with a port)
            }
            return IPAddress.TryParse(s, out var a) ? a : null;
        }


        /// <summary>
        /// Set the response mime type and write a text as UTF-8 to the response body.
        /// </summary>
        /// <param name="text">The text, must not be null</param>
        /// <param name="mime">The mime type</param>
        public void SetResText(String text, String mime = "text/plain; charset=UTF-8")
        {
            var tl = text.Length;
            var al = tl << 2;
            SetResMime(mime);
            /*
            if (tl < 1024)
            {
                Span<Byte> tt = stackalloc Byte[al];
                if (Encoding.UTF8.TryGetBytes(text, tt, out var wl))
                {
                    SetResBody(tt.Slice(0, wl));
                    return;
                }
            }
            */
            var buf = ArrayPoolStream.Rent(al);
            try
            {
                var t = buf.AsSpan();
                if (Encoding.UTF8.TryGetBytes(text, t, out var l))
                {
                    //SetResBody(t.Slice(0, l));
                    SetResBody(buf, 0, l);
                    return;
                }
            }
            finally
            {
                ArrayPoolStream.Return(buf);
            }
        }

        /// <summary>
        /// Headers that <see cref="SetResHeaders"/> ignores by default (Set-Cookie, so that cached responses never replay cookies).
        /// </summary>
        protected static readonly IReadOnlySet<String> DefaultIgnoreHeaders = ReadOnlyData.Set("Set-Cookie");

        /// <summary>
        /// Set the status code and headers of the response (used when sending cached responses).
        /// </summary>
        /// <param name="status">The http status code</param>
        /// <param name="headers">The headers to set</param>
        /// <param name="ignore">Headers to skip, null for <see cref="DefaultIgnoreHeaders"/></param>
        public abstract void SetResHeaders(int status, IEnumerable<KeyValuePair<String, IReadOnlyList<String>>> headers, IReadOnlySet<String> ignore = null);

        /// <summary>
        /// Dispose the cancellation token source (if created), implementations should call this when the request is disposed.
        /// </summary>
        protected void OnDispose()
        {
            var e = Extras;
            if (e != null)
                Interlocked.Exchange(ref e.Ts, null)?.Dispose();
        }

        /// <summary>
        /// Get a cancellation token that is cancelled when the client connection is lost (polled every 250 ms using <see cref="IsDead"/>).
        /// Thread safe, created on first use.
        /// </summary>
        /// <returns>The cancellation token</returns>
        public CancellationToken GetRequestCancellationToken()
        {
            var ts = Extras?.Ts;
            if (ts != null)
                return ts.Token;
            lock (this)
            {
                var e = GetExtras();
                ts = e.Ts;
                if (ts != null)
                    return ts.Token;
                ts = new PeriodicCancellationTokenSource(IsDead, 250);
                e.Ts = ts;
            }
            return ts.Token;
        }





        /// <summary>
        /// A dictionary that can be used for storing request data (to pass between functions etc), thread safe, created on first use.
        /// </summary>
        public ConcurrentDictionary<String, Object> Properties
        {
            get
            {
                var t = Extras?.CustomData;
                if (t != null)
                    return t;
                lock (this)
                {
                    var e = GetExtras();
                    t = e.CustomData;
                    if (t != null)
                        return t;
                    t = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
                    e.CustomData = t;
                }
                return t;
            }
        }


        /// <summary>
        /// Get the folder part of the local url (without the trailing '/'), empty for files in the root.
        /// </summary>
        /// <returns>The local folder</returns>
        public String GetLocalUrl()
        {
            var l = LocalUrl;
            var t = l.LastIndexOf('/');
            return t < 0 ? "" : l.Substring(0, t);
        }



        /// <summary>
        /// Make a path that is relative to the folder of the local url absolute ("./" and "../" segments are resolved).
        /// Paths containing "://" are returned as is.
        /// </summary>
        /// <param name="path">The relative path</param>
        /// <returns>The absolute url, ex: "https://host/Api/../x.html" gives "https://host/x.html" for a request to "https://host/Api/Method"</returns>
        /// <remarks>
        /// "../" segments that would go above the root (the <see cref="Prefix"/>) are ignored (as browsers do), ex: "../x.html" for a root level request gives "https://host/x.html".
        /// </remarks>
        public String MakeAbsolute(String path)
        {
            if (path.FastIndexOf("://") >= 0)
                return path;
            var l = GetLocalUrl();
            return String.Concat(Prefix, CleanupLocalPath(l.Length <= 0 ? path : String.Concat(l, "/", path)));
        }

        /// <summary>
        /// Remove "./" and resolve "../" segments in a local path (relative to the prefix), "../" segments that would go above the root are ignored.
        /// Empty segments (double slashes) are kept.
        /// </summary>
        /// <param name="p">A local path</param>
        /// <returns>A cleaned up path (the same instance if nothing changed)</returns>
        static String CleanupLocalPath(String p)
        {
            var ps = p.Split('/');
            var l = ps.Length;
            int o = 0;
            for (int i = 0; i < l; ++i)
            {
                var t = ps[i];
                if (t == ".")
                    continue;
                if (t == "..")
                {
                    if (o > 0)
                        --o;
                    continue;
                }
                ps[o] = t;
                ++o;
            }
            if (o == l)
                return p;
            return String.Join('/', ps, 0, o);
        }


        /// <summary>
        /// If the url is relative, make it absolute (with respect to the current request <see cref="Url"/>).
        /// Only leading "./" and "../" segments are resolved.
        /// </summary>
        /// <param name="url">An absolute or relative url</param>
        /// <returns>An absolute url</returns>
        /// <remarks>Leading "../" segments that would go above the root are ignored (as browsers do).</remarks>
        public String MakeRequestAbsolute(String url)
        {
            if (url.FastIndexOf("://") > 0)
                return url;
            var b = Url.Split('/');
            int i = b.Length - 1;
            var a = url.Split('/');
            var al = a.Length;
            int j = 0;
            for (; j < al; ++j)
            {
                var p = a[j];
                if (p.FastEquals(".."))
                {
                    --i;
                    continue;
                }
                if (p.FastEquals("."))
                    continue;
                break;
            }
            //  Never go above the root (keep "scheme:", "" and the host), same as browsers do
            var minI = Math.Min(3, b.Length - 1);
            if (i < minI)
                i = minI;
            return String.Join('/', String.Join('/', b, 0, i), String.Join('/', a, j, al - j));
        }


        /// <summary>
        /// Custom per request data can be added here (thread safe, created on first use, separate from <see cref="Properties"/>).
        /// </summary>
        public ConcurrentDictionary<String, Object> Data
        {
            get
            {
                var d = Extras?.Data;
                if (d != null)
                    return d;
                lock (this)
                {
                    var e = GetExtras();
                    d = e.Data;
                    if (d != null)
                        return d;
                    d = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
                    e.Data = d;
                    return d;
                }
            }
        }


        #region Data References

        /// <summary>
        /// Add a data table to some storage and get a reference to it.
        /// </summary>
        /// <param name="scope">The scope of the availability of this data</param>
        /// <param name="data">The table data to add</param>
        /// <param name="lifeTimeInSeconds">The life time of this data in seconds (will be removed after this many seconds)</param>
        /// <returns>A reference to the table (meta data)</returns>
        public TableDataReference AddData(DataScopes scope, BaseTableData data, int lifeTimeInSeconds = 5 * 60)
            => Server.AddData(this, scope, data, lifeTimeInSeconds);

        /// <summary>
        /// Get the reference to a data table from a given id.
        /// </summary>
        /// <param name="dataRefId">The id of the data</param>
        /// <returns>The reference, null if not found or expired</returns>
        public TableDataReference GetTableData(String dataRefId)
            => Server.GetTableData(this, dataRefId);

        /// <summary>
        /// Get the data of a data table from a given id.
        /// </summary>
        /// <param name="dataRefId">The id of the data</param>
        /// <returns>The data, null if not found or expired</returns>
        public BaseTableData ResolveTableData(String dataRefId)
            => Server.GetTableData(this, dataRefId)?.Get();


        #endregion//Data References

        /// <summary>
        /// Get the translator to use if any translation is to be done (null if auto translation isn't enabled, or the request has no server, ex: a tool call of an AI agent).
        /// </summary>
        public ITranslator Translator => Server?.Translator;

        /// <summary>
        /// The language to use (the session language, "en" if there is no session).
        /// </summary>
        public String Language => Session?.Language ?? "en";

        /// <summary>
        /// Additional etag data, appended to the handler's etag (use when the response depends on more than the handler data).
        /// </summary>
        public String Etag;

        /// <summary>
        /// Optional per request client cache override.
        /// The duration in seconds that the client should keep the response cached (basically setting up the Cache header in the response)
        /// </summary>
        public int? ClientCacheDuration;

        /// <summary>
        /// Optional per request server cache override.
        /// The duration in seconds that the same request should be cached on the server, i.e the WriteStream / GetData for the same request from multiple clients within this period will only result in a single call to these methods (reduces server load).
        /// If negative, the per session cache is used (else a global cache is used).
        /// </summary>
        public int? RequestCacheDuration;


        /// <summary>
        /// Create a request for another url that shares the connection, headers and session of this request (used internally for internal redirects).
        /// </summary>
        /// <param name="newUrl">The new (decoded) url</param>
        /// <param name="host">The host of the new url</param>
        /// <param name="prefix">The prefix of the new url</param>
        /// <param name="queryStart">The index of the '?' in the new url, -1 if there is no query string</param>
        /// <param name="server">The server</param>
        /// <param name="newMethod">The new http method, null to keep the current</param>
        /// <returns>The new request</returns>
        public abstract HttpServerRequest ReplaceUrl(string newUrl, HttpServerHostInfo host, String prefix, int queryStart, HttpServerBase server, String newMethod = null);

    }

}
