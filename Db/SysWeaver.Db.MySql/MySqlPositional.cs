using System;
using System.Collections.Generic;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// The text a MySqlCommand gets for a statement: named parameters (@p0, @p1, ...) replaced by positional ? placeholders when that is
    /// provably the same statement. MySqlConnector looks named parameters up by name on EVERY text protocol execution, allocating two strings
    /// per placeholder (CommandText.Substring + the normalized name): ~70 bytes per value, 280 KB for a 1000 row multi row write. A positional
    /// placeholder is bound by its position in the parameter collection, without strings.
    /// The rewrite is all or nothing: it scans the text like MySqlConnector's SqlParser (quoted strings with backslash escapes and doubled
    /// quotes, backtick identifiers, -- / # / C comments) and takes the positional form only when every placeholder outside quotes and comments
    /// is the next parameter's name in order (each parameter exactly once, the collection is filled in parameter order) and the text has no ?
    /// of its own; anything else (a parameter used twice or out of order, @@variables, quoted names, a literal ?) keeps the named text.
    /// The space after each comma (outside quotes and comments) is left out.
    /// Computed once per cached statement (DbStatement.SendText), the statement's own Text (diagnostics, tests) is unchanged.
    /// </summary>
    internal static class MySqlPositional
    {
        static bool IsVariableName(char ch) => ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or '$' or (>= (char)0x0080 and <= (char)0xFFFF);

        /// <summary>
        /// The positional form of text, or text itself when it can't be proven equivalent
        /// </summary>
        public static String Rewrite(String text, IReadOnlyList<DbParamInfo> ps)
        {
            var count = ps.Count;
            if (count == 0 || text == null)
                return text;
            var n = text.Length;
            var buf = new char[n];
            var o = 0;
            var k = 0;
            var i = 0;
            while (i < n)
            {
                var ch = text[i];
                switch (ch)
                {
                    case '\'':
                    case '"':
                        {
                            // a quoted string: backslash escapes, a doubled quote is one quote
                            var end = i + 1;
                            for (; ; )
                            {
                                if (end >= n)
                                    return text;
                                var c = text[end];
                                if (c == '\\')
                                    end += 2;
                                else if (c == ch)
                                {
                                    if (end + 1 < n && text[end + 1] == ch)
                                        end += 2;
                                    else
                                    {
                                        ++end;
                                        break;
                                    }
                                }
                                else
                                    ++end;
                            }
                            if (end > n)
                                return text;
                            text.AsSpan(i, end - i).CopyTo(buf.AsSpan(o));
                            o += end - i;
                            i = end;
                            continue;
                        }
                    case '`':
                        {
                            var end = i + 1;
                            for (; ; )
                            {
                                if (end >= n)
                                    return text;
                                if (text[end] == '`')
                                {
                                    if (end + 1 < n && text[end + 1] == '`')
                                        end += 2;
                                    else
                                    {
                                        ++end;
                                        break;
                                    }
                                }
                                else
                                    ++end;
                            }
                            text.AsSpan(i, end - i).CopyTo(buf.AsSpan(o));
                            o += end - i;
                            i = end;
                            continue;
                        }
                    case '-':
                    case '#':
                    case '/':
                        if (ch == '-' ? i < n - 2 && text[i + 1] == '-' && text[i + 2] is (>= '\0' and <= ' ') or '\x7F'
                            : ch == '#' || (i < n - 1 && text[i + 1] == '*'))
                        {
                            // comments: the connector skips them, so does the rewrite (never a placeholder inside)
                            int end;
                            if (ch == '/')
                            {
                                end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                                if (end < 0)
                                    return text;
                                end += 2;
                            }
                            else
                            {
                                end = text.IndexOf('\n', i);
                                end = end < 0 ? n : end + 1;
                            }
                            text.AsSpan(i, end - i).CopyTo(buf.AsSpan(o));
                            o += end - i;
                            i = end;
                            continue;
                        }
                        break;
                    case ' ':
                        // the space after a comma says nothing, in a statement of 1000 rows there are 7000 of them: the connector parses the
                        // text char by char on every execution, the server too
                        if (o > 0 && buf[o - 1] == ',')
                        {
                            ++i;
                            continue;
                        }
                        break;
                    case '?':
                        // a ? of the statement itself: positional binding would take it as a parameter
                        return text;
                    case '@':
                        {
                            var end = i + 1;
                            while (end < n && IsVariableName(text[end]))
                                ++end;
                            if (end == i + 1 || k >= count || !text.AsSpan(i, end - i).SequenceEqual(ps[k].Name))
                                return text;
                            ++k;
                            buf[o++] = '?';
                            i = end;
                            continue;
                        }
                }
                buf[o++] = ch;
                ++i;
            }
            if (k != count)
                return text;
            return new String(buf, 0, o);
        }
    }
}
