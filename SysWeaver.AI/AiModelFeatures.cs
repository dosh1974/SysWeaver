using System;
using System.Collections.Generic;
using System.Text;

namespace SysWeaver.AI
{
    /// <summary>
    /// The feature tags of <see cref="AiModelInfo.Features"/> (a comma separated string) and functions to work with them.
    /// Input tags (text, image, audio, video, pdf) means that the model can understand that kind of input.
    /// </summary>
    public static class AiModelFeatures
    {
        #region Input (understanding)

        /// <summary>
        /// The model accepts text input
        /// </summary>
        public const String Text = "text";

        /// <summary>
        /// The model understands images
        /// </summary>
        public const String Image = "image";

        /// <summary>
        /// The model understands audio
        /// </summary>
        public const String Audio = "audio";

        /// <summary>
        /// The model understands video
        /// </summary>
        public const String Video = "video";

        /// <summary>
        /// The model understands PDF documents
        /// </summary>
        public const String Pdf = "pdf";

        #endregion//Input

        #region Output

        /// <summary>
        /// The model outputs text
        /// </summary>
        public const String TextOut = "text-out";

        /// <summary>
        /// The model generates images
        /// </summary>
        public const String ImageOut = "image-out";

        /// <summary>
        /// The model generates audio (speech, sounds or music)
        /// </summary>
        public const String AudioOut = "audio-out";

        /// <summary>
        /// The model generates video
        /// </summary>
        public const String VideoOut = "video-out";

        /// <summary>
        /// The model outputs embeddings (vectors)
        /// </summary>
        public const String Embedding = "embedding";

        #endregion//Output

        #region Capabilities

        /// <summary>
        /// The model can reason (think) before answering
        /// </summary>
        public const String Reasoning = "reasoning";

        /// <summary>
        /// The model supports function (tool) calling
        /// </summary>
        public const String Tools = "tools";

        /// <summary>
        /// The model supports structured output (json schema)
        /// </summary>
        public const String Structured = "structured";

        /// <summary>
        /// The model supports prompt caching
        /// </summary>
        public const String Caching = "caching";

        /// <summary>
        /// The model supports a (provider hosted) web search tool
        /// </summary>
        public const String WebSearch = "web-search";

        /// <summary>
        /// The model supports a (provider hosted) code execution tool
        /// </summary>
        public const String CodeExecution = "code-execution";

        /// <summary>
        /// The model supports computer use
        /// </summary>
        public const String ComputerUse = "computer-use";

        /// <summary>
        /// The model is a realtime (live, streaming audio / video) model
        /// </summary>
        public const String Realtime = "realtime";

        /// <summary>
        /// The model supports batch processing (at a lower cost)
        /// </summary>
        public const String Batch = "batch";

        /// <summary>
        /// The model can be fine-tuned
        /// </summary>
        public const String FineTuning = "fine-tuning";

        /// <summary>
        /// The model is deprecated (or retired) by the provider
        /// </summary>
        public const String Deprecated = "deprecated";

        /// <summary>
        /// Check if a model is deprecated (or retired) by its provider. Such a model still works when it's asked for by id, but is only
        /// listed by the "LLM models" and "Model catalog" pages of <see cref="AiModelsService"/>.
        /// </summary>
        /// <param name="features">The comma separated features of the model (null for none)</param>
        /// <returns>True if it's deprecated</returns>
        public static bool IsDeprecated(String features) => Has(features, Deprecated);

        #endregion//Capabilities

        /// <summary>
        /// All known tags in the order they are written
        /// </summary>
        public static readonly IReadOnlyList<String> All =
        [
            Text, Image, Audio, Video, Pdf,
            TextOut, ImageOut, AudioOut, VideoOut, Embedding,
            Reasoning, Tools, Structured, Caching, WebSearch, CodeExecution, ComputerUse, Realtime, Batch, FineTuning,
            Deprecated,
        ];

        static readonly IReadOnlyDictionary<String, int> Order = CreateOrder();

        static IReadOnlyDictionary<String, int> CreateOrder()
        {
            var d = new Dictionary<String, int>(StringComparer.Ordinal);
            var a = All;
            var c = a.Count;
            for (int i = 0; i < c; ++i)
                d[a[i]] = i;
            return d;
        }

        /// <summary>
        /// Split a feature string into tags (trimmed, lower case, empty tags are removed)
        /// </summary>
        /// <param name="features">Comma separated tags</param>
        /// <returns>The tags (with any '-' prefix kept)</returns>
        public static IEnumerable<String> Split(String features)
        {
            if (String.IsNullOrWhiteSpace(features))
                yield break;
            foreach (var x in features.Split(','))
            {
                var t = x.Trim().ToLowerInvariant();
                if (t.Length > 0)
                    yield return t;
            }
        }

        /// <summary>
        /// Check if a feature string have a tag
        /// </summary>
        /// <param name="features">Comma separated tags</param>
        /// <param name="feature">The tag to look for</param>
        /// <returns>True if the tag is present (a '-' prefixed tag doesn't count)</returns>
        public static bool Has(String features, String feature)
        {
            if (String.IsNullOrEmpty(features) || String.IsNullOrEmpty(feature))
                return false;
            foreach (var x in Split(features))
                if (String.Equals(x, feature, StringComparison.Ordinal))
                    return true;
            return false;
        }

        /// <summary>
        /// Create a feature string from tags, the known tags are written in the order of <see cref="All"/> followed by any unknown tags in ordinal order
        /// </summary>
        /// <param name="tags">The tags (a tag may be prefixed with '-', duplicates are removed)</param>
        /// <returns>The comma separated tags, null if there are no tags</returns>
        public static String Join(IEnumerable<String> tags)
        {
            if (tags == null)
                return null;
            var l = new List<String>();
            var seen = new HashSet<String>(StringComparer.Ordinal);
            foreach (var x in tags)
            {
                var t = x?.Trim().ToLowerInvariant();
                if (String.IsNullOrEmpty(t))
                    continue;
                if (seen.Add(t))
                    l.Add(t);
            }
            if (l.Count <= 0)
                return null;
            l.Sort(Compare);
            return String.Join(',', l);
        }

        /// <summary>
        /// Normalize a feature string (lower case, no duplicates, sorted, see <see cref="Join"/>)
        /// </summary>
        /// <param name="features">Comma separated tags</param>
        /// <returns>The normalized string, null if there are no tags</returns>
        public static String Normalize(String features) => Join(Split(features));

        static int Compare(String a, String b)
        {
            var an = a[0] == '-';
            var bn = b[0] == '-';
            var at = an ? a.Substring(1) : a;
            var bt = bn ? b.Substring(1) : b;
            var ak = Order.TryGetValue(at, out var ai);
            var bk = Order.TryGetValue(bt, out var bi);
            int c;
            if (ak && bk)
                c = ai.CompareTo(bi);
            else if (ak != bk)
                c = ak ? -1 : 1;
            else
                c = String.CompareOrdinal(at, bt);
            if (c != 0)
                return c;
            return an.CompareTo(bn);
        }

        /// <summary>
        /// Apply asserted tags to a feature string: a tag is added, a '-' prefixed tag is removed
        /// </summary>
        /// <param name="features">The current comma separated tags (only positive tags)</param>
        /// <param name="assert">The asserted tags (a '-' prefix removes the tag)</param>
        /// <returns>The resulting normalized feature string, null if there are no tags</returns>
        public static String Apply(String features, String assert)
        {
            var set = new HashSet<String>(Split(features), StringComparer.Ordinal);
            foreach (var x in Split(assert))
            {
                if (x[0] == '-')
                    set.Remove(x.Substring(1));
                else
                    set.Add(x);
            }
            return Join(set);
        }

        /// <summary>
        /// Combine asserted tags, the first assertion of a tag (positive or negative) wins
        /// </summary>
        /// <param name="first">The tags with the highest priority</param>
        /// <param name="second">Tags that are only used if the first doesn't assert anything about that tag</param>
        /// <returns>The combined normalized assertions, null if there are none</returns>
        public static String Combine(String first, String second)
        {
            if (String.IsNullOrEmpty(second))
                return Normalize(first);
            if (String.IsNullOrEmpty(first))
                return Normalize(second);
            var d = new Dictionary<String, String>(StringComparer.Ordinal);
            foreach (var x in Split(second))
                d[x[0] == '-' ? x.Substring(1) : x] = x;
            foreach (var x in Split(first))
                d[x[0] == '-' ? x.Substring(1) : x] = x;
            return Join(d.Values);
        }

        /// <summary>
        /// Helper to build asserted tags: adds the tag if the value is true, a '-' prefixed tag if false, nothing if null
        /// </summary>
        /// <param name="to">The list to add to</param>
        /// <param name="tag">The tag</param>
        /// <param name="value">True if the model have the feature, false if it doesn't, null if unknown</param>
        public static void Assert(ICollection<String> to, String tag, bool? value)
        {
            if (!value.HasValue)
                return;
            to.Add(value.Value ? tag : ("-" + tag));
        }

        /// <summary>
        /// Get the tags that differ between two feature strings (for reporting)
        /// </summary>
        /// <param name="from">The old features</param>
        /// <param name="to">The new features</param>
        /// <returns>The changes as "+tag" and "-tag", comma separated, empty if there are no changes</returns>
        public static String Diff(String from, String to)
        {
            var a = new HashSet<String>(Split(from), StringComparer.Ordinal);
            var b = new HashSet<String>(Split(to), StringComparer.Ordinal);
            var sb = new StringBuilder();
            foreach (var x in b)
                if (!a.Contains(x))
                {
                    if (sb.Length > 0)
                        sb.Append(',');
                    sb.Append('+').Append(x);
                }
            foreach (var x in a)
                if (!b.Contains(x))
                {
                    if (sb.Length > 0)
                        sb.Append(',');
                    sb.Append('-').Append(x);
                }
            return sb.ToString();
        }
    }
}
