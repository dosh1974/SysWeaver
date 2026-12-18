using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// Functions used to download and parse the documentation pages of AI providers (markdown or html tables, prices, token counts, modalities).
    /// The pages change now and then, so the parsers that use these will have to be fixed every now and then.
    /// </summary>
    public static class AiModelDocParser
    {
        /// <summary>
        /// The user agent used when downloading documentation pages (some sites refuse requests without one)
        /// </summary>
        public const String UserAgent = "Mozilla/5.0 (compatible; SysWeaver.AI model catalog)";

        /// <summary>
        /// Download a text page
        /// </summary>
        /// <param name="url">The url</param>
        /// <param name="cancel">Cancellation token</param>
        /// <returns>The text of the page</returns>
        /// <exception cref="HttpRequestException">If the request fails</exception>
        public static async Task<String> Download(String url, CancellationToken cancel = default)
        {
            var c = WebTools.GetSharedHttpClient();
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Accept", "text/markdown, text/plain, application/json, */*");
            using var res = await c.SendAsync(req, cancel).ConfigureAwait(false);
            res.EnsureSuccessStatusCode();
            return await res.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        }

        /// <summary>
        /// Download several pages, at most a few at a time
        /// </summary>
        /// <param name="urls">The urls</param>
        /// <param name="maxConcurrent">The maximum number of concurrent downloads</param>
        /// <param name="cancel">Cancellation token</param>
        /// <returns>The text of each page (same order as the urls), null for a page that failed (after two retries)</returns>
        public static async Task<String[]> DownloadAll(IReadOnlyList<String> urls, int maxConcurrent = 3, CancellationToken cancel = default)
        {
            var res = new String[urls.Count];
            using var sem = new SemaphoreSlim(Math.Max(1, maxConcurrent));
            var tasks = new Task[urls.Count];
            for (int i = 0; i < tasks.Length; ++i)
            {
                var index = i;
                tasks[i] = Task.Run(async () =>
                {
                    await sem.WaitAsync(cancel).ConfigureAwait(false);
                    try
                    {
                        //  Retry twice (a site may refuse a burst of requests)
                        for (int attempt = 0; attempt < 3; ++attempt)
                        {
                            try
                            {
                                res[index] = await Download(urls[index], cancel).ConfigureAwait(false);
                                break;
                            }
                            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch
                            {
                                res[index] = null;
                                if (attempt < 2)
                                    await Task.Delay(3000 * (attempt + 1), cancel).ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        sem.Release();
                    }
                }, cancel);
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
            return res;
        }

        #region Tables

        /// <summary>
        /// A table found in a document
        /// </summary>
        public sealed class Table
        {
            /// <summary>
            /// The (stripped) header cells
            /// </summary>
            public String[] Header;

            /// <summary>
            /// The (stripped) cells of every row
            /// </summary>
            public List<String[]> Rows = new();

            /// <summary>
            /// The character position of the table in the document
            /// </summary>
            public int Position;

            /// <summary>
            /// Get the index of the first header cell that contains a text (case insensitive)
            /// </summary>
            /// <param name="text">The text</param>
            /// <returns>The column index, -1 if not found</returns>
            public int Column(String text)
            {
                for (int i = 0; i < Header.Length; ++i)
                    if (Header[i].Contains(text, StringComparison.OrdinalIgnoreCase))
                        return i;
                return -1;
            }

            /// <summary>
            /// Get a cell, null if the row doesn't have that column
            /// </summary>
            /// <param name="row">The row</param>
            /// <param name="column">The column index (may be negative)</param>
            /// <returns>The cell text or null</returns>
            public static String Cell(String[] row, int column) => (column >= 0) && (column < row.Length) ? row[column] : null;
        }

        static readonly Regex MdTableRowRegex = new Regex(@"^\s*\|.*\|\s*$", RegexOptions.CultureInvariant);
        static readonly Regex MdTableSepRegex = new Regex(@"^\s*\|(\s*:?-{3,}:?\s*\|)+\s*$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Find all markdown (pipe) tables in a text
        /// </summary>
        /// <param name="text">The markdown text</param>
        /// <returns>The tables, in document order</returns>
        public static List<Table> ParseMarkdownTables(String text)
        {
            var res = new List<Table>();
            if (String.IsNullOrEmpty(text))
                return res;
            var lines = text.Split('\n');
            int pos = 0;
            var starts = new int[lines.Length];
            for (int i = 0; i < lines.Length; ++i)
            {
                starts[i] = pos;
                pos += lines[i].Length + 1;
            }
            for (int i = 0; i + 1 < lines.Length; ++i)
            {
                if (!MdTableRowRegex.IsMatch(lines[i]))
                    continue;
                if (!MdTableSepRegex.IsMatch(lines[i + 1]))
                    continue;
                var t = new Table
                {
                    Header = SplitRow(lines[i]),
                    Position = starts[i],
                };
                int j = i + 2;
                for (; j < lines.Length; ++j)
                {
                    if (!MdTableRowRegex.IsMatch(lines[j]))
                        break;
                    t.Rows.Add(SplitRow(lines[j]));
                }
                res.Add(t);
                i = j - 1;
            }
            return res;
        }

        static String[] SplitRow(String line)
        {
            line = line.Trim();
            if (line.StartsWith('|'))
                line = line.Substring(1);
            if (line.EndsWith('|'))
                line = line.Substring(0, line.Length - 1);
            //  Split on | that isn't escaped
            var cells = new List<String>();
            var sb = new StringBuilder();
            for (int i = 0; i < line.Length; ++i)
            {
                var c = line[i];
                if ((c == '\\') && (i + 1 < line.Length) && (line[i + 1] == '|'))
                {
                    sb.Append('|');
                    ++i;
                    continue;
                }
                if (c == '|')
                {
                    cells.Add(Strip(sb.ToString()));
                    sb.Clear();
                    continue;
                }
                sb.Append(c);
            }
            cells.Add(Strip(sb.ToString()));
            return cells.ToArray();
        }

        static readonly Regex HtmlRowRegex = new Regex(@"<tr\b[^>]*>(.*?)</tr>", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        static readonly Regex HtmlCellRegex = new Regex(@"<t[dh]\b[^>]*>(.*?)</t[dh]>", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        static readonly Regex HtmlTableRegex = new Regex(@"<table\b[^>]*>(.*?)</table>", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.IgnoreCase);

        /// <summary>
        /// Find all html tables in a text (the first row is used as the header). Line breaks inside cells are kept (as \n).
        /// </summary>
        /// <param name="text">The text (markdown with embedded html or html)</param>
        /// <returns>The tables, in document order</returns>
        public static List<Table> ParseHtmlTables(String text)
        {
            var res = new List<Table>();
            if (String.IsNullOrEmpty(text))
                return res;
            foreach (Match tm in HtmlTableRegex.Matches(text))
            {
                Table t = null;
                foreach (Match rm in HtmlRowRegex.Matches(tm.Groups[1].Value))
                {
                    var cells = new List<String>();
                    foreach (Match cm in HtmlCellRegex.Matches(rm.Groups[1].Value))
                        cells.Add(StripKeepLines(cm.Groups[1].Value));
                    if (t == null)
                    {
                        t = new Table
                        {
                            Header = cells.ToArray(),
                            Position = tm.Index,
                        };
                        continue;
                    }
                    t.Rows.Add(cells.ToArray());
                }
                if (t != null)
                    res.Add(t);
            }
            return res;
        }

        #endregion//Tables

        #region Text

        static readonly Regex LinkRegex = new Regex(@"!?\[([^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant);
        static readonly Regex SupRegex = new Regex(@"<sup>.*?</sup>", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        static readonly Regex TagRegex = new Regex(@"<[^>]+>", RegexOptions.CultureInvariant);
        static readonly Regex SpaceRegex = new Regex(@"[ \t\u00a0]+", RegexOptions.CultureInvariant);

        /// <summary>
        /// Remove markdown and html formatting from a text (links are replaced by their text, footnotes, tags, bold and code marks are removed) and collapse white space
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>The plain text on one line</returns>
        public static String Strip(String text)
        {
            var s = StripKeepLines(text);
            return SpaceRegex.Replace(s.Replace('\n', ' '), " ").Trim();
        }

        /// <summary>
        /// Remove markdown and html formatting from a text, keeping line breaks (trimmed lines, empty lines removed)
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>The plain text</returns>
        public static String StripKeepLines(String text)
        {
            if (String.IsNullOrEmpty(text))
                return "";
            var s = SupRegex.Replace(text, "");
            s = LinkRegex.Replace(s, "$1");
            s = s.Replace("<br>", "\n").Replace("<br/>", "\n").Replace("<br />", "\n");
            s = TagRegex.Replace(s, "");
            s = s.Replace("**", "").Replace("`", "").Replace("\\_", "_").Replace("\\*", "*").Replace("&nbsp;", " ").Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">").Replace("\r", "");
            var sb = new StringBuilder();
            foreach (var l in s.Split('\n'))
            {
                var t = SpaceRegex.Replace(l, " ").Trim();
                if (t.Length <= 0)
                    continue;
                if (sb.Length > 0)
                    sb.Append('\n');
                sb.Append(t);
            }
            return sb.ToString();
        }

        static readonly Regex PriceRegex = new Regex(@"\$\s*([0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)?)", RegexOptions.CultureInvariant);

        /// <summary>
        /// Parse the first price in a text, ex: "$1.25 / MTok" gives 1.25
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>The price, null if there is no price in the text</returns>
        public static double? ParsePrice(String text)
        {
            if (String.IsNullOrEmpty(text))
                return null;
            var m = PriceRegex.Match(text);
            if (!m.Success)
                return null;
            return ParseNumber(m.Groups[1].Value);
        }

        /// <summary>
        /// Parse a number with optional thousand separators (invariant culture)
        /// </summary>
        /// <param name="text">The text, ex: "1,048,576" or "0.075"</param>
        /// <returns>The number, null if it isn't a number</returns>
        public static double? ParseNumber(String text)
        {
            if (String.IsNullOrWhiteSpace(text))
                return null;
            if (!Decimal.TryParse(text.Replace(",", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                return null;
            return (double)d;
        }

        static readonly Regex TokensRegex = new Regex(@"([0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)?)\s*([KkMm])?\b", RegexOptions.CultureInvariant);

        /// <summary>
        /// Parse the first token count in a text, ex: "1M tokens" gives 1000000, "128K" gives 128000, "1,048,576" gives 1048576
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>The number of tokens, null if there is no number in the text</returns>
        public static long? ParseTokens(String text)
        {
            if (String.IsNullOrEmpty(text))
                return null;
            var m = TokensRegex.Match(text);
            if (!m.Success)
                return null;
            var n = ParseNumber(m.Groups[1].Value);
            if (!n.HasValue)
                return null;
            var v = n.Value;
            switch (m.Groups[2].Value)
            {
                case "K":
                case "k":
                    v *= 1000;
                    break;
                case "M":
                case "m":
                    v *= 1000000;
                    break;
            }
            return (long)Math.Round(v);
        }

        static readonly String[] DateFormats = ["MMMM d, yyyy", "MMM d, yyyy", "MMMM dd, yyyy", "MMM dd, yyyy", "yyyy-MM-dd", "MMMM d yyyy"];

        static readonly Regex DateRegex = new Regex(@"(January|February|March|April|May|June|July|August|September|October|November|December|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)\.?\s+[0-9]{1,2},?\s+[0-9]{4}|[0-9]{4}-[0-9]{2}-[0-9]{2}", RegexOptions.CultureInvariant);

        /// <summary>
        /// Parse the first date in a text, ex: "through December 31, 2026" gives 2026-12-31
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>The date, null if there is no date in the text</returns>
        public static DateTime? ParseDate(String text)
        {
            if (String.IsNullOrEmpty(text))
                return null;
            var m = DateRegex.Match(text);
            if (!m.Success)
                return null;
            var s = m.Value.Replace(".", "").Replace("Sept ", "Sep ");
            if (!s.Contains(','))
            {
                var i = s.LastIndexOf(' ');
                if (i > 0)
                    s = s.Substring(0, i) + "," + s.Substring(i);
            }
            if (DateTime.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d))
                return d;
            return null;
        }

        /// <summary>
        /// Check if a line that may have a validity period ("through December 31, 2026", "starting January 1, 2027", "until ...", "from ...") is valid at a time
        /// </summary>
        /// <param name="line">The text line</param>
        /// <param name="now">The time to check (UTC)</param>
        /// <returns>True if the line is valid at that time (or has no validity period)</returns>
        public static bool IsValidAt(String line, DateTime now)
        {
            var d = ParseDate(line);
            if (!d.HasValue)
                return true;
            var day = now.Date;
            if (Regex.IsMatch(line, @"\b(through|until|till|ends?|before)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return day <= d.Value;
            if (Regex.IsMatch(line, @"\b(starting|from|after|begins?|effective|as of)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return day >= d.Value;
            return true;
        }

        /// <summary>
        /// Get the lines of a text that are valid at a time (see <see cref="IsValidAt"/>)
        /// </summary>
        /// <param name="text">The text (lines separated by \n)</param>
        /// <param name="now">The time to check (UTC)</param>
        /// <returns>The valid lines</returns>
        public static List<String> ValidLines(String text, DateTime now)
        {
            var res = new List<String>();
            if (String.IsNullOrEmpty(text))
                return res;
            foreach (var l in text.Split('\n'))
            {
                var t = l.Trim();
                if ((t.Length > 0) && IsValidAt(t, now))
                    res.Add(t);
            }
            return res;
        }

        /// <summary>
        /// Get the input modality tags from a text such as "Text, Image, Audio, Video, Documents (PDF)" or "Text and images"
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="assertMissing">True to add '-' prefixed tags for the modalities that aren't mentioned (text, image, audio, video, but not pdf)</param>
        /// <returns>The tags</returns>
        public static List<String> ParseInputModalities(String text, bool assertMissing)
        {
            var res = new List<String>();
            if (text == null)
                return res;
            void Check(String tag, String pattern, bool negate)
            {
                if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    res.Add(tag);
                else if (negate)
                    res.Add("-" + tag);
            }
            Check(AiModelFeatures.Text, @"\btexts?\b", assertMissing);
            Check(AiModelFeatures.Image, @"\bimages?\b|\bvision\b", assertMissing);
            Check(AiModelFeatures.Audio, @"\baudio\b|\bspeech\b", assertMissing);
            Check(AiModelFeatures.Video, @"\bvideos?\b", assertMissing);
            Check(AiModelFeatures.Pdf, @"\bpdfs?\b", false);
            return res;
        }

        /// <summary>
        /// Get the output modality tags from a text such as "Text, Audio" or "Images"
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="assertMissing">True to add '-' prefixed tags for the modalities that aren't mentioned</param>
        /// <returns>The tags</returns>
        public static List<String> ParseOutputModalities(String text, bool assertMissing)
        {
            var res = new List<String>();
            if (text == null)
                return res;
            void Check(String tag, String pattern)
            {
                if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    res.Add(tag);
                else if (assertMissing)
                    res.Add("-" + tag);
            }
            Check(AiModelFeatures.TextOut, @"\btexts?\b");
            Check(AiModelFeatures.ImageOut, @"\bimages?\b");
            Check(AiModelFeatures.AudioOut, @"\baudio\b|\bspeech\b|\bmusic\b");
            Check(AiModelFeatures.VideoOut, @"\bvideos?\b");
            Check(AiModelFeatures.Embedding, @"\bembeddings?\b|\bvectors?\b");
            return res;
        }

        /// <summary>
        /// The known reasoning effort names, from the least to the most effort
        /// </summary>
        public static readonly IReadOnlyList<String> ReasoningEffortNames = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

        /// <summary>
        /// Get the reasoning effort names mentioned in a text, ex: "`reasoning.effort` supports `none`, `low`, `medium` (default), `high`" gives "none,low,medium,high"
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>The comma separated efforts (in the order of <see cref="ReasoningEffortNames"/>), null if none are mentioned</returns>
        public static String ParseReasoningEfforts(String text)
        {
            if (String.IsNullOrEmpty(text))
                return null;
            var l = new List<String>();
            foreach (var e in ReasoningEffortNames)
                if (Regex.IsMatch(text, @"(?<![\w-])" + e + @"(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    l.Add(e);
            return l.Count > 0 ? String.Join(',', l) : null;
        }

        /// <summary>
        /// Create a comma separated effort string from names (unknown names are ignored, the order of <see cref="ReasoningEffortNames"/> is used)
        /// </summary>
        /// <param name="efforts">The effort names</param>
        /// <returns>The comma separated efforts, null if there are none</returns>
        public static String JoinReasoningEfforts(IEnumerable<String> efforts)
        {
            if (efforts == null)
                return null;
            var set = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in efforts)
                if (!String.IsNullOrWhiteSpace(e))
                    set.Add(e.Trim());
            var l = new List<String>();
            foreach (var e in ReasoningEffortNames)
                if (set.Contains(e))
                    l.Add(e);
            return l.Count > 0 ? String.Join(',', l) : null;
        }

        #endregion//Text
    }
}
