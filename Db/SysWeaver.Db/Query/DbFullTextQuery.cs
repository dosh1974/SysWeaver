using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SysWeaver.Db
{
    /// <summary>
    /// The portable query grammar of Sql.Match / Sql.MatchRank, parsed once for every provider: words (all required), "a phrase", -excluded,
    /// prefix* (a leading + is allowed and means nothing). The dialects render the terms in the server's own syntax
    /// (DbDialect.FullTextRewrite); the text of a user is always data there, never syntax.
    /// </summary>
    internal static class DbFullTextQuery
    {
        /// <summary>
        /// One term: the text (one or several words, at least one letter or digit, no quotes / asterisks), as a prefix, excluded
        /// </summary>
        public readonly record struct Term(String Text, bool Prefix, bool Exclude);

        /// <summary>
        /// The terms in order. Empty = nothing can match: no text, or no required term (only exclusions match nothing on every server)
        /// </summary>
        public static List<Term> Parse(String query)
        {
            var l = new List<Term>();
            var required = false;
            var n = query?.Length ?? 0;
            for (var i = 0; i < n;)
            {
                if (Char.IsWhiteSpace(query[i]))
                {
                    ++i;
                    continue;
                }
                var exclude = query[i] == '-';
                if (exclude || query[i] == '+')
                    ++i;
                if (i >= n)
                    break;
                String text;
                var prefix = false;
                if (query[i] == '"')
                {
                    var end = query.IndexOf('"', i + 1);
                    if (end < 0)
                        end = n;
                    text = query.Substring(i + 1, end - i - 1);
                    i = end + 1;
                }
                else
                {
                    var start = i;
                    while (i < n && !Char.IsWhiteSpace(query[i]) && query[i] != '"')
                        ++i;
                    text = query.Substring(start, i - start);
                    prefix = text.EndsWith('*');
                }
                text = Clean(text);
                if (text == null)
                    continue;
                l.Add(new Term(text, prefix, exclude));
                required |= !exclude;
            }
            if (!required)
                l.Clear();
            return l;
        }

        /// <summary>
        /// Without quotes, asterisks, control characters and lone surrogates (spaces instead), null when it has no letter or digit
        /// </summary>
        public static String Clean(String text)
        {
            var any = false;
            var sb = new StringBuilder(text.Length);
            for (var i = 0; i < text.Length; ++i)
            {
                var c = text[i];
                if (Char.IsSurrogate(c))
                {
                    if (Char.IsHighSurrogate(c) && i + 1 < text.Length && Char.IsLowSurrogate(text[i + 1]))
                    {
                        sb.Append(c).Append(text[++i]);
                        any = true;
                    }
                    else
                        sb.Append(' ');
                    continue;
                }
                any |= Char.IsLetterOrDigit(c);
                sb.Append(c == '"' || c == '*' || Char.IsControl(c) ? ' ' : c);
            }
            return any ? sb.ToString().Trim() : null;
        }

        /// <summary>
        /// The words of a text: runs of letters, digits, marks, underscores and inner apostrophes (how MySql splits a text)
        /// </summary>
        public static List<String> Words(String text)
        {
            var l = new List<String>();
            var start = -1;
            for (var i = 0; i <= text.Length; ++i)
            {
                var w = i < text.Length && IsWord(text, i);
                if (w && start < 0)
                    start = i;
                else if (!w && start >= 0)
                {
                    var s = text.Substring(start, i - start).Trim('\'');
                    if (s.Length > 0)
                        l.Add(s);
                    start = -1;
                }
            }
            return l;
        }

        static bool IsWord(String text, int i)
        {
            var c = text[i];
            if (Char.IsLetterOrDigit(c) || Char.IsSurrogate(c) || c == '_' || c == '\'')
                return true;
            return CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
        }

        /// <summary>
        /// The full text index of exactly these columns (any order), null = none
        /// </summary>
        public static DbIndexDef FindIndex(DbTableDef table, IReadOnlyList<String> columns)
        {
            foreach (var ix in table.Indices)
            {
                if (!ix.FullText || ix.Columns.Count != columns.Count)
                    continue;
                var all = true;
                foreach (var c in ix.Columns)
                {
                    var found = false;
                    foreach (var x in columns)
                        found |= String.Equals(c.Column, x, StringComparison.OrdinalIgnoreCase);
                    all &= found;
                }
                if (all)
                    return ix;
            }
            return null;
        }
    }
}
