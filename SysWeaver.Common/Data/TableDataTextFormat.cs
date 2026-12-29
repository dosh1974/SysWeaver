using System;
using System.Buffers;
using System.Globalization;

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
            => FormatArgs(format, new ReadOnlySpan<Object>(args));

        /// <summary>
        /// Format a column text format with two arguments (no array is made for the arguments), see <see cref="TableDataTextFormat"/>
        /// </summary>
        /// <param name="format">The format, null or empty returns itself</param>
        /// <param name="arg0">Argument 0, "{0}"</param>
        /// <param name="arg1">Argument 1, "{1}"</param>
        /// <returns>The text</returns>
        public static String Format(String format, Object arg0, Object arg1)
            => FormatArgs(format, [arg0, arg1]);

        /// <summary>
        /// Format a column text format with three arguments (no array is made for the arguments), see <see cref="TableDataTextFormat"/>
        /// </summary>
        /// <param name="format">The format, null or empty returns itself</param>
        /// <param name="arg0">Argument 0, "{0}"</param>
        /// <param name="arg1">Argument 1, "{1}"</param>
        /// <param name="arg2">Argument 2, "{2}"</param>
        /// <returns>The text</returns>
        public static String Format(String format, Object arg0, Object arg1, Object arg2)
            => FormatArgs(format, [arg0, arg1, arg2]);

        /// <summary>
        /// Format a column text format with four arguments (no array is made for the arguments), see <see cref="TableDataTextFormat"/>
        /// </summary>
        /// <param name="format">The format, null or empty returns itself</param>
        /// <param name="arg0">Argument 0, "{0}"</param>
        /// <param name="arg1">Argument 1, "{1}"</param>
        /// <param name="arg2">Argument 2, "{2}"</param>
        /// <param name="arg3">Argument 3, "{3}"</param>
        /// <returns>The text</returns>
        public static String Format(String format, Object arg0, Object arg1, Object arg2, Object arg3)
            => FormatArgs(format, [arg0, arg1, arg2, arg3]);

        /// <summary>
        /// The text of an argument: the invariant text, null as an empty text (a text is used as it is)
        /// </summary>
        static String ArgText(Object arg)
            => arg as String ?? (Convert.ToString(arg, CultureInfo.InvariantCulture) ?? "");

        /// <summary>
        /// Read a placeholder: {[_^$#]?digits}
        /// </summary>
        /// <param name="f">The format</param>
        /// <param name="start">The position of the '{'</param>
        /// <param name="argCount">The number of arguments</param>
        /// <param name="mod">The modifier char, '\0' if none</param>
        /// <param name="index">The argument index</param>
        /// <param name="end">The position after the '}'</param>
        /// <returns>True if it's a placeholder of an argument, else it's literal text</returns>
        static bool ReadPlaceholder(ReadOnlySpan<Char> f, int start, int argCount, out Char mod, out int index, out int end)
        {
            int i = start + 1;
            mod = '\0';
            index = 0;
            end = 0;
            if ((i < f.Length) && ((f[i] == '_') || (f[i] == '^') || (f[i] == '$') || (f[i] == '#')))
                mod = f[i++];
            int ds = i;
            while ((i < f.Length) && Char.IsAsciiDigit(f[i]))
                ++i;
            int dl = i - ds;
            if ((dl <= 0) || (i >= f.Length) || (f[i] != '}'))
                return false;
            int n;
            if (dl == 1)
                n = f[ds] - '0';
            else if (!int.TryParse(f.Slice(ds, dl), NumberStyles.None, CultureInfo.InvariantCulture, out n))
                return false;
            if (n >= argCount)
                return false;
            index = n;
            end = i + 1;
            return true;
        }

        /// <summary>
        /// Format a column text format with arguments, see <see cref="TableDataTextFormat"/>.
        /// The text is built in a buffer on the stack (a rented buffer for a text of more than 256 chars): the only allocation is the text
        /// (none if the format is a single placeholder of a text, or has no placeholders).
        /// </summary>
        /// <param name="format">The format, null or empty returns itself</param>
        /// <param name="args">The arguments (may be empty or shorter than the placeholders)</param>
        /// <returns>The text</returns>
        [System.Runtime.CompilerServices.SkipLocalsInit]
        static String FormatArgs(String format, ReadOnlySpan<Object> args)
        {
            if (String.IsNullOrEmpty(format))
                return format;
            var f = format.AsSpan();
            var start = f.IndexOf('{');
            if (start < 0)
                return format;
            var al = args.Length;
            Char mod;
            int n, end;
            //  Only a placeholder (the most used format, "{0}"): the text of the argument
            if ((start == 0) && ReadPlaceholder(f, 0, al, out mod, out n, out end) && (end == f.Length))
            {
                var v = ArgText(args[n]);
                switch (mod)
                {
                    case '_':
                        return v.ToLowerInvariant();
                    case '^':
                        return v.ToUpperInvariant();
                    case '#':
                        return DigitsOnly(v);
                }
                return v;
            }
            Char[] rented = null;
            Span<Char> dest = stackalloc Char[256];
            int len = 0;
            int pos = 0;
            while (start >= 0)
            {
                if (ReadPlaceholder(f, start, al, out mod, out n, out end))
                {
                    var v = ArgText(args[n]);
                    var literal = f.Slice(pos, start - pos);
                    var need = len + literal.Length + v.Length;
                    if (need > dest.Length)
                        dest = Grow(dest, len, need, ref rented);
                    literal.CopyTo(dest.Slice(len));
                    len += literal.Length;
                    var d = dest.Slice(len);
                    switch (mod)
                    {
                        case '_':
                            len += Lower(v, d);
                            break;
                        case '^':
                            len += Upper(v, d);
                            break;
                        case '$':
                            if (start > 0)
                                len += Lower(v, d);
                            else
                            {
                                v.CopyTo(d);
                                len += v.Length;
                            }
                            break;
                        case '#':
                            foreach (var c in v)
                            {
                                if (Char.IsAsciiDigit(c))
                                    dest[len++] = c;
                            }
                            break;
                        default:
                            v.CopyTo(d);
                            len += v.Length;
                            break;
                    }
                    pos = end;
                    var next = f.Slice(pos).IndexOf('{');
                    start = next < 0 ? -1 : pos + next;
                    continue;
                }
                //  Not a placeholder (or a missing argument): literal
                var nx = f.Slice(start + 1).IndexOf('{');
                start = nx < 0 ? -1 : start + 1 + nx;
            }
            String result;
            if (pos == 0)
                //  Nothing but literal text
                result = format;
            else
            {
                var tail = f.Slice(pos);
                result = String.Concat(dest.Slice(0, len), tail);
            }
            if (rented != null)
                ArrayPool<Char>.Shared.Return(rented);
            return result;
        }

        /// <summary>
        /// The invariant lower case of a text (as <see cref="String.ToLowerInvariant()"/>), written to a buffer
        /// </summary>
        /// <returns>The number of chars written (the length of the text)</returns>
        static int Lower(String v, Span<Char> dest)
        {
            var l = v.AsSpan().ToLowerInvariant(dest);
            if (l >= 0)
                return l;
            v.ToLowerInvariant().CopyTo(dest);
            return v.Length;
        }

        /// <summary>
        /// The invariant upper case of a text (as <see cref="String.ToUpperInvariant()"/>), written to a buffer
        /// </summary>
        /// <returns>The number of chars written (the length of the text)</returns>
        static int Upper(String v, Span<Char> dest)
        {
            var l = v.AsSpan().ToUpperInvariant(dest);
            if (l >= 0)
                return l;
            v.ToUpperInvariant().CopyTo(dest);
            return v.Length;
        }

        /// <summary>
        /// Get a larger buffer (rented), with the text written so far
        /// </summary>
        static Span<Char> Grow(Span<Char> dest, int len, int need, ref Char[] rented)
        {
            var n = ArrayPool<Char>.Shared.Rent(Math.Max(need, dest.Length * 2));
            dest.Slice(0, len).CopyTo(n);
            if (rented != null)
                ArrayPool<Char>.Shared.Return(rented);
            rented = n;
            return n;
        }

        static String DigitsOnly(String s)
        {
            int count = 0;
            foreach (var c in s)
            {
                if (Char.IsAsciiDigit(c))
                    ++count;
            }
            if (count == s.Length)
                return s;
            if (count == 0)
                return "";
            return String.Create(count, s, static (d, src) =>
            {
                int i = 0;
                foreach (var c in src)
                {
                    if (Char.IsAsciiDigit(c))
                        d[i++] = c;
                }
            });
        }
    }
}
