using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver
{
    /// <summary>
    /// Thrown when an outbound request would reach an address that isn't public (loopback, a private or link local network, cloud metadata ...),
    /// see <see cref="WebTools.PublicHttpClient"/>
    /// </summary>
    public sealed class NonPublicAddressException : HttpRequestException
    {
        /// <summary>
        /// Create the exception
        /// </summary>
        /// <param name="host">The host that only resolved to non public addresses</param>
        public NonPublicAddressException(String host) : base(String.Concat("The address of ", host.ToQuoted(), " is not a public internet address"))
        {
            Host = host;
        }

        /// <summary>
        /// The host
        /// </summary>
        public readonly String Host;
    }

    public static partial class WebTools
    {
        #region Public urls (server side request forgery)

        /// <summary>
        /// True if an address is a public internet address: not loopback, unspecified, a private network (10/8, 172.16/12, 192.168/16, fc00::/7),
        /// shared address space (100.64/10), link local (169.254/16 with the cloud metadata address 169.254.169.254, fe80::/10), site local (fec0::/10),
        /// multicast, broadcast, reserved (0/8, 240/4) or a documentation / benchmark range. IPv4 inside IPv6 (mapped, NAT64, 6to4) is checked as IPv4.
        /// </summary>
        /// <param name="a">The address</param>
        /// <returns>True for a public address</returns>
        public static bool IsPublicAddress(IPAddress a)
        {
            if (a == null)
                return false;
            if (a.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (a.IsIPv4MappedToIPv6)
                    return IsPublicAddress(a.MapToIPv4());
                if (IPAddress.IsLoopback(a) || a.Equals(IPAddress.IPv6None) || a.Equals(IPAddress.IPv6Any))
                    return false;
                if (a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6Multicast || a.IsIPv6UniqueLocal)
                    return false;
                Span<Byte> b = stackalloc Byte[16];
                a.TryWriteBytes(b, out _);
                //  NAT64 64:ff9b::/96: the IPv4 address in the last 4 bytes
                if ((b[0] == 0) && (b[1] == 0x64) && (b[2] == 0xff) && (b[3] == 0x9b) && b.Slice(4, 8).IndexOfAnyExcept((Byte)0) < 0)
                    return IsPublicAddress(new IPAddress(b.Slice(12, 4)));
                //  6to4 2002::/16: the IPv4 address in bytes 2..5
                if ((b[0] == 0x20) && (b[1] == 0x02))
                    return IsPublicAddress(new IPAddress(b.Slice(2, 4)));
                //  Documentation 2001:db8::/32, the IPv4 compatible ::/96 and the discard prefix 100::/64
                if ((b[0] == 0x20) && (b[1] == 0x01) && (b[2] == 0x0d) && (b[3] == 0xb8))
                    return false;
                if (b.Slice(0, 12).IndexOfAnyExcept((Byte)0) < 0)
                    return false;
                if ((b[0] == 0x01) && (b[1] == 0x00) && b.Slice(2, 6).IndexOfAnyExcept((Byte)0) < 0)
                    return false;
                return true;
            }
            if (a.AddressFamily != AddressFamily.InterNetwork)
                return false;
            Span<Byte> v = stackalloc Byte[4];
            a.TryWriteBytes(v, out _);
            var x = v[0];
            var y = v[1];
            if (x == 0 || x == 10 || x == 127 || x >= 224)
                return false;
            if (x == 100 && (y & 0xc0) == 64)
                return false;
            if (x == 169 && y == 254)
                return false;
            if (x == 172 && (y & 0xf0) == 16)
                return false;
            if (x == 192 && y == 168)
                return false;
            if (x == 192 && y == 0 && (v[2] == 0 || v[2] == 2))
                return false;
            if (x == 198 && (y == 18 || y == 19))
                return false;
            if ((x == 198 && y == 51 && v[2] == 100) || (x == 203 && y == 0 && v[2] == 113))
                return false;
            return true;
        }

        /// <summary>
        /// The addresses of a host (the host itself when it is an ip address)
        /// </summary>
        static async Task<IPAddress[]> ResolveAsync(String host, CancellationToken ct)
        {
            host = host.Trim('[', ']');
            if (IPAddress.TryParse(host, out var ip))
                return [ip];
            return await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// True if an url is an http(s) url whose host only resolves to public internet addresses (<see cref="IsPublicAddress"/>).
        /// Use it before handing an untrusted url to something that fetches it by itself (ex: ffmpeg, a browser); fetch with
        /// <see cref="PublicHttpClient"/> where possible, which checks the address it really connects to (also after a redirect or a DNS change).
        /// </summary>
        /// <param name="url">The url</param>
        /// <param name="ct">Cancellation</param>
        /// <returns>True if the url may be fetched</returns>
        public static async Task<bool> IsPublicUrlAsync(String url, CancellationToken ct = default)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u))
                return false;
            if ((u.Scheme != Uri.UriSchemeHttp) && (u.Scheme != Uri.UriSchemeHttps))
                return false;
            try
            {
                var a = await ResolveAsync(u.Host, ct).ConfigureAwait(false);
                return (a.Length > 0) && a.All(IsPublicAddress);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Connect only to public addresses (the connect callback of <see cref="PublicHttpClient"/>)
        /// </summary>
        static async ValueTask<Stream> ConnectPublic(SocketsHttpConnectionContext context, CancellationToken ct)
        {
            var ep = context.DnsEndPoint;
            var all = await ResolveAsync(ep.Host, ct).ConfigureAwait(false);
            var pub = all.Where(IsPublicAddress).ToArray();
            if (pub.Length == 0)
                throw new NonPublicAddressException(ep.Host);
            var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await s.ConnectAsync(pub, ep.Port, ct).ConfigureAwait(false);
                return new NetworkStream(s, true);
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }

        /// <summary>
        /// The handler of the public address clients (one connection pool for all their timeouts)
        /// </summary>
        static readonly Lazy<SocketsHttpHandler> PublicHandler = new(() => new SocketsHttpHandler
        {
            ConnectCallback = ConnectPublic,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseProxy = false,
        });

        static HttpClient CreatePublicHttpClient(int timeOutInSeconds)
        {
            var c = new HttpClient(PublicHandler.Value, false) { Timeout = TimeSpan.FromSeconds(timeOutInSeconds) };
            c.DefaultRequestHeaders.UserAgent.Add(UserAgent);
            return c;
        }

        static readonly Lazy<HttpClient> InternalPublicHttpClient = new(() => CreatePublicHttpClient(30));

        static readonly System.Collections.Concurrent.ConcurrentDictionary<int, HttpClient> PublicHttpClients = new();

        /// <summary>
        /// A <see cref="PublicHttpClient"/> with another timeout (the same connection pool), used by <see cref="GetHttpClient"/> inside an <see cref="UntrustedUrls"/> scope
        /// </summary>
        /// <param name="timeOutInSeconds">The request time out in seconds (validated by the caller)</param>
        /// <returns>A shared client, do NOT dispose or modify it</returns>
        static HttpClient GetPublicHttpClient(int timeOutInSeconds)
            => timeOutInSeconds == 30 ? PublicHttpClient : PublicHttpClients.GetOrAdd(timeOutInSeconds, static t => CreatePublicHttpClient(t));

        /// <summary>
        /// A shared http client for urls that come from users, AI models or other untrusted sources (server side request forgery protection):
        /// it only connects to public internet addresses (<see cref="IsPublicAddress"/>), checked on the address it really connects to, so a redirect or
        /// a DNS name that changes its address can't reach the server itself, the LAN or a cloud metadata service. No proxy, at most 5 redirects, 30 s timeout.
        /// A refused address fails the request with a <see cref="NonPublicAddressException"/> (inside an HttpRequestException).
        /// Do NOT dispose, do NOT modify its state.
        /// </summary>
        public static HttpClient PublicHttpClient => InternalPublicHttpClient.Value;

        static readonly AsyncLocal<bool> InternalUntrustedUrls = new();

        /// <summary>
        /// True inside an <see cref="UntrustedUrls"/> scope (the url being processed came from someone who may not reach internal addresses)
        /// </summary>
        public static bool InUntrustedUrlScope => InternalUntrustedUrls.Value;

        /// <summary>
        /// Start a scope (this async flow and what it starts) where the url being processed is untrusted: <see cref="HttpClient"/> and
        /// <see cref="GetHttpClient"/> return <see cref="PublicHttpClient"/>, so code that downloads with the shared clients (ex: a file hash or an image
        /// of a thumbnail) can only reach public internet addresses, also after a redirect. Code that can't use those clients (ex: a video decoder
        /// that opens the url itself) should refuse web urls when <see cref="InUntrustedUrlScope"/> is true.
        /// </summary>
        /// <returns>Dispose to end the scope (the previous state is restored)</returns>
        public static IDisposable UntrustedUrls()
        {
            var prev = InternalUntrustedUrls.Value;
            InternalUntrustedUrls.Value = true;
            return new UntrustedUrlScope(prev);
        }

        sealed class UntrustedUrlScope : IDisposable
        {
            public UntrustedUrlScope(bool prev) => Prev = prev;
            readonly bool Prev;
            public void Dispose() => InternalUntrustedUrls.Value = Prev;
        }

        /// <summary>
        /// Read the body of an untrusted http(s) url (<see cref="PublicHttpClient"/>), at most a number of bytes.
        /// </summary>
        /// <param name="url">The url</param>
        /// <param name="maxBytes">The most bytes to read</param>
        /// <param name="ct">Cancellation</param>
        /// <returns>The data</returns>
        /// <exception cref="HttpRequestException">Not an http(s) url, not a public address, an error status, or a larger body</exception>
        public static async Task<Byte[]> GetPublicBytesAsync(String url, long maxBytes, CancellationToken ct = default)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || ((u.Scheme != Uri.UriSchemeHttp) && (u.Scheme != Uri.UriSchemeHttps)))
                throw new HttpRequestException("Only http and https urls can be read");
            using var r = await PublicHttpClient.GetAsync(u, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            r.EnsureSuccessStatusCode();
            if (r.Content.Headers.ContentLength > maxBytes)
                throw new HttpRequestException(String.Concat("The response is larger than ", maxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), " bytes"));
            using var s = await r.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var m = new MemoryStream();
            var buf = new Byte[81920];
            for (; ; )
            {
                var n = await s.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n <= 0)
                    break;
                if (m.Length + n > maxBytes)
                    throw new HttpRequestException(String.Concat("The response is larger than ", maxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), " bytes"));
                m.Write(buf, 0, n);
            }
            return m.ToArray();
        }

        #endregion//Public urls (server side request forgery)
    }
}
