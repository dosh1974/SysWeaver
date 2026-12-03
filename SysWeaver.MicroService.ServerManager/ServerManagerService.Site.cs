using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The web site of the managed services: the address found in the service manifest ("*.Services.json") and the cached icon and logo.
    /// </summary>
    public sealed partial class ServerManagerService
    {
        #region Site

        /// <summary>
        /// The sub folder (of an app data folder, <see cref="Folders.AllAppFolders"/>) that holds the cached icons and logos, one folder per service.
        /// </summary>
        const String BrandFolderName = "ServerManagerBrand";

        /// <summary>
        /// The brand files that are fetched from a service and cached (the lower case end points of the SysWeaver http servers).
        /// </summary>
        const String IconFile = "icon.svg";

        /// <summary>
        /// The brand files that are fetched from a service and cached (the lower case end points of the SysWeaver http servers).
        /// </summary>
        const String LogoFile = "logo.svg";

        /// <summary>
        /// How often the icon and logo of a service are checked (with the ETag, an unchanged file is a 304).
        /// </summary>
        static readonly TimeSpan BrandRefresh = TimeSpan.FromMinutes(10);

        /// <summary>
        /// How often the icon and logo are tried again when the service didn't answer.
        /// </summary>
        static readonly TimeSpan BrandRetry = TimeSpan.FromMinutes(1);

        /// <summary>
        /// The largest icon or logo that is accepted.
        /// </summary>
        const int MaxBrandSize = 2 << 20;

        /// <summary>
        /// The types (short names) of the http servers that listen on https://*:443 when their params have no "ListenOn".
        /// </summary>
        static readonly IReadOnlySet<String> HttpServerTypes = ReadOnlyData.Set<String>(StringComparer.Ordinal,
            "NetHttpServerService",
            "AspHttpServerService"
        );

        /// <summary>
        /// Non zero while the sites are being updated.
        /// </summary>
        int SitesBusy;

        /// <summary>
        /// The folder of the cached icon and logo of a service: "[app data folder]/ServerManagerBrand/[service]", the app data folder is selected
        /// from <see cref="Folders.AllAppFolders"/> by the service name (the same service always maps to the same folder).
        /// </summary>
        static String GetBrandFolder(SmServiceInfo info)
        {
            var name = info.Service.Name;
            var key = String.Concat(BrandFolderName, "/", name);
            return Path.Combine(Folders.SelectFolder(Folders.AllAppFolders, key), BrandFolderName, PathExt.SafeFilename(name));
        }

        /// <summary>
        /// The version stamp of a cached brand file, null if it isn't cached.
        /// </summary>
        static String GetBrandStamp(String fileName)
        {
            try
            {
                var fi = new FileInfo(fileName);
                return fi.Exists ? fi.LastWriteTimeUtc.Ticks.ToString("x") : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Read the stamps of the cached icon and logo (so that they are shown while the service is offline).
        /// </summary>
        static void LoadBrandStamps(SmServiceInfo info)
        {
            var f = GetBrandFolder(info);
            info.IconStamp = GetBrandStamp(Path.Combine(f, IconFile));
            info.LogoStamp = GetBrandStamp(Path.Combine(f, LogoFile));
        }

        /// <summary>
        /// The url of a cached brand file of a service (served by <see cref="Handler"/>), relative to a page one folder below the root, null if none is cached.
        /// </summary>
        static String GetBrandUrl(SmServiceInfo info, String file, String stamp)
            => stamp == null ? null : String.Concat("../ServerManager/Brand/", Uri.EscapeDataString(info.Service.Name), "/", file, "?v=", stamp);

        internal static String GetIconUrl(SmServiceInfo info) => GetBrandUrl(info, IconFile, info.IconStamp);

        internal static String GetLogoUrl(SmServiceInfo info) => GetBrandUrl(info, LogoFile, info.LogoStamp);

        /// <summary>
        /// The host name that the user browsed the server manager with (the host of the request prefix), null if unknown.
        /// </summary>
        static String GetRequestHost(HttpServerRequest context)
        {
            try
            {
                var p = context?.Prefix;
                return String.IsNullOrEmpty(p) ? null : new Uri(p).Host;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Get a handler for a cached brand file ("ServerManager/Brand/[service]/icon.svg" or "logo.svg").
        /// </summary>
        IHttpRequestHandler BrandHandler(SmServiceInfo info, String name)
        {
            name = name.FastToLower();
            if (!(name.FastEquals(IconFile) || name.FastEquals(LogoFile)))
                return null;
            var file = new FileInfo(Path.Combine(GetBrandFolder(info), name));
            if (!file.Exists)
                return null;
            return new FileHttpRequestHandler(MimeTypeMap.GetMimeType(".svg"), file, info.Options, true);
        }

        /// <summary>
        /// Find the service manifest of a service: "[ExecutableBase].Services.[Platform].json", else "[ExecutableBase].Services.json"
        /// (as the service host does), else any manifest in the folder of the executable (the platform one first).
        /// </summary>
        /// <returns>The full file name, null if there is none</returns>
        String FindManifest(SmServiceInfo info)
        {
            var exe = GetServiceExe(info);
            var folder = exe != null ? Path.GetDirectoryName(exe) : info.Syncher.DiscFolder;
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                return null;
            var platform = EnvInfo.OsPlatform.MakeFirstUppercase();
            if (exe != null)
            {
                var bases = new List<String>(2);
                var ext = Path.GetExtension(exe);
                if (!String.IsNullOrEmpty(ext))
                    bases.Add(exe.Substring(0, exe.Length - ext.Length));
                bases.Add(exe);
                foreach (var b in bases)
                {
                    var fn = String.Join('.', b, "Services", platform, "json");
                    if (File.Exists(fn))
                        return fn;
                    fn = String.Join('.', b, "Services", "json");
                    if (File.Exists(fn))
                        return fn;
                }
            }
            var any = Directory.GetFiles(folder, "*.Services." + platform + ".json").OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault();
            return any ?? Directory.GetFiles(folder, "*.Services.json").OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault();
        }

        /// <summary>
        /// Read the prefixes that the http server(s) of a service manifest listen on, and the domain names it has certificates for (ex: the "DomainName" of the Acme provider).
        /// </summary>
        static void ReadManifest(String fileName, List<String> prefixes, List<String> domains)
        {
            var text = File.ReadAllText(fileName);
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                return;
            foreach (var s in root.EnumerateArray())
            {
                if (s.ValueKind != JsonValueKind.Object)
                    continue;
                String type = null;
                JsonElement pars = default;
                foreach (var p in s.EnumerateObject())
                {
                    if (p.NameEquals("Type") || p.Name.FastEquals("type"))
                        type = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null;
                    else if (p.Name.Equals("Params", StringComparison.OrdinalIgnoreCase))
                        pars = p.Value;
                }
                if (String.IsNullOrEmpty(type))
                    continue;
                var shortName = type.Split(',')[0].Trim();
                shortName = shortName.Substring(shortName.LastIndexOf('.') + 1);
                bool hasListen = false;
                if (pars.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in pars.EnumerateObject())
                    {
                        if (p.Name.Equals("ListenOn", StringComparison.OrdinalIgnoreCase) && (p.Value.ValueKind == JsonValueKind.Array))
                        {
                            hasListen = true;
                            foreach (var l in p.Value.EnumerateArray())
                            {
                                if (l.ValueKind == JsonValueKind.String)
                                {
                                    prefixes.Add(l.GetString());
                                    continue;
                                }
                                if (l.ValueKind != JsonValueKind.Object)
                                    continue;
                                foreach (var lp in l.EnumerateObject())
                                    if (lp.Name.Equals("Prefix", StringComparison.OrdinalIgnoreCase) && (lp.Value.ValueKind == JsonValueKind.String))
                                        prefixes.Add(lp.Value.GetString());
                            }
                        }
                        else if (p.Name.Equals("DomainName", StringComparison.OrdinalIgnoreCase) && (p.Value.ValueKind == JsonValueKind.String))
                        {
                            domains.Add(p.Value.GetString());
                        }
                        else if (p.Name.Equals("DomainNames", StringComparison.OrdinalIgnoreCase) && (p.Value.ValueKind == JsonValueKind.Array))
                        {
                            foreach (var d in p.Value.EnumerateArray())
                                if (d.ValueKind == JsonValueKind.String)
                                    domains.Add(d.GetString());
                        }
                    }
                }
                //  The default of the http servers (HttpServerPrefix.DefaultExternalHttps)
                if (!hasListen && HttpServerTypes.Contains(shortName))
                    prefixes.Add(HttpServerPrefix.DefaultExternalHttps.Prefix);
            }
        }

        /// <summary>
        /// A possible end point of a service.
        /// </summary>
        sealed class SiteCandidate
        {
            public String Scheme;
            public String Host;
            public int Port;
            public String Path;
            public bool Wildcard;
            public int Score;
            public int Index;

            public String GetUrl(String host = null)
            {
                host = host ?? (Wildcard ? SmServiceSite.WildcardHost : Host);
                var defPort = Scheme.FastEquals("https") ? 443 : 80;
                return Port == defPort
                    ? String.Concat(Scheme, "://", host, Path)
                    : String.Concat(Scheme, "://", host, ":", Port.ToString(), Path);
            }
        }

        /// <summary>
        /// Parse a listener prefix (ex: "https://*:443", "http://+:8080/api/").
        /// </summary>
        static SiteCandidate ParsePrefix(String prefix, int index)
        {
            try
            {
                prefix = prefix?.Trim();
                if (String.IsNullOrEmpty(prefix))
                    return null;
                if (prefix.Contains("$("))
                    prefix = PathTemplate.Resolve(prefix);
                //  "+" is the strong wildcard of http.sys
                prefix = prefix.Replace("://+", "://*");
                var f = HttpServerPrefix.FixPrefix(prefix);
                if (f == null)
                    return null;
                const String th = "sys-weaver-wildcard-host";
                var uri = new Uri(f.Replace("*", th));
                var host = uri.Host;
                var wildcard = host.FastEquals(th) || host.FastEquals("0.0.0.0") || host.FastEquals("[::]");
                if (!(uri.Scheme.FastEquals("http") || uri.Scheme.FastEquals("https")))
                    return null;
                return new SiteCandidate
                {
                    Scheme = uri.Scheme,
                    Host = wildcard ? null : host,
                    Port = uri.Port,
                    Path = uri.AbsolutePath,
                    Wildcard = wildcard,
                    Index = index,
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Test if a host name resolves (DNS), with a short time out.
        /// </summary>
        static async Task<bool> Resolves(String host)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var a = await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
                return a.Length > 0;
            }
            catch
            {
                return false;
            }
        }

        static bool IsLocalHostName(String host)
            => host.FastEquals("localhost") || host.FastEndsWith(".localhost");

        /// <summary>
        /// Score an end point, higher is more "real": a DNS name that resolves, a wildcard (any host name), a machine name, an ip address, localhost.
        /// https is preferred.
        /// </summary>
        static async Task<int> ScoreCandidate(SiteCandidate c)
        {
            int score;
            if (c.Wildcard)
                score = 50;
            else
            {
                var h = c.Host;
                if (IPAddress.TryParse(h.Trim('[', ']'), out var ip))
                    score = IPAddress.IsLoopback(ip) ? 10 : 30;
                else if (IsLocalHostName(h))
                    score = 10;
                else
                {
                    var dotted = h.Contains('.');
                    var ok = await Resolves(h).ConfigureAwait(false);
                    score = ok ? (dotted ? 100 : 45) : (dotted ? 40 : 20);
                }
            }
            if (c.Scheme.FastEquals("https"))
                score += 5;
            return score;
        }

        /// <summary>
        /// Find the best end point of a service manifest.
        /// </summary>
        /// <returns>The site, null if the manifest has no http end point</returns>
        static async Task<SmServiceSite> GetSite(String manifest)
        {
            List<String> prefixes = new();
            List<String> domains = new();
            ReadManifest(manifest, prefixes, domains);
            List<SiteCandidate> cands = new();
            int index = 0;
            foreach (var p in prefixes)
            {
                var c = ParsePrefix(p, index++);
                if (c == null)
                    continue;
                cands.Add(c);
                if (!c.Wildcard)
                    continue;
                //  A server that listens on any host name answers the domain names it has certificates for
                foreach (var d in domains)
                {
                    var dn = d?.Trim().TrimStart('*', '.').FastToLower();
                    if (String.IsNullOrEmpty(dn) || (dn.IndexOfAny(['/', ':', ' ']) >= 0))
                        continue;
                    cands.Add(new SiteCandidate
                    {
                        Scheme = c.Scheme,
                        Host = dn,
                        Port = c.Port,
                        Path = c.Path,
                        Index = index++,
                    });
                }
            }
            if (cands.Count <= 0)
                return null;
            foreach (var c in cands)
                c.Score = await ScoreCandidate(c).ConfigureAwait(false);
            var best = cands.OrderByDescending(x => x.Score).ThenBy(x => x.Index).First();
            var local = best.GetUrl("localhost");
            var isLocal = best.Wildcard || IsLocalHostName(best.Host ?? "") || (IPAddress.TryParse((best.Host ?? "").Trim('[', ']'), out var _));
            String fetch = isLocal ? local : best.GetUrl();
            if (!fetch.EndsWith('/'))
                fetch += '/';
            if (!local.EndsWith('/'))
                local += '/';
            return new SmServiceSite
            {
                Address = best.GetUrl(),
                FetchUrl = fetch,
                FallbackUrl = fetch.FastEquals(local) ? null : local,
            };
        }

        /// <summary>
        /// Update the sites of all services: re-read a manifest when it changed (or the service got another one), fetch the icon and logo when due.
        /// Called after each metrics update (the manifest check is a file stat per service).
        /// </summary>
        async Task UpdateSites(IReadOnlyList<SmServiceInfo> services)
        {
            if (Interlocked.Exchange(ref SitesBusy, 1) != 0)
                return;
            try
            {
                foreach (var info in services)
                {
                    try
                    {
                        await UpdateSite(info).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        SiteEx.OnException(ex);
                    }
                }
            }
            finally
            {
                Volatile.Write(ref SitesBusy, 0);
            }
        }

        readonly ExceptionTracker SiteEx = new ExceptionTracker();

        async Task UpdateSite(SmServiceInfo info)
        {
            var manifest = FindManifest(info);
            String key = "";
            if (manifest != null)
            {
                var fi = new FileInfo(manifest);
                key = String.Concat(manifest, "|", fi.LastWriteTimeUtc.Ticks.ToString());
            }
            bool changed = false;
            if (!String.Equals(key, info.SiteKey, StringComparison.Ordinal))
            {
                SmServiceSite site = null;
                if (manifest != null)
                {
                    try
                    {
                        site = await GetSite(manifest).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Manager.AddMessage(LogPrefix + "Failed to read the service manifest " + manifest.ToQuoted() + " of service " + info.Service.Name.ToQuoted(), ex, MessageLevels.Debug);
                    }
                }
                var old = info.Site;
                info.Site = site;
                info.SiteKey = key;
                changed = !String.Equals(old?.FetchUrl, site?.FetchUrl, StringComparison.Ordinal);
            }
            var s = info.Site;
            if (s == null)
                return;
            var age = new TimeSpan(DateTime.UtcNow.Ticks - Interlocked.Read(ref info.BrandChecked));
            //  (a service that didn't answer, ex: offline, is tried again sooner)
            if (changed || (age >= (info.BrandOk ? BrandRefresh : BrandRetry)))
                RefreshBrand(info, s).RunAsync();
        }

        /// <summary>
        /// Fetch the icon and logo of a service (with the cached ETag, so an unchanged file is a 304) into the cache folder.
        /// </summary>
        async Task RefreshBrand(SmServiceInfo info, SmServiceSite site)
        {
            if (Interlocked.Exchange(ref info.BrandBusy, 1) != 0)
                return;
            try
            {
                var folder = GetBrandFolder(info);
                bool ok = false;
                foreach (var name in (String[])[IconFile, LogoFile])
                {
                    var r = await FetchBrandFile(site.FetchUrl, folder, name).ConfigureAwait(false);
                    if ((r == null) && (site.FallbackUrl != null))
                        r = await FetchBrandFile(site.FallbackUrl, folder, name).ConfigureAwait(false);
                    ok |= r != null;
                }
                LoadBrandStamps(info);
                info.BrandOk = ok;
            }
            catch (Exception ex)
            {
                SiteEx.OnException(ex);
            }
            finally
            {
                Interlocked.Exchange(ref info.BrandChecked, DateTime.UtcNow.Ticks);
                Volatile.Write(ref info.BrandBusy, 0);
            }
        }

        /// <summary>
        /// Fetch one brand file.
        /// </summary>
        /// <returns>True if the file was updated or is unchanged (304), false if the service has none (404, the cached file is removed), null if the service didn't answer (the cached file is kept)</returns>
        static async Task<bool?> FetchBrandFile(String baseUrl, String folder, String name)
        {
            var fn = Path.Combine(folder, name);
            var etagFn = fn + ".etag";
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + name);
                if (File.Exists(fn) && File.Exists(etagFn))
                {
                    var etag = File.ReadAllText(etagFn).Trim();
                    if (etag.Length > 0)
                        req.Headers.TryAddWithoutValidation("If-None-Match", etag);
                }
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                //  The services of this machine: their certificates may be for another host name (or self signed LAN certificates)
                var client = WebTools.GetSharedHttpClient(false, true, true);
                using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                var code = (int)res.StatusCode;
                if (code == 304)
                    return true;
                if ((code == 404) || (code == 410))
                {
                    PathExt.TryDeleteFile(fn);
                    PathExt.TryDeleteFile(etagFn);
                    return false;
                }
                if (!res.IsSuccessStatusCode)
                    return null;
                if (res.Content.Headers.ContentLength > MaxBrandSize)
                    return null;
                var data = await res.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                if (data.Length > MaxBrandSize)
                    return null;
                data = SanitizeSvg(data);
                if (data == null)
                    return null;
                PathExt.EnsureFolderExist(folder);
                var tmp = fn + ".tmp";
                await File.WriteAllBytesAsync(tmp, data, CancellationToken.None).ConfigureAwait(false);
                File.Move(tmp, fn, true);
                var newEtag = res.Headers.ETag?.ToString();
                if (String.IsNullOrEmpty(newEtag))
                    PathExt.TryDeleteFile(etagFn);
                else
                    await File.WriteAllTextAsync(etagFn, newEtag, CancellationToken.None).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// The svg elements that can run code or load content (removed).
        /// </summary>
        static readonly IReadOnlySet<String> UnsafeSvgElements = ReadOnlyData.Set<String>(StringComparer.Ordinal,
            "script", "foreignobject", "iframe", "embed", "object", "handler", "listener"
        );

        /// <summary>
        /// Make a downloaded svg safe to serve from this site: scripts, event handlers, foreign objects and links to other documents are removed
        /// (in an img element an svg can't run code, but the file is served by the server manager and could be opened directly).
        /// </summary>
        /// <param name="data">The svg (utf-8)</param>
        /// <returns>The safe svg, null if it isn't an svg</returns>
        static Byte[] SanitizeSvg(Byte[] data)
        {
            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Ignore,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaxBrandSize * 2,
                };
                using var ms = new MemoryStream(data, false);
                using var r = XmlReader.Create(ms, settings);
                var doc = XDocument.Load(r);
                var root = doc.Root;
                if ((root == null) || !root.Name.LocalName.FastEquals("svg"))
                    return null;
                foreach (var n in doc.DescendantNodes().OfType<XProcessingInstruction>().ToList())
                    n.Remove();
                foreach (var e in root.DescendantsAndSelf().ToList())
                {
                    if (UnsafeSvgElements.Contains(e.Name.LocalName.FastToLower()))
                    {
                        e.Remove();
                        continue;
                    }
                    foreach (var a in e.Attributes().ToList())
                    {
                        if (a.IsNamespaceDeclaration)
                            continue;
                        var an = a.Name.LocalName.FastToLower();
                        var v = a.Value;
                        var compact = new String(v.Where(c => !Char.IsWhiteSpace(c) && !Char.IsControl(c)).ToArray()).FastToLower();
                        if (an.StartsWith("on", StringComparison.Ordinal) || compact.Contains("javascript:") || compact.Contains("vbscript:"))
                        {
                            a.Remove();
                            continue;
                        }
                        if (an.FastEquals("href") || an.FastEquals("src"))
                        {
                            var t = v.Trim();
                            if (!(t.StartsWith('#') || t.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)))
                                a.Remove();
                        }
                    }
                }
                using var o = new MemoryStream();
                using (var w = XmlWriter.Create(o, new XmlWriterSettings { OmitXmlDeclaration = true, Encoding = new System.Text.UTF8Encoding(false) }))
                    doc.Save(w);
                return o.ToArray();
            }
            catch
            {
                return null;
            }
        }

        #endregion//Site
    }
}
