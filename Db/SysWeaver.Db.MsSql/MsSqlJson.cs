using System;
using System.Buffers;
using System.Globalization;
using System.Text;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// JSON texts for the SQL Server json type. It keeps the digits of a plain number (up to 38), but ROUNDS a number with an exponent to 10
    /// decimals without an error (1.5e-12 is stored as 0.0000000000, measured on 17.0 RTM): exponents are written as plain digits.
    /// </summary>
    internal static class MsSqlJson
    {
        static readonly SearchValues<char> Interesting = SearchValues.Create("\"-0123456789");

        /// <summary>
        /// The same document without exponents (the same instance when it has none); a number the json type can't hold exactly (more than 38
        /// digits) throws a <see cref="DbValidationException"/>
        /// </summary>
        public static String PlainNumbers(String json)
        {
            StringBuilder sb = null;
            var done = 0;
            var s = json.AsSpan();
            var i = 0;
            while (i < s.Length)
            {
                var k = s.Slice(i).IndexOfAny(Interesting);
                if (k < 0)
                    break;
                i += k;
                if (s[i] == '"')
                {
                    ++i;
                    for (; ; )
                    {
                        var e = s.Slice(i).IndexOfAny('"', '\\');
                        if (e < 0)
                            return json;
                        i += e;
                        if (s[i] == '"')
                            break;
                        i += 2;
                        if (i > s.Length)
                            return json;
                    }
                    ++i;
                    continue;
                }
                var start = i;
                var exp = -1;
                for (++i; i < s.Length; ++i)
                {
                    var c = s[i];
                    if (c is 'e' or 'E')
                        exp = i;
                    else if (!(c is >= '0' and <= '9') && c != '.' && c != '+' && c != '-')
                        break;
                }
                if (exp < 0)
                    continue;
                sb ??= new StringBuilder(json.Length + 64);
                sb.Append(s.Slice(done, start - done));
                Plain(sb, s.Slice(start, exp - start), s.Slice(exp + 1, i - exp - 1));
                done = i;
            }
            return sb == null ? json : sb.Append(s.Slice(done)).ToString();
        }

        static void Plain(StringBuilder sb, ReadOnlySpan<char> mantissa, ReadOnlySpan<char> exponent)
        {
            if (!int.TryParse(exponent, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exp))
                exp = exponent.Length > 0 && exponent[0] == '-' ? -100000 : 100000;
            var neg = mantissa[0] == '-';
            if (neg)
                mantissa = mantissa.Slice(1);
            var dot = mantissa.IndexOf('.');
            var digits = dot < 0 ? mantissa.ToString() : String.Concat(mantissa.Slice(0, dot), mantissa.Slice(dot + 1));
            var point = (dot < 0 ? mantissa.Length : dot) + exp;
            var lead = digits.AsSpan().IndexOfAnyExcept('0');
            if (lead < 0)
            {
                sb.Append('0');
                return;
            }
            digits = digits.Substring(lead).TrimEnd('0');
            point -= lead;
            if (Math.Max(point, 0) + Math.Max(digits.Length - point, 0) > 38)
                throw new DbValidationException(String.Concat("The number ", neg ? "-" : "", mantissa.ToString(), "e", exponent.ToString(), " has more than the 38 digits of the SQL Server json type"), DbValidationRule.OutOfRange, null, "?");
            if (neg)
                sb.Append('-');
            if (point <= 0)
                sb.Append("0.").Append('0', -point).Append(digits);
            else if (point >= digits.Length)
                sb.Append(digits).Append('0', point - digits.Length);
            else
                sb.Append(digits, 0, point).Append('.').Append(digits, point, digits.Length - point);
        }
    }
}
