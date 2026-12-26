using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// A request of the <see cref="AppHttpServer"/>: the request as the embedded browser sent it, the response is written to an <see cref="AppHttpResponse"/>.
    /// A request made for another url (<see cref="ReplaceUrl"/>, an internal redirect) shares the request data and the response.
    /// </summary>
    /// <remarks>
    /// No compression is asked for (Accept-Encoding is never passed on: there is no network, compressing only costs time).
    /// The client is never "dead" (the browser doesn't tell when the page stopped waiting), the address is the loopback address.
    /// </remarks>
    sealed class AppHttpServerRequest : HttpServerRequest
    {
        public AppHttpServerRequest(String httpMethod, String rawUrl, String url, String prefix, HttpServerBase server, HttpServerHostInfo host, int queryStart, bool didIndex,
            IReadOnlyList<KeyValuePair<String, String>> reqHeaders, Stream body, AppHttpResponse res)
            : base(httpMethod, rawUrl, url, prefix, server, host, queryStart, didIndex)
        {
            ReqHeaders = reqHeaders ?? [];
            Body = body ?? Stream.Null;
            Res = res;
        }

        readonly IReadOnlyList<KeyValuePair<String, String>> ReqHeaders;
        readonly Stream Body;
        readonly AppHttpResponse Res;

        /// <summary>
        /// The body and the response are owned by the caller of <see cref="AppHttpServer.Process"/>
        /// </summary>
        public override void Dispose()
        {
            base.Dispose();
            OnDispose();
        }

        static IEnumerable<KeyValuePair<String, IReadOnlyList<String>>> Group(IEnumerable<KeyValuePair<String, String>> headers)
            => headers.GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(g => new KeyValuePair<String, IReadOnlyList<String>>(g.Key, g.Select(x => x.Value).ToArray()));

        /// <inheritdoc/>
        public override IEnumerable<KeyValuePair<String, IReadOnlyList<String>>> AllReqHeaders => Group(ReqHeaders.Where(x => !IsAcceptEncoding(x.Key)));

        /// <inheritdoc/>
        public override IEnumerable<KeyValuePair<String, IReadOnlyList<String>>> AllResHeaders => Group(Res.Headers);

        static bool IsAcceptEncoding(String name) => String.Equals(name, "Accept-Encoding", StringComparison.OrdinalIgnoreCase);

        /// <inheritdoc/>
        public override String IfNoneMatch => GetReqHeader("If-None-Match");

        /// <inheritdoc/>
        public override String AcceptEncoding => null;

        /// <inheritdoc/>
        public override Stream InputStream => Body;

        /// <inheritdoc/>
        public override Stream OutputStream => Res.GetBody();

        /// <inheritdoc/>
        public override long ReqContentLength
        {
            get
            {
                try
                {
                    if (Body.CanSeek)
                        return Body.Length;
                }
                catch
                {
                }
                return long.TryParse(GetReqHeader("Content-Length"), out var l) ? l : -1;
            }
        }

        /// <inheritdoc/>
        public override String ProtocolVersion => "1.1";

        /// <inheritdoc/>
        public override String GetReqHeader(String name)
        {
            if (IsAcceptEncoding(name))
                return null;
            String v = null;
            foreach (var h in ReqHeaders)
            {
                if (!String.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase))
                    continue;
                v = v == null ? h.Value : String.Concat(v, String.Equals(name, "Cookie", StringComparison.OrdinalIgnoreCase) ? "; " : ", ", h.Value);
            }
            return v;
        }

        /// <inheritdoc/>
        public override String GetResHeader(String name)
        {
            String v = null;
            foreach (var h in Res.Headers)
                if (String.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase))
                    v = v == null ? h.Value : String.Concat(v, ", ", h.Value);
            return v;
        }

        void RemoveResHeader(String name) => Res.Headers.RemoveAll(x => String.Equals(x.Key, name, StringComparison.OrdinalIgnoreCase));

        void AddResHeader(String name, String value) => Res.Headers.Add(new KeyValuePair<String, String>(name, value));

        /// <inheritdoc/>
        public override void SetResHeader(String header, String value)
        {
            RemoveResHeader(header);
            if (!String.IsNullOrEmpty(value))
                AddResHeader(header, value);
        }

        /// <inheritdoc/>
        public override void SetResMime(String mime) => SetResHeader("Content-Type", mime);

        /// <inheritdoc/>
        public override String GetResMime() => GetResHeader("Content-Type");

        /// <inheritdoc/>
        public override void SetResContentLength(long length) => SetResHeader("Content-Length", length.ToString(System.Globalization.CultureInfo.InvariantCulture));

        /// <inheritdoc/>
        public override void SetResStatusCode(int statusCode) => Res.Status = statusCode;

        /// <inheritdoc/>
        public override int GetResStatusCode() => Res.Status;

        /// <summary>
        /// Headers that may occur more than once in a response
        /// </summary>
        static readonly HashSet<String> MultiHeaders = new HashSet<String>(StringComparer.OrdinalIgnoreCase) { "Set-Cookie", "Link", "Via", "Warning", "WWW-Authenticate" };

        /// <inheritdoc/>
        public override void SetResHeaders(int status, IEnumerable<KeyValuePair<String, IReadOnlyList<String>>> headers, IReadOnlySet<String> ignore = null)
        {
            ignore = ignore ?? DefaultIgnoreHeaders;
            foreach (var h in headers)
            {
                var k = h.Key;
                if (ignore.Contains(k))
                    continue;
                var vals = h.Value;
                if ((vals == null) || (vals.Count <= 0))
                    continue;
                if (!MultiHeaders.Contains(k))
                    RemoveResHeader(k);
                foreach (var v in vals)
                    AddResHeader(k, v);
            }
            Res.Status = status;
        }

        /// <inheritdoc/>
        public override void SetResBody(ReadOnlySpan<Byte> data) => Res.GetBody().Write(data);

        /// <inheritdoc/>
        public override async Task SetResBodyAsync(ReadOnlyMemory<Byte> data) => await Res.GetBody().WriteAsync(data).ConfigureAwait(false);

        /// <inheritdoc/>
        public override void SetResBody(Byte[] data, int offset, int length) => Res.GetBody().Write(data, offset, length);

        /// <inheritdoc/>
        public override Task SetResBodyAsync(Byte[] data, int offset, int length)
        {
            Res.GetBody().Write(data, offset, length);
            return Task.CompletedTask;
        }

        /// <inheritdoc/>
        public override bool IsDead() => false;

        /// <inheritdoc/>
        public override String GetReqCookie(String name, String cookieString = null)
        {
            var s = cookieString ?? GetReqHeader("Cookie");
            if (String.IsNullOrEmpty(s))
                return null;
            foreach (var part in s.Split(';'))
            {
                var e = part.IndexOf('=');
                if (e <= 0)
                    continue;
                if (part.AsSpan(0, e).Trim().Equals(name, StringComparison.Ordinal))
                    return part.Substring(e + 1).Trim();
            }
            return null;
        }

        /// <inheritdoc/>
        public override void UpdateCookie(String str) => AddResHeader("Set-Cookie", str);

        /// <inheritdoc/>
        public override IPAddress GetIP() => IPAddress.Loopback;

        /// <inheritdoc/>
        public override HttpServerRequest ReplaceUrl(String newUrl, HttpServerHostInfo host, String prefix, int queryStart, HttpServerBase server, String newMethod = null)
        {
            var r = new AppHttpServerRequest(newMethod ?? Method, newUrl, newUrl, prefix, server, host, queryStart, false, ReqHeaders, Body, Res);
            r.Init(Session);
            return r;
        }
    }
}
