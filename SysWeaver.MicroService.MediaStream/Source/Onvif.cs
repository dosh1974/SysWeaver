using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// The small part of ONVIF (soap over http) that is needed to find the streams of a camera
    /// </summary>
    static class Onvif
    {
        //  Usual ports: the standard one, and those of cameras where the web pages have it
        static readonly int[] Ports = [80, 8080, 8000, 8899, 2020];

        const String Device = "http://www.onvif.org/ver10/device/wsdl";
        const String Media = "http://www.onvif.org/ver10/media/wsdl";
        const String Schema = "http://www.onvif.org/ver10/schema";

        /// <summary>
        /// Ask a camera for the address of a stream
        /// </summary>
        /// <param name="host">The camera</param>
        /// <param name="port">The port, 0 to try the usual ones</param>
        /// <param name="user">Optional user</param>
        /// <param name="password">Optional password</param>
        /// <param name="index">0 = the stream with the largest picture, 1 = the next ...</param>
        /// <param name="timeout">For everything</param>
        /// <param name="cancel">To cancel it</param>
        /// <returns>The address that the camera says</returns>
        public static Uri GetStreamUri(String host, int port, String user, String password, int index, TimeSpan timeout, CancellationToken cancel)
        {
            using var c = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            c.CancelAfter(timeout);
            try
            {
                return Get(host, port, user, password, index, c.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new MediaStreamSourceException("The camera doesn't answer (ONVIF)");
            }
        }

        static async Task<Uri> Get(String host, int port, String user, String password, int index, CancellationToken cancel)
        {
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
            };
            //  Some cameras want http authentication instead of the one in the message (digest only: basic sends the password in clear text)
            var login = !String.IsNullOrEmpty(user);
            if (login)
            {
                var cache = new CredentialCache();
                foreach (var p in port > 0 ? [port] : Ports)
                    cache.Add(new Uri("http://" + host + ":" + p + "/"), "Digest", new NetworkCredential(user, password));
                handler.Credentials = cache;
            }
            using var client = new HttpClient(handler) { MaxResponseContentBufferSize = 1 << 20 };
            //  The one that answers first
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var tasks = (port > 0 ? [port] : Ports).Select(p => Find(client, host, p, stop.Token)).ToList();
            String root = null;
            DateTime time = default;
            while ((root == null) && (tasks.Count > 0))
            {
                var t = await Task.WhenAny(tasks).ConfigureAwait(false);
                tasks.Remove(t);
                (root, time) = await t.ConfigureAwait(false);
            }
            stop.Cancel();
            await Task.WhenAll(tasks).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (root == null)
                throw new MediaStreamSourceException("The camera doesn't answer (ONVIF)");
            //  The camera checks the time of the message against its own clock, that often is wrong
            var offset = time == default ? TimeSpan.Zero : time - DateTime.UtcNow;
            Task<XElement> Call(String path, String body) => Post(client, root + path, body, login ? Security(user, password, DateTime.UtcNow + offset) : null, cancel);

            var caps = await Call("/onvif/device_service", $"<GetCapabilities xmlns=\"{Device}\"><Category>Media</Category></GetCapabilities>").ConfigureAwait(false);
            //  (only the path: the host is the one that was configured)
            var media = Uri.TryCreate(Text(Named(caps, "Media").FirstOrDefault(), "XAddr"), UriKind.Absolute, out var x) ? x.PathAndQuery : "/onvif/media_service";
            var profiles = Named(await Call(media, $"<GetProfiles xmlns=\"{Media}\"/>").ConfigureAwait(false), "Profiles")
                .Select(p =>
                {
                    var r = Named(Named(p, "VideoEncoderConfiguration").FirstOrDefault(), "Resolution").FirstOrDefault();
                    return (Token: p.Attribute("token")?.Value, Size: Int(r, "Width") * Int(r, "Height"));
                })
                .Where(p => (p.Token != null) && (p.Size > 0))
                .OrderByDescending(p => p.Size)
                .ToArray();
            if (profiles.Length <= 0)
                throw new MediaStreamSourceException("The camera has no video streams (ONVIF)");
            //  Several profiles can have the same stream
            var found = new List<Uri>();
            foreach (var p in profiles)
            {
                var res = await Call(media, $"<GetStreamUri xmlns=\"{Media}\"><StreamSetup><Stream xmlns=\"{Schema}\">RTP-Unicast</Stream><Transport xmlns=\"{Schema}\"><Protocol>RTSP</Protocol></Transport></StreamSetup><ProfileToken>{WebUtility.HtmlEncode(p.Token)}</ProfileToken></GetStreamUri>").ConfigureAwait(false);
                if (!Uri.TryCreate(Text(res, "Uri"), UriKind.Absolute, out var uri) || found.Contains(uri))
                    continue;
                found.Add(uri);
                if (found.Count > Math.Max(0, index))
                    return uri;
            }
            throw new MediaStreamSourceException("The camera has " + found.Count + " stream(s), there is no stream " + index);
        }

        /// <summary>
        /// Is there ONVIF at a port? GetSystemDateAndTime never needs a user.
        /// </summary>
        static async Task<(String Root, DateTime Time)> Find(HttpClient client, String host, int port, CancellationToken cancel)
        {
            var root = "http://" + host + ":" + port;
            try
            {
                var utc = Named(await Post(client, root + "/onvif/device_service", $"<GetSystemDateAndTime xmlns=\"{Device}\"/>", null, cancel).ConfigureAwait(false), "UTCDateTime").FirstOrDefault();
                DateTime time = default;
                if (utc != null)
                {
                    try
                    {
                        time = new DateTime((int)Int(utc, "Year"), (int)Int(utc, "Month"), (int)Int(utc, "Day"), (int)Int(utc, "Hour"), (int)Int(utc, "Minute"), (int)Math.Min(59, Int(utc, "Second")), DateTimeKind.Utc);
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        //  (a clock that was never set)
                    }
                }
                return (root, time);
            }
            catch (Exception)
            {
                //  Closed, something else or cancelled
                return default;
            }
        }

        static async Task<XElement> Post(HttpClient client, String url, String body, String header, CancellationToken cancel)
        {
            using var content = new StringContent("<?xml version=\"1.0\" encoding=\"utf-8\"?><s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\">" + header + "<s:Body>" + body + "</s:Body></s:Envelope>", Encoding.UTF8, "application/soap+xml");
            HttpResponseMessage res;
            String text;
            try
            {
                res = await client.PostAsync(url, content, cancel).ConfigureAwait(false);
                using (res)
                    text = await res.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new MediaStreamSourceException("Can't talk to the camera (ONVIF): " + ex.HttpRequestError);
            }
            XElement doc = null;
            try
            {
                //  (DTDs aren't allowed by default)
                doc = XElement.Parse(text);
            }
            catch (System.Xml.XmlException)
            {
            }
            var fault = doc == null ? null : Named(doc, "Fault").FirstOrDefault();
            if ((res.StatusCode == HttpStatusCode.Unauthorized) || (fault != null && fault.Value.Contains("NotAuthorized", StringComparison.OrdinalIgnoreCase)))
                throw new MediaStreamSourceException(header == null ? "The camera needs a user and password" : "The camera refused the user or password");
            if (!res.IsSuccessStatusCode || (doc == null) || (fault != null))
                throw new MediaStreamSourceException("Unexpected answer from the camera (ONVIF, status " + (int)res.StatusCode + ")");
            return doc;
        }

        /// <summary>
        /// The user in the message: a digest of the password (the algorithm is given by the standard)
        /// </summary>
        internal static String Security(String user, String password, DateTime time, Byte[] nonce = null)
        {
            nonce ??= RandomNumberGenerator.GetBytes(16);
            var created = time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            var digest = SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes(created + password)]);
            const String wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-";
            return "<s:Header><Security s:mustUnderstand=\"1\" xmlns=\"" + wsse + "wssecurity-secext-1.0.xsd\"><UsernameToken><Username>" + WebUtility.HtmlEncode(user)
                + "</Username><Password Type=\"" + wsse + "username-token-profile-1.0#PasswordDigest\">" + Convert.ToBase64String(digest)
                + "</Password><Nonce EncodingType=\"" + wsse + "soap-message-security-1.0#Base64Binary\">" + Convert.ToBase64String(nonce)
                + "</Nonce><Created xmlns=\"" + wsse + "wssecurity-utility-1.0.xsd\">" + created + "</Created></UsernameToken></Security></s:Header>";
        }

        //  By local name: the namespace prefixes (and sometimes the namespaces) differ between cameras
        static IEnumerable<XElement> Named(XElement e, String name) => e == null ? [] : e.Descendants().Where(x => x.Name.LocalName == name);

        static String Text(XElement e, String name) => Named(e, name).FirstOrDefault()?.Value.Trim();

        static long Int(XElement e, String name, long def = 0) => long.TryParse(Text(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;
    }
}
