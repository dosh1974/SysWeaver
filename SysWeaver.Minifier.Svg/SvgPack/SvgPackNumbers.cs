using System;
using System.Text;

namespace SysWeaver.Minifier.SvgPacking
{
    /// <summary>
    /// Exact decimal numbers: value = Mantissa * 10^-Decimals
    /// </summary>
    static class Numbers
    {
        public static readonly long[] Pow10 = CreatePow10();

        static long[] CreatePow10()
        {
            var p = new long[19];
            p[0] = 1;
            for (int i = 1; i < p.Length; ++i)
                p[i] = p[i - 1] * 10;
            return p;
        }

        public static bool IsNumberStart(String s, int i)
        {
            var c = s[i];
            if ((c >= '0') && (c <= '9'))
                return true;
            if ((c == '-') || (c == '+') || (c == '.'))
            {
                var n = i + 1;
                if ((n < s.Length) && (s[n] == '.') && (c != '.'))
                    ++n;
                return (n < s.Length) && (s[n] >= '0') && (s[n] <= '9');
            }
            return false;
        }

        /// <summary>
        /// Parse a number at i: [+-]? digits* ('.' digits*)? ([eE][+-]?digits)? with at least one digit.
        /// A second '.' ends the number ("1.5.5" is 1.5 and .5).
        /// </summary>
        public static bool TryParse(String s, ref int i, out long mant, out int dec)
        {
            mant = 0;
            dec = 0;
            var l = s.Length;
            var p = i;
            bool neg = false;
            if ((p < l) && ((s[p] == '-') || (s[p] == '+')))
            {
                neg = s[p] == '-';
                ++p;
            }
            int digits = 0;
            int sig = 0;
            while ((p < l) && (s[p] >= '0') && (s[p] <= '9'))
            {
                if ((mant != 0) || (s[p] != '0'))
                    ++sig;
                if (sig > 17)
                    return false;
                mant = mant * 10 + (s[p] - '0');
                ++p;
                ++digits;
            }
            if ((p < l) && (s[p] == '.'))
            {
                ++p;
                while ((p < l) && (s[p] >= '0') && (s[p] <= '9'))
                {
                    if ((mant != 0) || (s[p] != '0'))
                        ++sig;
                    if (sig > 17)
                        return false;
                    mant = mant * 10 + (s[p] - '0');
                    ++p;
                    ++digits;
                    ++dec;
                }
            }
            if (digits == 0)
                return false;
            if ((p < l) && ((s[p] == 'e') || (s[p] == 'E')))
            {
                var q = p + 1;
                bool eneg = false;
                if ((q < l) && ((s[q] == '-') || (s[q] == '+')))
                {
                    eneg = s[q] == '-';
                    ++q;
                }
                if ((q < l) && (s[q] >= '0') && (s[q] <= '9'))
                {
                    int ex = 0;
                    while ((q < l) && (s[q] >= '0') && (s[q] <= '9'))
                    {
                        ex = ex * 10 + (s[q] - '0');
                        if (ex > 100)
                            return false;
                        ++q;
                    }
                    dec += eneg ? ex : -ex;
                    p = q;
                }
            }
            if (neg)
                mant = -mant;
            i = p;
            return true;
        }

        /// <summary>
        /// Divide and round half away from zero
        /// </summary>
        public static long RoundDiv(long v, long d)
        {
            if (d == 1)
                return v;
            var h = d >> 1;
            return v >= 0 ? (v + h) / d : -((-v + h) / d);
        }

        /// <summary>
        /// The value scaled to e decimals (rounded), false if it overflows
        /// </summary>
        public static bool TryScale(long mant, int dec, int e, out long v)
        {
            var s = e - dec;
            if (s >= 0)
            {
                if (s > 18)
                {
                    v = 0;
                    return mant == 0;
                }
                var p = Pow10[s];
                if ((mant != 0) && (Math.Abs(mant) > (long.MaxValue >> 4) / p))
                {
                    v = 0;
                    return false;
                }
                v = mant * p;
                return true;
            }
            if (-s > 18)
            {
                v = 0;
                return true;
            }
            v = RoundDiv(mant, Pow10[-s]);
            return true;
        }

        /// <summary>
        /// Write v * 10^-e (shortest: no trailing zeros, no leading zero before the '.')
        /// </summary>
        public static void Format(StringBuilder sb, long v, int e)
        {
            if (v < 0)
            {
                sb.Append('-');
                v = -v;
            }
            if (e <= 0)
            {
                sb.Append(v);
                for (int i = 0; i < -e; ++i)
                    sb.Append('0');
                return;
            }
            var p = Pow10[e];
            var ip = v / p;
            var fp = v % p;
            if (ip != 0)
                sb.Append(ip);
            if (fp == 0)
            {
                if (ip == 0)
                    sb.Append('0');
                return;
            }
            sb.Append('.');
            var f = fp.ToString().PadLeft(e, '0').TrimEnd('0');
            sb.Append(f);
        }
    }
}
