using System;
using System.Collections.Generic;
using System.Text;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// Full text queries on MySql: the portable grammar as a boolean mode expression
    /// </summary>
    public sealed partial class MySqlDialect
    {
        Func<String, String> Rewrite;
        Func<String, String> RewriteAll;

        /// <summary>
        /// A boolean mode text; an index with its own parser (ngram) has other words: none are left out
        /// </summary>
        internal override Func<String, String> FullTextRewrite(DbIndexDef index)
        {
            if (index?.Parser != null)
                return RewriteAll ??= q => BooleanMode(q, 0, false);
            var min = Caps.FullTextMinWord;
            return Rewrite ??= q => BooleanMode(q, min, true);
        }

        /// <summary>
        /// The default stop words of InnoDB (information_schema.INNODB_FT_DEFAULT_STOPWORD): not in any index
        /// </summary>
        static readonly HashSet<String> StopWords = new HashSet<String>(StringComparer.OrdinalIgnoreCase)
        {
            "a", "about", "an", "are", "as", "at", "be", "by", "com", "de", "en", "for", "from", "how", "i", "in", "is", "it", "la", "of", "on", "or",
            "that", "the", "this", "to", "was", "what", "when", "where", "who", "will", "with", "und", "www",
        };

        /// <summary>
        /// quick "brown fox" -dog jum* e-mail -> +quick +"brown fox" -dog +jum* +"e mail". A required word that isn't in the index (a stop word, a
        /// short word) would make the whole query match nothing: such words are left out. '' matches nothing.
        /// </summary>
        internal static String BooleanMode(String query, int minWord, bool stopWords)
        {
            bool Indexed(String w) => new System.Globalization.StringInfo(w).LengthInTextElements >= minWord && !(stopWords && StopWords.Contains(w));
            var sb = new StringBuilder();
            var required = false;
            foreach (var t in DbFullTextQuery.Parse(query))
            {
                var words = DbFullTextQuery.Words(t.Text);
                if (words.Count == 0)
                    continue;
                var op = t.Exclude ? '-' : '+';
                if (t.Prefix && !t.Exclude)
                {
                    // the words before a prefix (foo-ba*) are required, the prefix itself is never too short
                    for (var i = 0; i < words.Count; ++i)
                    {
                        var last = i == words.Count - 1;
                        if (!last && !Indexed(words[i]))
                            continue;
                        Term(op, words[i], last ? "*" : "");
                    }
                    required = true;
                    continue;
                }
                if (!words.Exists(x => Indexed(x)))
                    continue;
                required |= !t.Exclude;
                if (words.Count == 1)
                    Term(op, words[0], t.Prefix ? "*" : "");
                else
                    Term(op, String.Concat("\"", String.Join(" ", words), "\""), "");
            }
            return required ? sb.ToString() : "";

            void Term(char op, String text, String tail)
            {
                if (sb.Length > 0)
                    sb.Append(' ');
                sb.Append(op).Append(text).Append(tail);
            }
        }
    }
}
