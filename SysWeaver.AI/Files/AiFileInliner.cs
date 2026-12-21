using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// Puts the files of a file store that a text links to into the text as data urls (src, href, poster attributes and css url()). Made for
    /// a renderer or validator that can't read the store (it runs without the user's http session), and for a page that works without the
    /// chat. The linked css and svg files have their own links inlined too.
    /// </summary>
    public static class AiFileInliner
    {
        /// <summary>
        /// The most bytes that are inlined into one text
        /// </summary>
        public const int DefaultMaxBytes = 32 << 20;

        /// <summary>
        /// An attribute that links a file (the quote, the url)
        /// </summary>
        static readonly Regex AttrRegex = new(@"(?<=\b(?:src|href|poster)\s*=\s*)(?<q>[""'])(?<u>[^""'<>]*)\k<q>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>
        /// A css url() (the quote, the url)
        /// </summary>
        static readonly Regex CssUrlRegex = new(@"url\(\s*(?<q>[""']?)(?<u>[^""')\s]+)\k<q>\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>
        /// Inline the files of a store that a text links to
        /// </summary>
        /// <param name="store">The file store</param>
        /// <param name="text">The text (html, css or svg)</param>
        /// <param name="maxBytes">The most bytes to inline, the links after that are kept</param>
        /// <returns>The text with the store's files as data urls (the same text if it links none), and the number of files inlined</returns>
        public static async Task<(String Text, int Count)> Inline(AiFileStore store, String text, int maxBytes = DefaultMaxBytes)
        {
            if ((store == null) || String.IsNullOrEmpty(text))
                return (text, 0);
            var state = new State { Left = maxBytes };
            var res = await InlineText(store, text, state, 0).ConfigureAwait(false);
            return (res, state.Count);
        }

        sealed class State
        {
            public long Left;
            public int Count;
            public readonly Dictionary<String, String> Done = new(StringComparer.Ordinal);
        }

        static async Task<String> InlineText(AiFileStore store, String text, State state, int depth)
        {
            text = await Replace(store, text, AttrRegex, state, depth).ConfigureAwait(false);
            return await Replace(store, text, CssUrlRegex, state, depth).ConfigureAwait(false);
        }

        static async Task<String> Replace(AiFileStore store, String text, Regex r, State state, int depth)
        {
            var ms = r.Matches(text);
            if (ms.Count <= 0)
                return text;
            var sb = new StringBuilder(text.Length);
            int at = 0;
            foreach (Match m in ms)
            {
                var g = m.Groups["u"];
                var url = System.Net.WebUtility.HtmlDecode(g.Value).Trim();
                var data = await DataUrl(store, url, state, depth).ConfigureAwait(false);
                if (data == null)
                    continue;
                sb.Append(text, at, g.Index - at).Append(data);
                at = g.Index + g.Length;
            }
            if (at == 0)
                return text;
            sb.Append(text, at, text.Length - at);
            return sb.ToString();
        }

        /// <summary>
        /// The data url of a file of the store, null if the url isn't one, it can't be read or there is no room left
        /// </summary>
        static async Task<String> DataUrl(AiFileStore store, String url, State state, int depth)
        {
            if ((url.Length <= 0) || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || url.StartsWith('#'))
                return null;
            var clean = url.Split('#', '?')[0];
            if (state.Done.TryGetValue(clean, out var have))
                return have;
            if (!store.IsStoreUrl(clean))
                return null;
            var f = await store.TryRead(clean).ConfigureAwait(false);
            if (f?.Data == null)
                return null;
            var mime = (f.Mime ?? "application/octet-stream").Split(';')[0].Trim();
            var bytes = f.Data;
            //  (a linked style sheet or svg image can link files too)
            if ((depth < 2) && (mime is "text/css" or "image/svg+xml"))
            {
                var t = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
                var n = await InlineText(store, t, state, depth + 1).ConfigureAwait(false);
                if (!ReferenceEquals(n, t))
                    bytes = Encoding.UTF8.GetBytes(n);
            }
            var size = (bytes.Length + 2) / 3 * 4 + mime.Length + 16;
            if (size > state.Left)
                return null;
            state.Left -= size;
            ++state.Count;
            var res = String.Concat("data:", mime, ";base64,", Convert.ToBase64String(bytes));
            state.Done[clean] = res;
            return res;
        }
    }
}
