using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using SysWeaver.MicroService;

namespace SysWeaver.Net
{
    /// <summary>
    /// Problems per client address: every address caught by the probe trap is one row on the problems page (one exception tracker per address);
    /// the intrusion detection reports are ONE row for all addresses ("Intrusion": count, time, latest report and address). The count of the row is increased for every request of the address that the
    /// trap answers (or every report of the intrusion detection), so a probe that asks for hundreds of urls is one problem, not hundreds of log lines.
    /// The problems have actions: look up the address, and lift the ban of a banned address.
    /// </summary>
    public abstract partial class HttpServerBase : IHaveProblemActions
    {
        /// <summary>
        /// The system name of the statistics (and problems) of the http server
        /// </summary>
        const String StatsSystem = "HttpServer";

        /// <summary>
        /// The prefix of the problem source of an address caught by the probe trap (followed by the address key)
        /// </summary>
        const String ProbeProblemPrefix = "Probe trap ";

        /// <summary>
        /// The prefix of the problem source of an address reported by the intrusion detection (followed by the address key)
        /// </summary>
        const String IntrusionProblemPrefix = "Intrusion ";

        /// <summary>
        /// The maximum number of addresses with a problem of one kind (when reached, the half that was quiet the longest is dropped)
        /// </summary>
        const int MaxAddressProblems = 1000;

        /// <summary>
        /// A problem of one client address
        /// </summary>
        sealed class AddressProblem
        {
            public AddressProblem(String key, String ip)
            {
                Key = key;
                Ip = ip;
            }

            /// <summary>
            /// The address key (<see cref="HttpIpRateLimiters.GetKey(string)"/>: the address, or the /64 network of an IPv6 address)
            /// </summary>
            public readonly String Key;

            /// <summary>
            /// The latest exact client address
            /// </summary>
            public volatile String Ip;

            public readonly ExceptionTracker Tracker = new ExceptionTracker();

            /// <summary>
            /// The report of a probe trap problem (its text is made when it's shown), null for other problems
            /// </summary>
            public ProbeReport Probe;
        }

        /// <summary>
        /// The problems of one kind, per address key
        /// </summary>
        sealed class AddressProblems
        {
            public AddressProblems(String prefix)
            {
                Prefix = prefix;
            }

            /// <summary>
            /// The prefix of the problem source
            /// </summary>
            public readonly String Prefix;

            readonly ConcurrentDictionary<String, AddressProblem> Map = new(StringComparer.Ordinal);

            int Count;

            /// <summary>
            /// The number of addresses with a problem
            /// </summary>
            public int Addresses => Volatile.Read(ref Count);

            /// <summary>
            /// Get the problem of an address, it's created if it doesn't exist
            /// </summary>
            /// <param name="key">The address key</param>
            /// <param name="ip">The exact address</param>
            /// <param name="create">Called once on the created problem (before it can be seen), may be null</param>
            /// <param name="added">True if the problem was created</param>
            /// <returns>The problem</returns>
            public AddressProblem Get(String key, String ip, Action<AddressProblem> create, out bool added)
            {
                key ??= "";
                var m = Map;
                if (m.TryGetValue(key, out var p))
                {
                    added = false;
                    if (ip != null)
                        p.Ip = ip;
                    return p;
                }
                var n = new AddressProblem(key, ip);
                create?.Invoke(n);
                p = m.GetOrAdd(key, n);
                added = ReferenceEquals(p, n);
                if (added)
                {
                    if (Interlocked.Increment(ref Count) > MaxAddressProblems)
                        Prune();
                }
                else if (ip != null)
                    p.Ip = ip;
                return p;
            }

            /// <summary>
            /// Get the problem of a problem source
            /// </summary>
            /// <param name="source">The problem source (prefix and address key)</param>
            /// <returns>The problem, null if the source isn't a problem of this kind</returns>
            public AddressProblem FromSource(String source)
            {
                if ((source == null) || !source.StartsWith(Prefix, StringComparison.Ordinal))
                    return null;
                return Map.TryGetValue(source.Substring(Prefix.Length), out var p) ? p : null;
            }

            void Prune()
            {
                var m = Map;
                var all = m.ToArray();
                if (all.Length <= MaxAddressProblems)
                    return;
                Array.Sort(all, (x, y) => x.Value.Tracker.LastTime.CompareTo(y.Value.Tracker.LastTime));
                for (int i = 0; i < all.Length / 2; ++i)
                    if (m.TryRemove(all[i]))
                        Interlocked.Decrement(ref Count);
            }

            /// <summary>
            /// The statistics of the exception trackers (one problem per address)
            /// </summary>
            public IEnumerable<Stats> GetStats(String system)
            {
                if (Volatile.Read(ref Count) <= 0)
                    yield break;
                foreach (var p in Map.Values)
                    foreach (var s in p.Tracker.GetStats(system, String.Concat(Prefix, p.Key, ".")))
                        yield return s;
            }
        }

        /// <summary>
        /// The addresses caught by the probe trap
        /// </summary>
        readonly AddressProblems ProbeProblems = new AddressProblems(ProbeProblemPrefix);

        /// <summary>
        /// The addresses reported by the intrusion detection
        /// </summary>
        readonly AddressProblems IntrusionProblems = new AddressProblems(IntrusionProblemPrefix);

        /// <summary>
        /// The report of an address caught by the probe trap: the counts are updated per request, the (markdown) text is made when it's shown
        /// </summary>
        sealed class ProbeReport : MarkdownReportException
        {
            public ProbeReport(HttpServerBase server, AddressProblem problem, String url, String userAgent)
            {
                Server = server;
                Problem = problem;
                FirstUrl = BanEntry.Cap(url);
                UserAgent = userAgent;
            }

            readonly HttpServerBase Server;
            readonly AddressProblem Problem;

            /// <summary>
            /// The first url (the probe that caught the address)
            /// </summary>
            readonly String FirstUrl;

            readonly String UserAgent;

            /// <summary>
            /// The latest url
            /// </summary>
            public volatile String LastUrl;

            /// <summary>
            /// The number of requests for a probe url
            /// </summary>
            public long Probes;

            /// <summary>
            /// The number of requests of the address (or session) while banned
            /// </summary>
            public long Banned;

            /// <summary>
            /// The number of decoy files served
            /// </summary>
            public long Decoys;

            /// <summary>
            /// The decoy identity of the address, -1 if no decoy was served
            /// </summary>
            public int DecoyIdentity = -1;

            /// <summary>
            /// The AWS key id of the decoy identity, null if no decoy was served
            /// </summary>
            public volatile String DecoyAwsKey;

            /// <summary>
            /// Set to 1 when the first decoy was logged
            /// </summary>
            public int DecoyLogged;

            static String N(long v) => v.ToString(CultureInfo.InvariantCulture);

            public override String Message
            {
                get
                {
                    var p = Problem;
                    var ip = p.Ip ?? p.Key;
                    var sb = new StringBuilder();
                    //  The first line: a stable summary (it's what the problem log shows)
                    sb.Append("Probe trap: ").Append(IpLink(ip)).Append(" asked for ").Append(Code(FirstUrl)).Append("\n\n");
                    var t = Server.ProbeTrap;
                    var ban = t?.Find(p.Key);
                    if (ban != null)
                        sb.Append("- **Banned until:** ").Append(new DateTime(Interlocked.Read(ref ban.UntilTicks), DateTimeKind.Utc).ToString("u", CultureInfo.InvariantCulture)).Append('\n');
                    else if ((t != null) && t.IsNeverBanned(ip))
                        sb.Append("- **Not banned:** the address is in the never ban list\n");
                    else
                        sb.Append("- **Not banned:** the ban has ended (or bans are disabled)\n");
                    sb.Append("- **Probe urls:** ").Append(N(Interlocked.Read(ref Probes)))
                        .Append(", **requests while banned:** ").Append(N(Interlocked.Read(ref Banned)))
                        .Append(", **decoys served:** ").Append(N(Interlocked.Read(ref Decoys))).Append('\n');
                    var id = Volatile.Read(ref DecoyIdentity);
                    if (id >= 0)
                        sb.Append("- **Decoy identity:** ").Append(id.ToString(CultureInfo.InvariantCulture)).Append(" (AWS key ").Append(Code(DecoyAwsKey)).Append(")\n");
                    if (!String.IsNullOrEmpty(UserAgent))
                        sb.Append("- **User agent:** ").Append(Code(UserAgent.Length > 200 ? String.Concat(UserAgent.AsSpan(0, 200), "…") : UserAgent)).Append('\n');
                    var last = LastUrl;
                    if (!String.IsNullOrEmpty(last))
                        sb.Append("- **Latest url:** ").Append(Code(last)).Append('\n');
                    if (ban != null)
                    {
                        var urls = ban.GetUrls(out var count);
                        if (urls.Length > 0)
                        {
                            sb.Append("\n**Urls** (").Append(count.ToString(CultureInfo.InvariantCulture)).Append(count == 1 ? " url" : " different urls").Append(count > urls.Length ? ", the first ones" : "").Append("):\n\n~~~text\n");
                            foreach (var u in urls)
                                sb.Append(u.Replace("~~~", "~ ~ ~")).Append('\n');
                            sb.Append("~~~\n");
                        }
                    }
                    return sb.ToString().TrimEnd('\n');
                }
            }
        }

        /// <summary>
        /// Get (or create) the probe trap problem of an address
        /// </summary>
        /// <param name="data">The request</param>
        /// <param name="ip">The client address</param>
        /// <param name="url">The url</param>
        /// <returns>The problem</returns>
        AddressProblem GetProbeProblem(HttpServerRequest data, String ip, String url)
        {
            String ua = null;
            try
            {
                ua = data.GetReqHeader("User-Agent");
            }
            catch
            {
            }
            return ProbeProblems.Get(HttpIpRateLimiters.GetKey(ip), ip, p => p.Probe = new ProbeReport(this, p, url, ua), out _);
        }

        /// <summary>
        /// Count a request answered by the probe trap on the problem of the address
        /// </summary>
        /// <param name="data">The request</param>
        /// <param name="ip">The client address</param>
        /// <param name="url">The url</param>
        /// <param name="probe">True for a request for a probe url, false for a request while banned</param>
        void CountProbeProblem(HttpServerRequest data, String ip, String url, bool probe)
        {
            try
            {
                var p = GetProbeProblem(data, ip, url);
                var r = p.Probe;
                r.LastUrl = BanEntry.Cap(url);
                if (probe)
                    Interlocked.Increment(ref r.Probes);
                else
                    Interlocked.Increment(ref r.Banned);
                p.Tracker.OnException(r);
            }
            catch
            {
                //  Never let the problem tracking break the trap
            }
        }

        /// <summary>
        /// Count a served decoy on the problem of the address
        /// </summary>
        /// <param name="data">The request</param>
        /// <param name="ip">The client address</param>
        /// <param name="url">The url</param>
        /// <param name="identity">The decoy identity</param>
        /// <param name="awsKey">The AWS key id of the identity</param>
        /// <returns>True if this is the first decoy served to the address (log it)</returns>
        bool CountProbeDecoy(HttpServerRequest data, String ip, String url, int identity, String awsKey)
        {
            try
            {
                var r = GetProbeProblem(data, ip, url).Probe;
                Interlocked.Increment(ref r.Decoys);
                r.DecoyAwsKey = awsKey;
                Volatile.Write(ref r.DecoyIdentity, identity);
                return Interlocked.Exchange(ref r.DecoyLogged, 1) == 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Report an intrusion on the problem of the address
        /// </summary>
        /// <param name="info">The intrusion</param>
        /// <param name="request">The request that triggered it</param>
        /// <returns>True if this is the first report of the address (log it)</returns>
        bool ReportIntrusionProblem(IntrusionInfo info, HttpServerRequest request)
        {
            String ip = null;
            try
            {
                ip = request?.GetIpAddress();
            }
            catch
            {
            }
            var key = info.Address ?? HttpIpRateLimiters.GetKey(ip ?? "");
            var p = IntrusionProblems.Get(key, ip, null, out var added);
            var report = new MarkdownReportException(IntrusionMarkdown(info, p.Ip ?? key));
            //  The address keeps its latest time (pruning) and the first report of it is logged, the statistics are one entry for all addresses
            p.Tracker.OnException(report);
            IntrusionTracker.OnException(report);
            LastIntrusion = p;
            return added;
        }

        /// <summary>
        /// The prefix of the intrusion statistics, the problem source is "Intrusion"
        /// </summary>
        const String IntrusionStatsPrefix = "Intrusion.";

        /// <summary>
        /// Every intrusion report (all addresses): one problem, its text is the latest report
        /// </summary>
        readonly ExceptionTracker IntrusionTracker = new ExceptionTracker();

        /// <summary>
        /// The address of the latest intrusion report, null if none
        /// </summary>
        volatile AddressProblem LastIntrusion;

        /// <summary>
        /// The format of the client address statistics (a link to information about the address)
        /// </summary>
        static readonly SysWeaver.Data.TableDataIpAttribute IntrusionIpFormat = new();

        /// <summary>
        /// The intrusion statistics: one entry for all addresses ("Intrusion.Count", "Time", "Exception" (the latest report), "Ip", "Addresses")
        /// </summary>
        IEnumerable<Stats> GetIntrusionStats(String sys)
        {
            var last = LastIntrusion;
            if (last == null)
                yield break;
            foreach (var e in IntrusionTracker.GetStats(sys, IntrusionStatsPrefix))
                yield return e;
            yield return new Stats(sys, IntrusionStatsPrefix + "Ip", last.Ip ?? last.Key, "The client address of the latest intrusion report", IntrusionIpFormat);
            yield return new Stats(sys, IntrusionStatsPrefix + "Addresses", IntrusionProblems.Addresses, "The number of different client addresses with an intrusion report (at most " + MaxAddressProblems.ToString(CultureInfo.InvariantCulture) + " are kept)");
        }

        /// <summary>
        /// A markdown link from an address to the information about it (owner, location, abuse contact), the page of the "Look up IP" action
        /// </summary>
        /// <param name="ip">The address</param>
        /// <returns>The markdown link</returns>
        static String IpLink(String ip)
            => String.Concat("[", MarkdownReportException.Escape(ip), "](", SysWeaver.Data.TableDataConsts.ExternalInfoRoot, "ip/", Uri.EscapeDataString(ip), ")");

        /// <summary>
        /// The text of an intrusion on the problems page (markdown, the first line a summary)
        /// </summary>
        static String IntrusionMarkdown(IntrusionInfo info, String ip)
        {
            var sb = new StringBuilder();
            var errors = String.Equals(info.Kind, "errors", StringComparison.Ordinal);
            sb.Append("Possible intrusion: ").Append(IpLink(ip))
                .Append(errors ? " got error answers for " : " called tracked API's ")
                .Append(errors ? info.UrlCount.ToString(CultureInfo.InvariantCulture) : info.Requests.ToString(CultureInfo.InvariantCulture))
                .Append(errors ? " different urls" : " times")
                .Append("\n\n");
            sb.Append("- **Kind:** ").Append(errors ? "many error answers (ex: scanning for files or API's)" : "many calls to tracked API's (ex: password guessing)").Append('\n');
            sb.Append("- **Requests:** ").Append(info.Requests.ToString(CultureInfo.InvariantCulture)).Append(" since the previous report\n");
            sb.Append("- **Urls:** ").Append(info.UrlCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
            if (!String.IsNullOrEmpty(info.Urls))
            {
                sb.Append("\n~~~text\n");
                foreach (var u in info.Urls.Split(", "))
                    sb.Append(u.Replace("~~~", "~ ~ ~")).Append('\n');
                sb.Append("~~~");
            }
            return sb.ToString().TrimEnd('\n');
        }

        /// <summary>
        /// The actions of the address problems on the problems page: "Look up IP" and, for a banned address, "Lift ban"
        /// </summary>
        /// <param name="system">The system of the problem</param>
        /// <param name="source">The source of the problem</param>
        /// <returns>The actions, null if the problem isn't an address problem of this server</returns>
        public IEnumerable<ProblemAction> GetProblemActions(String system, String source)
        {
            if (!String.Equals(system, StatsSystem, StringComparison.Ordinal) || (source == null))
                return null;
            //  The intrusion problem (all addresses): the actions are for the address of the latest report
            var p = String.Equals(source, IntrusionStatsPrefix.TrimEnd('.'), StringComparison.Ordinal) ? LastIntrusion : ProbeProblems.FromSource(source);
            if (p == null)
                return null;
            var ip = p.Ip;
            var list = new List<ProblemAction>();
            if (!String.IsNullOrEmpty(ip))
                list.Add(ProblemAction.LookupIp(ip));
            var ban = ProbeTrap?.Find(p.Key);
            if (ban != null)
                list.Add(new ProblemAction("Lift ban", String.Concat("Lift the ban of ", p.Key, ": it can use the site again"), String.Concat("../Api/debug/LiftIpBan?\"", ban.LiftToken, "\""), null,
                    String.Concat("Lift the ban of ", p.Key, "? It can use the site again (it asked for \"", ban.TriggerUrl, "\")")));
            return list;
        }

        /// <summary>
        /// The statistics of the address problems
        /// </summary>
        IEnumerable<Stats> GetAddressProblemStats(String sys)
        {
            foreach (var e in ProbeProblems.GetStats(sys))
                yield return e;
        }
    }
}
