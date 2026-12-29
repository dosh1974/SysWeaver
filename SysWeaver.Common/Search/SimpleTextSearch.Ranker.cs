
using System;
using System.Linq;
using System.Buffers;
using System.Runtime.CompilerServices;

namespace SysWeaver.Search
{

    public sealed partial class SimpleTextSearch
    {
        /// <summary>
        /// Texts up to this length are lower cased on the stack, longer ones in a pooled buffer
        /// </summary>
        const int StackChars = 256;

        /// <summary>
        /// Add the score of one text: every search word that is found in the (lower cased) text scores.
        /// A match scores higher if it's early in the text, starts or ends at a word boundary and comes after the previous match.
        /// </summary>
        /// <param name="score">The score to add to</param>
        /// <param name="search">The lower case search words</param>
        /// <param name="tt">The text (not empty)</param>
        /// <param name="textWeight">The weight of the text</param>
        /// <param name="found">Optional, one flag per search word: set when the word is found in the text</param>
        [SkipLocalsInit]
        static void RankText(ref double score, String[] search, String tt, double textWeight, Span<bool> found)
        {
            var sl = search.Length;
            if (sl <= 0)
                return;
            //  The lower case text: the text itself, or a copy on the stack (no new string per ranked text)
            var ttl = tt.Length;
            Char[] rented = null;
            Span<Char> buffer = ttl <= StackChars ? stackalloc Char[StackChars] : (rented = ArrayPool<Char>.Shared.Rent(ttl));
            var text = StringExt.FastToLowerChars(tt, buffer);
            int prev = 0;
            for (int s = 0; s < sl; ++s)
            {
                var st = search[s].AsSpan();
                var pos = text.IndexOf(st);
                if (pos < 0)
                    continue;
                double ws = 1.0;
                if ((pos == 0) || (!Char.IsLetterOrDigit(text[pos - 1])))
                    ws += 1.0;
                var lp = pos + st.Length;
                if ((lp >= ttl) || (!Char.IsLetterOrDigit(text[lp])))
                    ws += 0.5;
                double posScore = 1.5 / (1.0 + pos);
                var dp = pos - prev;
                double prevScore = dp < 0 ? 0.01 : (1.0 / (1.0 + dp));
                prev = lp + 1;
                score += (posScore + prevScore) * textWeight * ws;
                if (!found.IsEmpty)
                    found[s] = true;
            }
            if (rented != null)
                ArrayPool<Char>.Shared.Return(rented);
        }

        /// <summary>
        /// The lower case words and numbers of a search text
        /// </summary>
        /// <summary>
        /// True if the lower case version of a text (may be null) contains a (lower case) word
        /// </summary>
        [SkipLocalsInit]
        static bool LowerContains(String text, String word)
        {
            var l = text?.Length ?? 0;
            if (l < word.Length)
                return false;
            Char[] rented = null;
            Span<Char> buffer = l <= StackChars ? stackalloc Char[StackChars] : (rented = ArrayPool<Char>.Shared.Rent(l));
            var found = StringExt.FastToLowerChars(text, buffer).IndexOf(word) >= 0;
            if (rented != null)
                ArrayPool<Char>.Shared.Return(rented);
            return found;
        }

        static String[] GetSearchWords(String text)
        {
            var searchWords = text.ExtractWordsAndNumbers().ToArray();
            var sl = searchWords.Length;
            for (int i = 0; i < sl; ++i)
                searchWords[i] = searchWords[i].FastToLower();
            return searchWords;
        }

        /// <summary>
        /// Ranks texts by finding the (lower case) words and numbers of the search text in them.
        /// A match scores higher if it's early in the text, starts or ends at a word boundary and comes after the previous match.
        /// Each subsequent (non empty) text has 0.95 times the weight of the previous text, unless explicit weights are passed to <see cref="Rank(double[], string[])"/>.
        /// </summary>
        struct Ranker : ITextRanker
        {
            public Ranker(String text)
            {
                W = GetSearchWords(text);
            }

            /// <summary>
            /// A ranker of lower case search words
            /// </summary>
            public Ranker(String[] words)
            {
                W = words;
            }

            public double Rank(params String[] texts)
            {
                double textWeight = 1.0;
                var tl = texts.Length;
                double score = 0;
                var search = W;
                for (int t = 0; t < tl; ++t)
                {
                    var tt = texts[t];
                    if (String.IsNullOrEmpty(tt))
                        continue;
                    RankText(ref score, search, tt, textWeight, default);
                    textWeight *= 0.95;
                }
                return score;
            }

            /// <summary>
            /// Rank with an explicit weight per text (no decay by position), texts with a weight of zero or less and null or empty texts are ignored.
            /// </summary>
            public double Rank(double[] weights, params String[] texts)
            {
                var tl = texts.Length;
                double score = 0;
                var search = W;
                for (int t = 0; t < tl; ++t)
                {
                    var w = weights[t];
                    if (w <= 0)
                        continue;
                    var tt = texts[t];
                    if (String.IsNullOrEmpty(tt))
                        continue;
                    RankText(ref score, search, tt, w, default);
                }
                return score;
            }

            public readonly String[] W;

        }

        /// <summary>
        /// Ranks texts like a <see cref="Ranker"/> of the search text, but the rank is zero unless every (distinct) word and number of the search text is found
        /// (in any of the texts). The texts are lower cased and scanned once, the result is the same as ranking with a ranker of the whole search text
        /// and then testing a ranker of each word.
        /// </summary>
        sealed class AllWordsRanker : ITextRanker
        {
            public AllWordsRanker(String text)
            {
                var w = GetSearchWords(text);
                W = w;
                //  Every distinct word must be found by a ranker of that word (only tested when there is more than one)
                var words = w.Distinct(StringComparer.Ordinal).ToArray();
                var wl = words.Length;
                if (wl <= 1)
                    return;
                var need = new int[wl];
                String[][] other = null;
                int no = 0;
                for (int i = 0; i < wl; ++i)
                {
                    var word = words[i];
                    var ww = GetSearchWords(word);
                    if ((ww.Length == 1) && String.Equals(ww[0], word, StringComparison.Ordinal))
                    {
                        //  A ranker of the word finds it exactly when this ranker does (the usual case)
                        need[i - no] = Array.IndexOf(w, word);
                        continue;
                    }
                    //  The word isn't one word on its own (after lower casing), tested as a ranker of its own would
                    other ??= new String[wl][];
                    other[no] = ww;
                    ++no;
                }
                Need = no == 0 ? need : need.AsSpan(0, wl - no).ToArray();
                Other = no == 0 ? null : other.AsSpan(0, no).ToArray();
            }

            /// <summary>
            /// A word that must be found and wasn't found the last time, null if everything was found: tested before anything is ranked,
            /// as texts without the word often follow each other (any of the words gives the same result).
            /// </summary>
            String First;

            bool HaveFirst(double[] weights, String[] texts)
            {
                var first = First;
                if (first == null)
                    return true;
                for (int t = 0; t < texts.Length; ++t)
                    if (((weights == null) || (weights[t] > 0)) && LowerContains(texts[t], first))
                        return true;
                return false;
            }

            /// <summary>
            /// The lower case search words
            /// </summary>
            readonly String[] W;

            /// <summary>
            /// The index (in <see cref="W"/>) of every word that must be found, null if the search text has less than two distinct words
            /// </summary>
            readonly int[] Need;

            /// <summary>
            /// The search words of the words that aren't a single word on their own (one of each must be found), null if none (the usual case)
            /// </summary>
            readonly String[][] Other;

            /// <summary>
            /// The most search words with the found flags on the stack
            /// </summary>
            const int StackWords = 64;

            [SkipLocalsInit]
            public double Rank(params String[] texts)
            {
                var search = W;
                if (Need == null)
                    return new Ranker(search).Rank(texts);
                if (!HaveFirst(null, texts))
                    return 0;
                var sl = search.Length;
                Span<bool> found = sl <= StackWords ? stackalloc bool[StackWords] : new bool[sl];
                found = found.Slice(0, sl);
                found.Clear();
                double textWeight = 1.0;
                var tl = texts.Length;
                double score = 0;
                for (int t = 0; t < tl; ++t)
                {
                    var tt = texts[t];
                    if (String.IsNullOrEmpty(tt))
                        continue;
                    RankText(ref score, search, tt, textWeight, found);
                    textWeight *= 0.95;
                }
                if (FoundAll(found, null, texts) && (score > 0.0))
                    return score;
                return 0;
            }

            [SkipLocalsInit]
            public double Rank(double[] weights, params String[] texts)
            {
                var search = W;
                if (Need == null)
                    return new Ranker(search).Rank(weights, texts);
                if (!HaveFirst(weights, texts))
                    return 0;
                var sl = search.Length;
                Span<bool> found = sl <= StackWords ? stackalloc bool[StackWords] : new bool[sl];
                found = found.Slice(0, sl);
                found.Clear();
                var tl = texts.Length;
                double score = 0;
                for (int t = 0; t < tl; ++t)
                {
                    var w = weights[t];
                    if (w <= 0)
                        continue;
                    var tt = texts[t];
                    if (String.IsNullOrEmpty(tt))
                        continue;
                    RankText(ref score, search, tt, w, found);
                }
                if (FoundAll(found, weights, texts) && (score > 0.0))
                    return score;
                return 0;
            }

            /// <summary>
            /// True if every word that must be found was found
            /// </summary>
            bool FoundAll(ReadOnlySpan<bool> found, double[] weights, String[] texts)
            {
                foreach (var i in Need)
                    if (!found[i])
                    {
                        First = W[i];
                        return false;
                    }
                First = null;
                var other = Other;
                if (other == null)
                    return true;
                foreach (var words in other)
                {
                    var r = new Ranker(words);
                    if (!((weights == null ? r.Rank(texts) : r.Rank(weights, texts)) > 0.0))
                        return false;
                }
                return true;
            }
        }

    }

}
