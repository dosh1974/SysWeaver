using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{
    public partial class ServiceManager
    {
        /// <summary>
        /// A row in the problems table: the failures of one part of a system, as tracked by an <see cref="ExceptionTracker"/>
        /// </summary>
        [SysWeaver.Data.TableDataCard("problem@services/cards")]
        [TableDataPrimaryKey(nameof(System), nameof(Source))]
        [TableDataDefaultOrder("-" + nameof(LastTime))]
        public sealed class ProblemRow
        {
            /// <summary>
            /// The system that had the problems
            /// </summary>
            public String System;

            /// <summary>
            /// The part of the system that had the problems (the name of the exception tracker)
            /// </summary>
            [TableDataText(40)]
            public String Source;

            /// <summary>
            /// The number of failures since the service started
            /// </summary>
            public long Count;

            /// <summary>
            /// The time of the last failure (UTC)
            /// </summary>
            [TableDataSortDesc]
            public DateTime LastTime;

            /// <summary>
            /// The last exception (message and call stack), or the last report (ex: an intruder alert), as markdown on the problems page
            /// </summary>
            [TableDataMd(64)]
            public String LastException;

            /// <summary>
            /// Actions for the problem, from the service that reported it (see <see cref="IHaveProblemActions"/>), null if there are none
            /// </summary>
            //  The value is "-" followed by 6 parts per action (text, title, url, icon, confirm and visible = "1"), so action n (0 based) uses {2+6n} .. {7+6n}.
            //  The unused actions have empty parts (hidden by the empty visible part).
            [TableDataActionsFull(
                "{2}", "{3}", "{4}", "{5}", "{6}", "{7}", "",
                "{8}", "{9}", "{10}", "{11}", "{12}", "{13}", "",
                "{14}", "{15}", "{16}", "{17}", "{18}", "{19}", "",
                "{20}", "{21}", "{22}", "{23}", "{24}", "{25}", "",
                "{26}", "{27}", "{28}", "{29}", "{30}", "{31}", "")]
            public String Actions;
        }

        /// <summary>
        /// Get the problems (failures) of all systems, from the statistics of the exception trackers.
        /// Not every failure is logged one by one (to avoid flooding the log, ex: a denial of service attempt, see LogNewProblems: rate limited warnings per part), but every tracked failure is counted here.
        /// </summary>
        /// <returns>One row per exception tracker with at least one failure</returns>
        public List<ProblemRow> GetProblems() => CollectProblems(null);

        /// <summary>
        /// Get the problems (see <see cref="GetProblems"/>)
        /// </summary>
        /// <param name="markdownRows">If not null, the rows whose <see cref="ProblemRow.LastException"/> is markdown (a <see cref="MarkdownReportException"/>) are added</param>
        /// <returns>One row per exception tracker with at least one failure</returns>
        List<ProblemRow> CollectProblems(HashSet<ProblemRow> markdownRows)
        {
            Dictionary<String, ProblemRow> rows = new(StringComparer.Ordinal);
            List<ProblemRow> list = new();
            ProblemRow Get(Stats s, String suffix)
            {
                var n = s.Name ?? "";
                var source = n.EndsWith(suffix, StringComparison.Ordinal) ? n.Substring(0, n.Length - suffix.Length) : n;
                source = source.TrimEnd('.');
                var key = String.Concat(s.System, "\n", source);
                if (!rows.TryGetValue(key, out var row))
                {
                    row = new ProblemRow
                    {
                        System = s.System,
                        Source = source.Length > 0 ? source : "-",
                    };
                    rows.Add(key, row);
                    list.Add(row);
                }
                return row;
            }
            foreach (var s in GetStats())
            {
                switch (s.Description)
                {
                    case ExceptionTracker.StatsCountDesc:
                        Get(s, "Count").Count = s.Value is long l ? l : 0;
                        break;
                    case ExceptionTracker.StatsTimeDesc:
                        Get(s, "Time").LastTime = s.Value is DateTime t ? t : default;
                        break;
                    case ExceptionTracker.StatsExceptionDesc:
                        var row = Get(s, "Exception");
                        row.LastException = s.Value as String;
                        if (ExceptionTracker.IsMarkdown(s))
                            markdownRows?.Add(row);
                        break;
                }
            }
            return list;
        }

        /// <summary>
        /// Get the problems with <see cref="ProblemRow.LastException"/> as markdown (for the problems page): a report is already markdown,
        /// the text of an exception becomes its message (bold), its type and its call stack (a code block)
        /// </summary>
        /// <returns>One row per exception tracker with at least one failure</returns>
        List<ProblemRow> GetProblemsAsMarkdown()
        {
            var md = new HashSet<ProblemRow>();
            var rows = CollectProblems(md);
            foreach (var r in rows)
                if (!md.Contains(r))
                    r.LastException = ExceptionToMarkdown(r.LastException);
            return rows;
        }

        /// <summary>
        /// Convert the text of an exception (Exception.ToString: "Type: Message", inner exceptions and the call stack) to markdown
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>Markdown: the message in bold, the type as code and the rest in a code block</returns>
        static String ExceptionToMarkdown(String text)
        {
            if (String.IsNullOrWhiteSpace(text))
                return text;
            var nl = text.IndexOfAny(LineBreaks);
            var first = (nl < 0 ? text : text.Substring(0, nl)).Trim();
            var rest = nl < 0 ? "" : text.Substring(nl).Trim('\r', '\n');
            String type = null;
            var msg = first;
            var c = first.IndexOf(": ", StringComparison.Ordinal);
            if (c > 0)
            {
                var t = first.Substring(0, c);
                if ((t.IndexOf(' ') < 0) && (t.IndexOf('.') > 0))
                {
                    type = t;
                    msg = first.Substring(c + 2).Trim();
                }
            }
            else if ((first.IndexOf(' ') < 0) && (first.IndexOf('.') > 0))
            {
                //  An exception without a message ("System.Exception")
                type = first;
                msg = "";
            }
            var sb = new StringBuilder();
            if (msg.Length > 0)
                sb.Append("**").Append(MarkdownReportException.Escape(msg)).Append("**");
            if (type != null)
            {
                if (sb.Length > 0)
                    sb.Append("\n\n");
                sb.Append(MarkdownReportException.Code(type));
            }
            if (rest.Length > 0)
                sb.Append("\n\n~~~text\n").Append(rest.Replace("~~~", "~ ~ ~")).Append("\n~~~");
            return sb.ToString();
        }

        /// <summary>
        /// The first line of a markdown report as plain text (for the log): without the escapes, the bold markers, the code span ticks and the link urls (a link is its text)
        /// </summary>
        /// <param name="markdown">The markdown</param>
        /// <returns>The first line as text</returns>
        static String MarkdownFirstLineToText(String markdown)
        {
            if (String.IsNullOrEmpty(markdown))
                return "";
            var nl = markdown.IndexOfAny(LineBreaks);
            var s = nl < 0 ? markdown : markdown.Substring(0, nl);
            var sb = new StringBuilder(s.Length);
            //  The "](url)" part of the current link, skipped
            int linkFrom = -1, linkTo = -1;
            for (int i = 0; i < s.Length; ++i)
            {
                var ch = s[i];
                if (i == linkFrom)
                {
                    i = linkTo;
                    linkFrom = -1;
                    continue;
                }
                if ((ch == '\\') && (i + 1 < s.Length) && (s[i + 1] > ' ') && (s[i + 1] < 128) && !Char.IsAsciiLetterOrDigit(s[i + 1]))
                {
                    sb.Append(s[++i]);
                    continue;
                }
                if ((ch == '[') && (linkFrom < 0))
                {
                    var close = s.IndexOf("](", i + 1, StringComparison.Ordinal);
                    var end = close < 0 ? -1 : s.IndexOf(')', close + 2);
                    if (end > 0)
                    {
                        linkFrom = close;
                        linkTo = end;
                        continue;
                    }
                }
                if ((ch == '`') || ((ch == '*') && (i + 1 < s.Length) && (s[i + 1] == '*')))
                {
                    if (ch == '*')
                        ++i;
                    continue;
                }
                sb.Append(ch);
            }
            return sb.ToString().Trim();
        }

        /// <summary>
        /// Problems: how often each part of the system failed, when it last failed and why (from the exception trackers).
        /// Use this to find problems, not every failure is written to the log.
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.OpsDev)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1, WebApiCaches.Globally)]
        [WebMenuTable(null, "Monitoring/{0}", "Problems", "How often each part of the system failed, when and why (not every failure is logged)", "IconTableStats", 3)]
        public Task<TableData> ProblemsTable(TableDataRequest r, HttpServerRequest context) => TableDataTools.Get(context, r, 1000, WithProblemActions(GetProblemsAsMarkdown()), "Problems");


        #region Problem log

        /// <summary>
        /// The number of prune cycles (2 s each) between two scans for new problems (10 s)
        /// </summary>
        const int ProblemLogPruneCycles = 5;

        /// <summary>
        /// A part that keeps failing is logged at most this often (the Problems table and the exception trackers have the details)
        /// </summary>
        static readonly long ProblemLogRepeatTicks = TimeSpan.FromHours(1).Ticks;

        /// <summary>
        /// The longest message text logged (the first line of the last exception)
        /// </summary>
        const int ProblemLogMaxMessage = 300;

        sealed class ProblemLogState
        {
            public long LoggedCount;
            public long LastLogTicks;
            public String LastMessage;
        }

        readonly Dictionary<String, ProblemLogState> ProblemLog = new(StringComparer.Ordinal);

        /// <summary>
        /// Log the failures that the exception trackers counted since the last scan (called every 10 s).
        /// Not every failure is logged (a denial of service attempt or a dead end point could flood the log): each part (exception tracker) is logged
        /// as a warning when it first fails, then at most once per hour while it keeps failing (with the number of failures since the last report).
        /// A report with a new message includes the full exception.
        /// All failures are counted in the problems table (<see cref="ProblemsTable"/>).
        /// </summary>
        void LogNewProblems()
        {
            try
            {
                var now = DateTime.UtcNow.Ticks;
                var log = ProblemLog;
                lock (log)
                {
                    var md = new HashSet<ProblemRow>();
                    foreach (var p in CollectProblems(md))
                    {
                        var key = String.Concat(p.System, "\n", p.Source);
                        if (!log.TryGetValue(key, out var st))
                        {
                            st = new ProblemLogState();
                            log.Add(key, st);
                        }
                        //  A tracker that was replaced (ex: a service registered again) starts over
                        if (p.Count < st.LoggedCount)
                            st.LoggedCount = 0;
                        var n = p.Count - st.LoggedCount;
                        if (n <= 0)
                            continue;
                        var ex = p.LastException ?? "";
                        var nl = ex.IndexOfAny(LineBreaks);
                        var isMd = md.Contains(p);
                        var msg = isMd ? MarkdownFirstLineToText(ex) : (nl < 0 ? ex : ex.Substring(0, nl)).Trim();
                        if (msg.Length > ProblemLogMaxMessage)
                            msg = msg.Substring(0, ProblemLogMaxMessage - 1) + "…";
                        var first = st.LastLogTicks == 0;
                        var newMessage = !String.Equals(msg, st.LastMessage, StringComparison.Ordinal);
                        var since = now - st.LastLogTicks;
                        if (!first && (since < ProblemLogRepeatTicks))
                            continue;
                        String text;
                        if (first)
                            text = n == 1
                                ? $"{Tag} Problem in \"{p.System}\" {p.Source}: {msg}"
                                : $"{Tag} Problem in \"{p.System}\" {p.Source}, {n} failures since the start: {msg}";
                        else
                        {
                            var minutes = Math.Max(1, (int)Math.Round(TimeSpan.FromTicks(since).TotalMinutes));
                            text = $"{Tag} Problem in \"{p.System}\" {p.Source}, {n} {(n == 1 ? "failure" : "failures")} in the last {minutes} {(minutes == 1 ? "minute" : "minutes")} ({p.Count} in total), the latest: {msg}";
                        }
                        //  The full exception (call stack) once per message, repeats only name it
                        if (newMessage && (nl >= 0) && !isMd)
                            text = String.Concat(text, "\n", ex);
                        AddMessage(text, MessageLevels.Warning);
                        st.LoggedCount = p.Count;
                        st.LastLogTicks = now;
                        st.LastMessage = msg;
                    }
                }
            }
            catch
            {
                //  Never let the problem log break the periodic prune
            }
        }

        static readonly Char[] LineBreaks = ['\r', '\n'];

        #endregion//Problem log
    }
}
