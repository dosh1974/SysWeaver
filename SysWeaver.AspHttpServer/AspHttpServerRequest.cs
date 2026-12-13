using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using System.IO;
using System.Net;
using System.Buffers;
using Microsoft.Extensions.Primitives;

namespace SysWeaver.Net
{
    /// <summary>
    /// A request handled by <see cref="AspHttpServer"/>, a wrapper around an <see cref="HttpContext"/>.
    /// </summary>
    public sealed class AspHttpServerRequest : HttpServerRequest
    {
        /// <summary>
        /// Create a request from a http context (created by <see cref="AspHttpServer"/>).
        /// </summary>
        /// <param name="context">The http context.</param>
        /// <param name="rawUrl">The raw url (including the query string).</param>
        /// <param name="url">The url.</param>
        /// <param name="prefix">The prefix the request was received on.</param>
        /// <param name="server">The server that handles the request.</param>
        /// <param name="host">The host info of the request.</param>
        /// <param name="queryStart">The index of the query start in the url.</param>
        /// <param name="didIndex">True if the url was changed to an index document.</param>
        /// <param name="newMethod">Optional method to use instead of the method of the context.</param>
        public AspHttpServerRequest(HttpContext context, String rawUrl, String url, String prefix, AspHttpServer server, HttpServerHostInfo host, int queryStart, bool didIndex, String newMethod = null)
            : base(
                    newMethod ?? context.Request.Method,
                    rawUrl, url, prefix, server, host, queryStart, didIndex)
        {
            Context = context;
            Req = context.Request;
            Res = context.Response;
        }

        internal readonly HttpContext Context;
        internal readonly HttpRequest Req;
        internal readonly HttpResponse Res;

        /// <inheritdoc/>
        public override IEnumerable<KeyValuePair<String, IReadOnlyList<String>>> AllReqHeaders => Req.Headers.Select(x => new KeyValuePair<String, IReadOnlyList<String>>(x.Key, x.Value.ToList()));
        /// <inheritdoc/>
        public override IEnumerable<KeyValuePair<String, IReadOnlyList<String>>> AllResHeaders => Res.Headers.Select(x => new KeyValuePair<String, IReadOnlyList<String>>(x.Key, x.Value.ToList()));


        /// <inheritdoc/>
        public override String IfNoneMatch
        {
            get
            {
                // StringValues indexing (FirstOrDefault boxes the StringValues and allocates an enumerator)
                var v = Req.Headers.IfNoneMatch;
                return v.Count > 0 ? v[0]?.Trim() : null;
            }
        }

        /// <inheritdoc/>
        public override string AcceptEncoding => Req.Headers.AcceptEncoding;

        /// <inheritdoc/>
        public override Stream InputStream => Req.Body;
        /// <inheritdoc/>
        public override Stream OutputStream => Res.Body;

        /// <inheritdoc/>
        public override long ReqContentLength => Req.ContentLength ?? 0;
        /// <inheritdoc/>
        public override String GetReqHeader(String name) => Req.Headers[name];

        /// <inheritdoc/>
        public override String GetResHeader(String name) => Res.Headers[name];

        /// <inheritdoc/>
        public override String GetResMime() => Res.ContentType;

        /// <inheritdoc/>
        public override void SetResMime(String mime) => Res.ContentType = mime;

        /// <inheritdoc/>
        public override String ProtocolVersion => Req.Protocol;

        /// <inheritdoc/>
        public override void SetResContentLength(long length) => Res.ContentLength = length;

        /// <inheritdoc/>
        public override void SetResStatusCode(int statusCode) => Res.StatusCode = statusCode;
        /// <inheritdoc/>
        public override int GetResStatusCode() => Res.StatusCode;



        /// <summary>
        /// The cookie header is scanned for every lookup (nothing is parsed or cached, only the value is allocated)
        /// </summary>
        public override String GetReqCookie(String name, String cookieString = null)
        {
            if (cookieString == null)
            {
                var c = Req.Headers.Cookie;
                if (c.Count <= 0)
                    return null;
                cookieString = c[0];
            }
            return HttpServerTools.GetCookie(cookieString, name);
        }


        /// <inheritdoc/>
        public override void UpdateCookie(String str)
        {
            Res.Headers.Append("Set-Cookie", str);
        }



        /// <inheritdoc/>
        public override void SetResBody(ReadOnlySpan<Byte> data)
        {
            var r = Res;
            r.ContentLength = data.Length;
            r.Body.Write(data);
        }

        /// <inheritdoc/>
        public override async Task SetResBodyAsync(ReadOnlyMemory<Byte> data)
        {
            var r = Res;
            r.ContentLength = data.Length;
            await r.Body.WriteAsync(data).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public override void SetResBody(Byte[] data, int offset, int length)
        {
            var r = Res;
            r.ContentLength = length;
            r.Body.Write(data, offset, length);
        }
        /// <inheritdoc/>
        public override Task SetResBodyAsync(Byte[] data, int offset, int length)
        {
            var r = Res;
            r.ContentLength = length;
            return r.Body.WriteAsync(data, offset, length);
        }


        /// <inheritdoc/>
        public override void SetResHeader(String header, String value) => Res.Headers[header] = value;

        /// <inheritdoc/>
        public override IPAddress GetIP()
        {
            var a = Context.Connection.RemoteIpAddress;
            return a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
        }

        bool InternalIsDead;

        /// <inheritdoc/>
        public override bool IsDead()
        {
            if (InternalIsDead)
                return true;
            try
            {
                return false;
            }
            catch
            {
                InternalIsDead = true;
                return true;
            }
        }

        static readonly IReadOnlyDictionary<String, Action<HttpResponse, IReadOnlyList<String>>> ResHeaderSetters = new Dictionary<String, Action<HttpResponse, IReadOnlyList<String>>>(StringComparer.Ordinal)
        {
            { "Content-Length", (to, vals) => to.ContentLength = long.Parse(vals.First()) },
            { "Content-Type", (to, vals) => to.ContentType = vals.First() },
        }.Freeze();

        /// <inheritdoc/>
        public override void SetResHeaders(int status, IEnumerable<KeyValuePair<String, IReadOnlyList<String>>> headers, IReadOnlySet<String> ignore)

        {
            ignore = ignore ?? DefaultIgnoreHeaders;
            var to = Res;
            //  The cached responses (HttpCacheEntry) use an array: no boxed enumerator per cache hit
            if (headers is KeyValuePair<String, IReadOnlyList<String>>[] a)
            {
                foreach (var h in a)
                    SetResHeader(to, ignore, h);
            }
            else
            {
                foreach (var h in headers)
                    SetResHeader(to, ignore, h);
            }
            to.StatusCode = status;
        }

        static void SetResHeader(HttpResponse to, IReadOnlySet<String> ignore, in KeyValuePair<String, IReadOnlyList<String>> h)
        {
            var k = h.Key;
            if (ignore.Contains(k))
                return;
            var vals = h.Value;
            var vc = vals.Count;
            if (vc <= 0)
                return;
            if (ResHeaderSetters.TryGetValue(k, out var set))
            {
                set(to, vals);
                return;
            }
            //  A single value doesn't need an array
            to.Headers[k] = vc == 1 ? new StringValues(vals[0]) : new StringValues(vals.ToArray());
        }

        /// <inheritdoc/>
        public override HttpServerRequest ReplaceUrl(string newUrl, HttpServerHostInfo host, String prefix, int queryStart, HttpServerBase server, String newMethod = null)
        {
            var h = new AspHttpServerRequest(Context, newUrl, newUrl, prefix, server as AspHttpServer, host, queryStart, false, newMethod);
            h.Init(Session);
            return h;
        }

        /// <inheritdoc/>
        public override void Dispose()
        {
            OnDispose();
            base.Dispose();
        }

        /// <inheritdoc/>
        public override string GetRawQuery(string def = "")
        {
            var qs = Req.QueryString;
            if (!qs.HasValue)
                return def;
            return qs.Value.Substring(1);
        }
    }



}
