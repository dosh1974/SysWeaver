using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Net
{
    public abstract partial class HttpServerBase
    {
        #region Script policy (Content-Security-Policy)

        /// <summary>
        /// The end point (relative to the site root) that receives the reports of the browsers about script policy violations (see <see cref="HttpServerBaseParams.ScriptPolicy"/>)
        /// </summary>
        public const String ScriptPolicyReportUrl = "csp-report";

        /// <summary>
        /// The script policy without the report url, null for none (<see cref="HttpServerBaseParams.ScriptPolicy"/> with <see cref="HttpServerBaseParams.ScriptSources"/>)
        /// </summary>
        readonly String ScriptPolicy;

        /// <summary>
        /// True if the script policy is enforced, false if it is only reported (<see cref="HttpServerBaseParams.ScriptPolicyEnforced"/>)
        /// </summary>
        readonly bool ScriptPolicyEnforced;

        /// <summary>
        /// Build the script policy: the policy with the extra script sources added to its script-src directive
        /// </summary>
        /// <param name="policy">The policy (directives separated by ';'), null or empty for none</param>
        /// <param name="sources">Extra script sources, null for none</param>
        /// <returns>The policy, null for none</returns>
        public static String BuildScriptPolicy(String policy, String[] sources)
        {
            policy = policy?.Trim().TrimEnd(';');
            if (String.IsNullOrEmpty(policy))
                return null;
            var extra = sources?.Select(x => x?.Trim()).Where(x => !String.IsNullOrEmpty(x) && (x.IndexOfAny([';', ',', '\r', '\n']) < 0)).ToArray() ?? [];
            if (extra.Length == 0)
                return policy;
            var d = policy.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            var i = d.FindIndex(x => x.StartsWith("script-src ", StringComparison.OrdinalIgnoreCase) || x.Equals("script-src", StringComparison.OrdinalIgnoreCase));
            if (i < 0)
                d.Add("script-src 'self' " + String.Join(' ', extra));
            else
                d[i] = String.Concat(d[i], " ", String.Join(' ', extra));
            return String.Join("; ", d);
        }

        /// <summary>
        /// The header value of the script policy per prefix, with the report url (it must be absolute: a relative one is resolved against the page);
        /// when enforced it also holds the frame-ancestors policy (one Content-Security-Policy header), so nothing is built per response
        /// </summary>
        readonly ConcurrentDictionary<String, String> ScriptPolicies = new(StringComparer.Ordinal);

        String GetScriptPolicy(String prefix)
        {
            var c = ScriptPolicies;
            if (c.TryGetValue(prefix ?? "", out var v))
                return v;
            v = prefix == null ? ScriptPolicy : String.Concat(ScriptPolicy, "; report-uri ", prefix, ScriptPolicyReportUrl);
            var fa = FrameAncestorsCsp;
            if (ScriptPolicyEnforced && (fa != null))
                v = String.Concat(fa, "; ", v);
            //  The Host header is client controlled: only a bounded number of prefixes are remembered
            if (c.Count < 1024)
                c.TryAdd(prefix ?? "", v);
            return v;
        }

        /// <summary>
        /// Add the script policy to a response (after the frame-ancestors policy, see <see cref="HttpServerBaseParams.FrameAncestors"/>)
        /// </summary>
        /// <param name="data">The request</param>
        /// <param name="frameAncestors">The frame-ancestors policy (also sent when there is no script policy), null for none</param>
        void SetPolicyHeaders(HttpServerRequest data, String frameAncestors)
        {
            var sp = ScriptPolicy;
            if (sp == null)
            {
                if (frameAncestors != null)
                    data.SetResHeader("Content-Security-Policy", frameAncestors);
                return;
            }
            var v = GetScriptPolicy(data.Prefix);
            if (ScriptPolicyEnforced)
            {
                data.SetResHeader("Content-Security-Policy", v);
                return;
            }
            if (frameAncestors != null)
                data.SetResHeader("Content-Security-Policy", frameAncestors);
            data.SetResHeader("Content-Security-Policy-Report-Only", v);
        }

        long ScriptPolicyReports;

        /// <summary>
        /// The reports about a page entry point (the older `&lt;body onload="pageMain()"&gt;`, taken over by sw/core.js like data-sw-main), not logged
        /// </summary>
        long ScriptPolicyEntryPoints;

        static readonly System.Text.RegularExpressions.Regex EntryPointRx = new(@"^\s*[A-Za-z_$][\w$]*(\.[A-Za-z_$][\w$]*)*\s*\(\s*\)\s*;?\s*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>
        /// True if the sample of an inline handler is a page entry point that sw/core.js runs without inline script (a call of a function without arguments)
        /// </summary>
        /// <param name="sample">The sample of the report</param>
        /// <returns>True for "pageMain()", "Sw.AuthUi.LoginMain()" ...</returns>
        public static bool IsEntryPoint(String sample)
            => (sample != null) && EntryPointRx.IsMatch(sample);

        /// <summary>
        /// The violations that were logged (one log line per directive, blocked source and page), at most <see cref="MaxLoggedViolations"/>
        /// </summary>
        readonly ConcurrentDictionary<String, long> LoggedViolations = new(StringComparer.Ordinal);

        const int MaxLoggedViolations = 1000;

        const int MaxReportBytes = 16384;

        /// <summary>
        /// A field of a violation report: the reporting api name (camel case) or the old report-uri name (kebab case)
        /// </summary>
        static String ReportField(JsonElement e, String name, String oldName)
        {
            if (e.ValueKind != JsonValueKind.Object)
                return null;
            if (e.TryGetProperty(name, out var v) || e.TryGetProperty(oldName, out v))
                return v.ValueKind == JsonValueKind.String ? v.GetString() : (v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null);
            return null;
        }

        /// <summary>
        /// An url of a report without its query string and fragment (they may hold tokens), at most 200 chars
        /// </summary>
        static String ReportUrl(String u)
        {
            if (String.IsNullOrEmpty(u))
                return "";
            var q = u.IndexOfAny(['?', '#']);
            if (q >= 0)
                u = u.Substring(0, q);
            return u.Length > 200 ? u.Substring(0, 200) : u;
        }

        /// <summary>
        /// Receive a violation report of the script policy ("csp-report", sent by the browser): counted, and logged once per directive, blocked source and page
        /// </summary>
        async ValueTask HandleScriptPolicyReport(HttpServerRequest data, HttpSession session)
        {
            data.SetResStatusCode(204);
            if (data.HttpMethod != HttpServerMethods.POST)
                return;
            Interlocked.Increment(ref ScriptPolicyReports);
            Byte[] buf = new Byte[MaxReportBytes];
            int n = 0;
            try
            {
                var s = data.InputStream;
                if (s == null)
                    return;
                for (; ; )
                {
                    var r = await s.ReadAsync(buf.AsMemory(n)).ConfigureAwait(false);
                    if (r <= 0)
                        break;
                    n += r;
                    if (n >= buf.Length)
                        return;
                }
                using var doc = JsonDocument.Parse(buf.AsMemory(0, n));
                var root = doc.RootElement;
                //  report-uri: { "csp-report": {...} }, reporting api: [ { "type": "csp-violation", "body": {...} } ]
                var items = root.ValueKind == JsonValueKind.Array
                    ? root.EnumerateArray().Select(x => x.TryGetProperty("body", out var b) ? b : x).ToArray()
                    : [root.TryGetProperty("csp-report", out var cr) ? cr : root];
                foreach (var e in items.Take(10))
                {
                    var dir = ReportField(e, "effectiveDirective", "effective-directive") ?? ReportField(e, "violatedDirective", "violated-directive") ?? "?";
                    var blocked = ReportUrl(ReportField(e, "blockedURL", "blocked-uri"));
                    var doc2 = ReportUrl(ReportField(e, "documentURL", "document-uri"));
                    var src = ReportUrl(ReportField(e, "sourceFile", "source-file"));
                    var line = ReportField(e, "lineNumber", "line-number");
                    //  The page entry point `<body onload="pageMain()">`: the browser checks it while parsing, sw/core.js calls the function itself (not a violation)
                    var sample = ReportField(e, "sample", "script-sample");
                    if (dir.StartsWith("script-src-attr", StringComparison.Ordinal) && (sample != null) && IsEntryPoint(sample))
                    {
                        Interlocked.Increment(ref ScriptPolicyEntryPoints);
                        continue;
                    }
                    var key = String.Concat(dir, "|", blocked, "|", doc2);
                    var lv = LoggedViolations;
                    if (lv.ContainsKey(key) || (lv.Count >= MaxLoggedViolations) || !lv.TryAdd(key, DateTime.UtcNow.Ticks))
                        continue;
                    var mode = ScriptPolicyEnforced ? "blocked" : "would block";
                    Msg?.AddMessage(String.Concat(Prefix, "The script policy ", mode, " \"", dir, "\" of ", String.IsNullOrEmpty(blocked) ? "an inline script" : blocked.ToQuoted(),
                        " on ", doc2.ToQuoted(), String.IsNullOrEmpty(src) ? "" : String.Concat(" (", src, line == null ? "" : ":" + line, ")"), " [", data.GetIpAddress(), "]"), MessageLevels.Warning);
                }
            }
            catch
            {
                //  A malformed report is ignored
            }
        }

        #endregion//Script policy (Content-Security-Policy)
    }
}
