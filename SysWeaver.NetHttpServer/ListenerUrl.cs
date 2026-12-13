using System;
using System.Net;

namespace SysWeaver.Net
{
    /// <summary>
    /// The url of a HttpListener request (the same text as <see cref="HttpListenerRequest.Url"/>.AbsoluteUri) without building the <see cref="Uri"/> for the usual request.
    /// </summary>
    /// <remarks>
    /// HttpListenerRequest.Url builds the url text from the raw path (a StringBuilder), then parses it into a <see cref="Uri"/>, and AbsoluteUri creates another string:
    /// a few hundred bytes and the cost of the <see cref="Uri"/> parsing on every request.
    /// For a request whose text the <see cref="Uri"/> wouldn't change, the url is the scheme, the lower case host (without the default port) and the raw url.
    /// Only text that the <see cref="Uri"/> keeps as is takes this path:
    /// - The raw url is an origin form path ("/..."), only ASCII letters, digits and - . _ ~ ! $ &amp; ' ( ) * + , ; = : @ / ? (no escapes, no '%', no '\', no '#'),
    ///   and no dot segment ("." or "..") in the path (the <see cref="Uri"/> removes them).
    /// - The host is a DNS name (labels of ASCII letters, digits and '-', the last one starting with a letter) or a dotted quad IPv4 address without leading zeros
    ///   (the <see cref="Uri"/> rewrites other number forms, ex: "127.1"), with an optional port (digits, no leading zero).
    /// Anything else uses <see cref="HttpListenerRequest.Url"/> (as before).
    /// </remarks>
    static class ListenerUrl
    {
        /// <summary>
        /// Get the url of a request (the same text as <see cref="HttpListenerRequest.Url"/>.AbsoluteUri).
        /// </summary>
        public static String Get(HttpListenerRequest req)
            => TryGetSimple(req.IsSecureConnection, req.UserHostName, req.RawUrl) ?? req.Url.AbsoluteUri;

        /// <summary>
        /// Get the url of a request from its parts, if the <see cref="Uri"/> wouldn't change the text (see the class remarks).
        /// </summary>
        /// <param name="isHttps">True for a https (TLS) connection</param>
        /// <param name="host">The Host header (host and optional port)</param>
        /// <param name="rawUrl">The raw url (the request target)</param>
        /// <returns>The url, null if the text isn't simple (use <see cref="HttpListenerRequest.Url"/>)</returns>
        public static String TryGetSimple(bool isHttps, String host, String rawUrl)
        {
            if (String.IsNullOrEmpty(host) || String.IsNullOrEmpty(rawUrl) || (rawUrl[0] != '/'))
                return null;
            //  Host and port
            var hs = host.AsSpan();
            var colon = hs.IndexOf(':');
            var name = colon < 0 ? hs : hs.Slice(0, colon);
            if (!IsSimpleHostName(name, out var lower))
                return null;
            var port = colon < 0 ? ReadOnlySpan<Char>.Empty : hs.Slice(colon + 1);
            if (colon >= 0)
            {
                if (!IsSimplePort(port, out var portValue))
                    return null;
                if (portValue == (isHttps ? 443 : 80))
                    port = ReadOnlySpan<Char>.Empty;
            }
            //  Path and query
            if (!IsSimpleTarget(rawUrl))
                return null;
            var scheme = isHttps ? "https://" : "http://";
            var len = scheme.Length + name.Length + (port.IsEmpty ? 0 : port.Length + 1) + rawUrl.Length;
            //  Built on the stack (or in a pooled buffer), the string of a url that was seen before comes from a cache (most requests are for a limited set of urls)
            if (len <= MaxStackUrl)
            {
                Span<Char> b = stackalloc Char[MaxStackUrl];
                b = b.Slice(0, len);
                Write(b, scheme, name, lower, port, rawUrl);
                return Urls.Get(b);
            }
            var rented = System.Buffers.ArrayPool<Char>.Shared.Rent(len);
            try
            {
                var r = rented.AsSpan(0, len);
                Write(r, scheme, name, lower, port, rawUrl);
                return LongUrls.Get(r);
            }
            finally
            {
                System.Buffers.ArrayPool<Char>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Urls up to this length are built on the stack
        /// </summary>
        const int MaxStackUrl = 256;

        /// <summary>
        /// The urls (up to 256 chars): bounded (4096 urls, the urls are controlled by the clients), a url is cached the second time it's seen
        /// </summary>
        static readonly SpanStringCacheTable Urls = new SpanStringCacheTable(4096, MaxStackUrl);

        /// <summary>
        /// The longer urls (257 to 4096 chars, ex: GET api calls with a json value in the query string): fewer slots, so the memory stays bounded (at most 2 MB).
        /// Longer urls get a new string.
        /// </summary>
        static readonly SpanStringCacheTable LongUrls = new SpanStringCacheTable(256, 4096);

        /// <summary>
        /// Write a url: scheme, host name (lower cased if <paramref name="lower"/>), ":" port if any, raw url
        /// </summary>
        static void Write(Span<Char> dst, String scheme, ReadOnlySpan<Char> name, bool lower, ReadOnlySpan<Char> port, String rawUrl)
        {
            var p = 0;
            scheme.AsSpan().CopyTo(dst);
            p += scheme.Length;
            if (lower)
            {
                for (int i = 0; i < name.Length; ++i)
                {
                    var c = name[i];
                    dst[p + i] = (c >= 'A') && (c <= 'Z') ? (Char)(c | 0x20) : c;
                }
            }
            else
            {
                name.CopyTo(dst.Slice(p));
            }
            p += name.Length;
            if (!port.IsEmpty)
            {
                dst[p++] = ':';
                port.CopyTo(dst.Slice(p));
                p += port.Length;
            }
            rawUrl.AsSpan().CopyTo(dst.Slice(p));
        }

        /// <summary>
        /// True for a DNS name (labels of ASCII letters, digits and '-', not starting or ending with '-', the last one starting with a letter) or a dotted quad IPv4 address without leading zeros.
        /// </summary>
        /// <param name="name">The host name</param>
        /// <param name="haveUpper">True if there are upper case letters (the url has it in lower case)</param>
        static bool IsSimpleHostName(ReadOnlySpan<Char> name, out bool haveUpper)
        {
            haveUpper = false;
            var len = name.Length;
            if ((len <= 0) || (len > 253))
                return false;
            int labelStart = 0;
            int labels = 0;
            bool allDigits = true;
            for (int i = 0; i <= len; ++i)
            {
                if ((i == len) || (name[i] == '.'))
                {
                    var ll = i - labelStart;
                    if ((ll <= 0) || (ll > 63))
                        return false;
                    if ((name[labelStart] == '-') || (name[i - 1] == '-'))
                        return false;
                    ++labels;
                    labelStart = i + 1;
                    continue;
                }
                var c = name[i];
                if ((c >= 'a') && (c <= 'z'))
                {
                    allDigits = false;
                    continue;
                }
                if ((c >= 'A') && (c <= 'Z'))
                {
                    allDigits = false;
                    haveUpper = true;
                    continue;
                }
                if ((c >= '0') && (c <= '9'))
                    continue;
                if (c == '-')
                {
                    allDigits = false;
                    continue;
                }
                return false;
            }
            if (allDigits)
                return (labels == 4) && IsDottedQuad(name);
            //  A name: the last label starts with a letter (else the Uri may read it as a number, ex: "0x7f.1")
            var last = name.Slice(name.LastIndexOf('.') + 1);
            var f = last[0] | 0x20;
            return (f >= 'a') && (f <= 'z');
        }

        /// <summary>
        /// True for 4 numbers 0-255 without leading zeros (digits and dots only, 4 non empty labels).
        /// </summary>
        static bool IsDottedQuad(ReadOnlySpan<Char> name)
        {
            foreach (var r in name.Split('.'))
            {
                var part = name[r];
                if ((part.Length > 3) || ((part.Length > 1) && (part[0] == '0')))
                    return false;
                int v = 0;
                foreach (var c in part)
                    v = v * 10 + (c - '0');
                if (v > 255)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// True for a port of 1-5 digits without a leading zero, 1-65535.
        /// </summary>
        static bool IsSimplePort(ReadOnlySpan<Char> port, out int value)
        {
            value = 0;
            var len = port.Length;
            if ((len <= 0) || (len > 5) || (port[0] == '0'))
                return false;
            foreach (var c in port)
            {
                if ((c < '0') || (c > '9'))
                    return false;
                value = value * 10 + (c - '0');
            }
            return value <= 65535;
        }

        /// <summary>
        /// The characters that the Uri keeps as is in a path or query (ASCII letters, digits and - . _ ~ ! $ &amp; ' ( ) * + , ; = : @ / ?).
        /// </summary>
        static readonly bool[] SimpleChars = CreateSimpleChars();

        static bool[] CreateSimpleChars()
        {
            var t = new bool[128];
            for (var c = 'a'; c <= 'z'; ++c)
                t[c] = true;
            for (var c = 'A'; c <= 'Z'; ++c)
                t[c] = true;
            for (var c = '0'; c <= '9'; ++c)
                t[c] = true;
            foreach (var c in "-._~!$&'()*+,;=:@/?")
                t[c] = true;
            return t;
        }

        /// <summary>
        /// True if the raw url only has characters that the Uri keeps as is, and no dot segment in the path.
        /// </summary>
        static bool IsSimpleTarget(String rawUrl)
        {
            var t = SimpleChars;
            var len = rawUrl.Length;
            var inPath = true;
            //  The start of the current path segment (after a '/')
            var segStart = 1;
            for (int i = 1; i <= len; ++i)
            {
                if (i < len)
                {
                    var c = rawUrl[i];
                    if ((c >= 128) || !t[c])
                        return false;
                    if (!inPath)
                        continue;
                    if ((c != '/') && (c != '?'))
                        continue;
                    if (c == '?')
                        inPath = false;
                }
                else if (!inPath)
                {
                    break;
                }
                //  The end of a path segment: "." or ".." is a dot segment
                var sl = i - segStart;
                if ((sl == 1) && (rawUrl[segStart] == '.'))
                    return false;
                if ((sl == 2) && (rawUrl[segStart] == '.') && (rawUrl[segStart + 1] == '.'))
                    return false;
                segStart = i + 1;
            }
            return true;
        }
    }
}
