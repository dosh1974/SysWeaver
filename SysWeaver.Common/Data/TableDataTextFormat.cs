using System;
using System.Globalization;
using System.Text;

namespace SysWeaver.Data
{
    /// <summary>
    /// The text formats of table data columns (<see cref="TableDataColumn.Format"/>: the text, url and title formats of a column), applied the same way as
    /// the web client (Sw.I18n.FormatArgs, core/i18n.js), so that the exporters (html, markdown, csv, excel) give what the table shows:
    /// <list type="bullet">
    /// <item>"{n}": argument n as text (invariant culture, null as an empty text)</item>
    /// <item>"{_n}" lower case, "{^n}" upper case, "{$n}" lower case unless the placeholder starts the format, "{#n}" only the digits (ex: a phone number in a url)</item>
    /// <item>a placeholder of a missing argument is kept as it is, and any other text (also other braces) is literal</item>
    /// </list>
    /// Unlike <see cref="String.Format(string, object[])"/> it never throws: before 2026-11-28 the exporters used String.Format, so a format with
    /// "{#0}", a brace or "{2}" in a slot with two arguments threw (FormatException) and the export failed.
    /// </summary>
    public static class TableDataTextFormat
    {
        /// <summary>
        /// Format a column text format with arguments, see <see cref="TableDataTextFormat"/>
        /// </summary>
        /// <param name="format">The format, null or empty returns itself</param>
        /// <param name="args">The arguments (may be null or shorter than the placeholders)</param>
        /// <returns>The text</returns>
        public static String Format(String format, params Object[] args)
        {
            if (String.IsNullOrEmpty(format))
                return format;
            var f = format.AsSpan();
            var start = f.IndexOf('{');
            if (start < 0)
                return format;
            var sb = new StringBuilder(format.Length + 32);
            int pos = 0;
            var al = args?.Length ?? 0;
            while (start >= 0)
            {
                //  {[_^$#]?digits}
                int i = start + 1;
                Char mod = '\0';
                if ((i < f.Length) && ((f[i] == '_') || (f[i] == '^') || (f[i] == '$') || (f[i] == '#')))
                    mod = f[i++];
                int ds = i;
                while ((i < f.Length) && Char.IsAsciiDigit(f[i]))
                    ++i;
                if ((i > ds) && (i < f.Length) && (f[i] == '}') && int.TryParse(f.Slice(ds, i - ds), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && (n < al))
                {
                    sb.Append(f.Slice(pos, start - pos));
                    var v = Convert.ToString(args[n], CultureInfo.InvariantCulture) ?? "";
                    switch (mod)
                    {
                        case '_':
                            v = v.ToLowerInvariant();
                            break;
                        case '^':
                            v = v.ToUpperInvariant();
                            break;
                        case '$':
                            if (start > 0)
                                v = v.ToLowerInvariant();
                            break;
                        case '#':
                            v = DigitsOnly(v);
                            break;
                    }
                    sb.Append(v);
                    pos = i + 1;
                    var next = f.Slice(pos).IndexOf('{');
                    start = next < 0 ? -1 : pos + next;
                    continue;
                }
                //  Not a placeholder (or a missing argument): literal
                var nx = f.Slice(start + 1).IndexOf('{');
                start = nx < 0 ? -1 : start + 1 + nx;
            }
            sb.Append(f.Slice(pos));
            return sb.ToString();
        }

        static String DigitsOnly(String s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
                if (Char.IsAsciiDigit(c))
                    sb.Append(c);
            return sb.ToString();
        }
    }
}
