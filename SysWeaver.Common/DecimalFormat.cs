using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace SysWeaver
{

    /// <summary>
    /// Fast formatting of a <see cref="double"/> with a maximum number of decimals and no trailing zeros (invariant culture).
    /// The text is always the same as <c>value.ToString("0.###", CultureInfo.InvariantCulture)</c> with one '#' per decimal
    /// (the value rounded to 15 significant digits, then rounded half away from zero to the decimals; a negative value that rounds to zero is "-0"),
    /// but several times faster and without any heap allocation when formatting into a span or a <see cref="StringBuilder"/>.
    /// Used for generated text with many numbers (ex: svg paths).
    /// </summary>
    public static class DecimalFormat
    {
        /// <summary>
        /// A destination of this many chars is always enough for any value with up to 15 decimals
        /// </summary>
        public const int MaxChars = 40;

        /// <summary>
        /// The most decimals handled by the fast path, more decimals use the .NET formatting
        /// </summary>
        public const int MaxFastDecimals = 15;

        /// <summary>
        /// Get the .NET custom format string for a maximum number of decimals: "0." followed by one '#' per decimal (cached for up to 15 decimals)
        /// </summary>
        /// <param name="maxDecimals">The maximum number of decimals</param>
        /// <returns>The format string, ex: "0.###"</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDecimals"/> is negative</exception>
        public static String GetFormatString(int maxDecimals)
        {
            var f = Formats;
            if ((uint)maxDecimals < (uint)f.Length)
                return f[maxDecimals];
            return "0." + new String('#', maxDecimals);
        }

        /// <summary>
        /// Format a value into a span, the same text as <c>value.ToString("0.###", CultureInfo.InvariantCulture)</c> with <paramref name="maxDecimals"/> '#'
        /// </summary>
        /// <param name="dest">The destination (<see cref="MaxChars"/> chars is always enough for up to 15 decimals)</param>
        /// <param name="written">The number of chars written</param>
        /// <param name="value">The value to format</param>
        /// <param name="maxDecimals">The maximum number of decimals</param>
        /// <returns>False if the destination is too small</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDecimals"/> is negative</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryFormat(Span<Char> dest, out int written, double value, int maxDecimals)
        {
            //  Most values are written here (inlined into the caller)
            if ((dest.Length >= MaxChars) && ((uint)maxDecimals <= QuickDecimals) && TryQuick(ref MemoryMarshal.GetReference(dest), value, maxDecimals, out written))
                return true;
            return TryFormatAny(dest, out written, value, maxDecimals);
        }

        /// <summary>
        /// The quick way is used for up to this many decimals
        /// </summary>
        const int QuickDecimals = 6;

        /// <summary>
        /// The quick way is used for values below this (up to 6 integer digits)
        /// </summary>
        const double QuickBelow = 1e6;

        /// <summary>
        /// Format a value the quick way: scaled to the decimals with one multiplication, rounded, and written three digits at a time (see <see cref="FormatFast"/> for why the text is the same).
        /// </summary>
        /// <param name="p">The destination, at least <see cref="MaxChars"/> chars</param>
        /// <param name="value">The value to format</param>
        /// <param name="maxDecimals">The maximum number of decimals, 0 to <see cref="QuickDecimals"/></param>
        /// <param name="written">The number of chars written</param>
        /// <returns>False if the value can't be formatted the quick way (too large, not a number or too close to a rounding boundary): nothing is written</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryQuick(ref Char p, double value, int maxDecimals, out int written)
        {
            var a = Math.Abs(value);
            if (a < QuickBelow)
            {
                var t = a * Pow10Double[maxDecimals];
                //  Rounded half up, only used if the scaled value isn't close to x.5
                var whole = (long)(t + 0.5);
                if (BitConverter.IsLittleEndian && ((0.5 - Math.Abs(t - whole)) > (t * 6e-15)))
                {
                    var bits = BitConverter.DoubleToUInt64Bits(value);
                    p = '-';
                    int pos = (int)(bits >> 63);
                    if (whole == 0)
                    {
                        Unsafe.Add(ref p, pos) = '0';
                        written = pos + 1;
                        return true;
                    }
                    //  The integer part is the value without decimals, one more if the decimals were rounded up to the next integer
                    var scale = Pow10[maxDecimals];
                    var ip = (ulong)(long)a;
                    var fp = (ulong)whole - ip * scale;
                    if (fp >= scale)
                    {
                        fp -= scale;
                        ++ip;
                    }
                    written = WriteTable(ref p, pos, (uint)ip, (uint)fp, maxDecimals);
                    return true;
                }
            }
            written = 0;
            return false;
        }

        /// <summary>
        /// Write an integer part (up to 1 000 000) and decimals (up to 6) three digits at a time from a table, without branches that depend on the digits (little endian only).
        /// </summary>
        /// <param name="p">The destination</param>
        /// <param name="pos">The position to write at</param>
        /// <param name="u">The integer part</param>
        /// <param name="f">The decimals as an integer (less than 10^decimals)</param>
        /// <param name="decimals">The number of decimals, 0 to 6</param>
        /// <returns>The position after the last char (up to 4 chars after it are overwritten)</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int WriteTable(ref Char p, int pos, uint u, uint f, int decimals)
        {
            var pad = Pad3;
            var trail = Trail3;
            if (u < 1000)
            {
                //  1 to 3 digits: the padded digits without the leading zeros
                int n = 1 + (u >= 10 ? 1 : 0) + (u >= 100 ? 1 : 0);
                Unsafe.WriteUnaligned(ref Unsafe.As<Char, Byte>(ref Unsafe.Add(ref p, pos)), pad[u] >> ((3 - n) << 4));
                pos += n;
            }
            else
            {
                //  4 to 7 digits (1 000 000 is the largest value)
                var hi = u / 1000;
                var lo = u - hi * 1000;
                if (hi >= 1000)
                {
                    Unsafe.Add(ref p, pos) = '1';
                    ++pos;
                    hi -= 1000;
                    Unsafe.WriteUnaligned(ref Unsafe.As<Char, Byte>(ref Unsafe.Add(ref p, pos)), pad[hi]);
                    pos += 3;
                }
                else
                {
                    int n = 1 + (hi >= 10 ? 1 : 0) + (hi >= 100 ? 1 : 0);
                    Unsafe.WriteUnaligned(ref Unsafe.As<Char, Byte>(ref Unsafe.Add(ref p, pos)), pad[hi] >> ((3 - n) << 4));
                    pos += n;
                }
                Unsafe.WriteUnaligned(ref Unsafe.As<Char, Byte>(ref Unsafe.Add(ref p, pos)), pad[lo]);
                pos += 3;
            }
            //  The decimals (there may be none: then only chars after the end are written)
            Unsafe.Add(ref p, pos) = '.';
            if (decimals <= 3)
            {
                //  As 3 digits
                f *= Up3[decimals];
                Unsafe.WriteUnaligned(ref Unsafe.As<Char, Byte>(ref Unsafe.Add(ref p, pos + 1)), pad[f]);
                //  The digits without the trailing zeros (0 to 3), and the decimal point if there is a digit
                int n = trail[f];
                return pos + n + ((n + 3) >> 2);
            }
            else
            {
                //  As 6 digits
                f *= Up6[decimals];
                var hi = f / 1000;
                var lo = f - hi * 1000;
                Unsafe.WriteUnaligned(ref Unsafe.As<Char, Byte>(ref Unsafe.Add(ref p, pos + 1)), pad[hi]);
                Unsafe.WriteUnaligned(ref Unsafe.As<Char, Byte>(ref Unsafe.Add(ref p, pos + 4)), pad[lo]);
                int nl = trail[lo];
                int nh = trail[hi];
                int n = nl != 0 ? 3 + nl : nh;
                return pos + n + ((n + 7) >> 3);
            }
        }

        /// <summary>
        /// Format a value that isn't formatted the quick way
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool TryFormatAny(Span<Char> dest, out int written, double value, int maxDecimals)
        {
            if (dest.Length >= MaxChars)
            {
                written = FormatFast(dest, value, maxDecimals);
                if (written >= 0)
                    return true;
            }
            else
            {
                Span<Char> t = stackalloc Char[MaxChars];
                var l = FormatFast(t, value, maxDecimals);
                if (l >= 0)
                {
                    if (l > dest.Length)
                    {
                        written = 0;
                        return false;
                    }
                    t.Slice(0, l).CopyTo(dest);
                    written = l;
                    return true;
                }
            }
            return value.TryFormat(dest, out written, GetFormatString(maxDecimals), CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Append a value to a string builder, the same text as <c>value.ToString("0.###", CultureInfo.InvariantCulture)</c> with <paramref name="maxDecimals"/> '#' (no string is created)
        /// </summary>
        /// <param name="sb">The string builder to append to</param>
        /// <param name="value">The value to format</param>
        /// <param name="maxDecimals">The maximum number of decimals</param>
        /// <returns>The string builder</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDecimals"/> is negative</exception>
        public static StringBuilder Append(StringBuilder sb, double value, int maxDecimals)
        {
            Span<Char> t = stackalloc Char[MaxChars];
            if (((uint)maxDecimals <= QuickDecimals) && TryQuick(ref MemoryMarshal.GetReference(t), value, maxDecimals, out var q))
                return sb.Append(t.Slice(0, q));
            var l = FormatFast(t, value, maxDecimals);
            if (l >= 0)
                return sb.Append(t.Slice(0, l));
            return sb.Append(value.ToString(GetFormatString(maxDecimals), CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Format a value, the same text as <c>value.ToString("0.###", CultureInfo.InvariantCulture)</c> with <paramref name="maxDecimals"/> '#'
        /// </summary>
        /// <param name="value">The value to format</param>
        /// <param name="maxDecimals">The maximum number of decimals</param>
        /// <returns>The formatted value</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDecimals"/> is negative</exception>
        public static String ToString(double value, int maxDecimals)
        {
            Span<Char> t = stackalloc Char[MaxChars];
            int l;
            if (!(((uint)maxDecimals <= QuickDecimals) && TryQuick(ref MemoryMarshal.GetReference(t), value, maxDecimals, out l)))
                l = FormatFast(t, value, maxDecimals);
            if (l >= 0)
            {
                //  Single digits are very common (0, 1 ..)
                if (l == 1)
                    return Digits[t[0] - '0'];
                return new String(t.Slice(0, l));
            }
            return value.ToString(GetFormatString(maxDecimals), CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Round a value to a number of decimals: the same value as <see cref="Math.Round(double, int)"/> (bit for bit), but several times faster for most values.
        /// </summary>
        /// <remarks>
        /// The value is scaled by 10^decimals, rounded to an integer and scaled back (as the result of <see cref="Math.Round(double, int)"/> is for every value that isn't a tie).
        /// Values that are (or are very close to) a tie (x.5 when scaled), very large values and other numbers of decimals than 0 to 15 are rounded by <see cref="Math.Round(double, int)"/>.
        /// </remarks>
        /// <param name="value">The value to round</param>
        /// <param name="decimals">The number of decimals</param>
        /// <returns>The rounded value</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="decimals"/> isn't a number of decimals that <see cref="Math.Round(double, int)"/> accepts (ex: negative)</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double Round(double value, int decimals)
        {
            var p = Pow10Double;
            if ((uint)decimals < (uint)p.Length)
            {
                var s = p[decimals];
                var t = value * s;
                var n = Math.Round(t);
                var at = Math.Abs(t);
                //  The scaled value is off by less than 1.2e-16 of itself: not a tie if it's further away than that from x.5
                if ((at < ScaledBelow) && ((0.5 - Math.Abs(t - n)) > (at * 4e-16)))
                    return n / s;
            }
            return Math.Round(value, decimals);
        }

        /// <summary>
        /// The number that the formatted text of a value is: the same value (bit for bit) as
        /// <c>double.Parse(DecimalFormat.ToString(value, maxDecimals), CultureInfo.InvariantCulture)</c>, without making the text for most values.
        /// Use it to compute with the numbers that a text made by this class contains (ex: the bounds of formatted coordinates).
        /// </summary>
        /// <remarks>
        /// Not the same as <see cref="Round(double, int)"/>: a text is rounded half away from zero (of the value with 15 significant digits) and a negative value
        /// that rounds to zero is the text "-0" (so the result is a negative zero), <see cref="Math.Round(double, int)"/> rounds half to even.
        /// </remarks>
        /// <param name="value">The value</param>
        /// <param name="maxDecimals">The maximum number of decimals of the text</param>
        /// <returns>The value of the text (not a number and the infinities are returned as they are)</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDecimals"/> is negative</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double RoundAsText(double value, int maxDecimals)
        {
            var a = Math.Abs(value);
            if ((a < QuickBelow) && ((uint)maxDecimals <= QuickDecimals))
            {
                var s = Pow10Double[maxDecimals];
                var t = a * s;
                //  The same rounding as the quick way of the text (see TryQuick), the digits of the text are the digits of "whole"
                var whole = (long)(t + 0.5);
                if ((0.5 - Math.Abs(t - whole)) > (t * 6e-15))
                    return Math.CopySign(whole / s, value);
            }
            return RoundAsTextAny(value, maxDecimals);
        }

        /// <summary>
        /// The number that the formatted text of a value is, by making the text and parsing it
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        static double RoundAsTextAny(double value, int maxDecimals)
        {
            if (maxDecimals < 0)
                throw new ArgumentOutOfRangeException(nameof(maxDecimals));
            if (!double.IsFinite(value))
                return value;
            Span<Char> t = stackalloc Char[MaxChars];
            var l = FormatFast(t, value, maxDecimals);
            if (l >= 0)
                return double.Parse(t.Slice(0, l), NumberStyles.Float, CultureInfo.InvariantCulture);
            return double.Parse(value.ToString(GetFormatString(maxDecimals), CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Format a value using the fast path
        /// </summary>
        /// <param name="d">The destination, at least <see cref="MaxChars"/> chars</param>
        /// <param name="value">The value to format</param>
        /// <param name="maxDecimals">The maximum number of decimals</param>
        /// <returns>The number of chars written, -1 if the value (or the number of decimals) isn't handled by the fast path</returns>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static int FormatFast(Span<Char> d, double value, int maxDecimals)
        {
            if ((uint)maxDecimals > MaxFastDecimals)
                return -1;
            var bits = BitConverter.DoubleToUInt64Bits(value);
            var neg = (long)bits < 0;
            var a = Math.Abs(value);
            //  NaN, infinity and values with 16 or more integer digits
            if (!(a < 1e15))
                return -1;
            //  Rounds to zero
            if (a < ZeroBelow[maxDecimals])
                return WriteZero(d, neg);
            //  Most values: scale to the decimals with one multiplication and round.
            //  The exact way (below) first rounds to 15 significant digits, that moves the scaled value by less than 5.2e-15 of itself (with the error of the multiplication).
            //  So unless the scaled value is that close to a rounding boundary (x.5), rounding it gives the same digits.
            var t = a * Pow10Double[maxDecimals];
            if ((t < ScaledBelow) && (d.Length >= MaxChars))
            {
                //  Rounded half up, only used if the scaled value isn't close to x.5
                var whole = (long)(t + 0.5);
                if ((0.5 - Math.Abs(t - whole)) > (t * 6e-15))
                    return WriteScaled(d, bits, a, (ulong)whole, maxDecimals);
            }
            //  value = mant * 2^-s
            var be = (int)(bits >> 52) & 0x7ff;
            var mant = (bits & 0x000FFFFFFFFFFFFFUL) | 0x0010000000000000UL;
            var s = 1075 - be;
            //  The 15 significant digits (correctly rounded, ties to even) as an integer: q = round(a * 10^p), 10^14 <= q <= 10^15
            var p = 14 - (((be - 1023) * 78913) >> 18);
            if (p > MaxPow)
                return -1;
            UInt128 num;
            ulong q;
            for (; ; )
            {
                num = p <= 19 ? Math.BigMul(mant, Pow10[p]) : (UInt128)mant * Pow10Big[p - 20];
                q = (ulong)(num >> s);
                if (q < 1_000_000_000_000_000UL)
                    break;
                --p;
            }
            var half = UInt128.One << (s - 1);
            var rem = num & ((half << 1) - 1);
            if ((rem > half) || ((rem == half) && ((q & 1) != 0)))
                ++q;
            //  Round to the decimals (half away from zero)
            int fd = p;
            if (p > maxDecimals)
            {
                fd = maxDecimals;
                var k = p - maxDecimals;
                if (k > 16)
                {
                    q = 0;
                }
                else
                {
                    var div = Pow10[k];
                    var r = q / div;
                    if ((q - r * div) >= (div >> 1))
                        ++r;
                    q = r;
                }
            }
            if (q == 0)
                return WriteZero(d, neg);
            ulong ip = q;
            ulong fp = 0;
            if (fd > 0)
            {
                var div = Pow10[fd];
                ip = q / div;
                fp = q - ip * div;
            }
            int pos = 0;
            if (neg)
                d[pos++] = '-';
            if (ip < 10)
            {
                d[pos++] = (Char)('0' + (int)ip);
            }
            else
            {
                ip.TryFormat(d.Slice(pos), out var w, default, CultureInfo.InvariantCulture);
                pos += w;
            }
            if (fp != 0)
            {
                d[pos++] = '.';
                //  Remove trailing zeros
                while ((fp % 10) == 0)
                {
                    fp /= 10;
                    --fd;
                }
                for (int i = pos + fd - 1; i >= pos; --i)
                {
                    var n = fp / 10;
                    d[i] = (Char)('0' + (int)(fp - n * 10));
                    fp = n;
                }
                pos += fd;
            }
            return pos;
        }

        /// <summary>
        /// Write a value that have been scaled to the decimals and rounded.
        /// Values with up to 6 integer digits and up to 6 decimals (most values) are written three digits at a time from a table, without branches that depend on the digits.
        /// </summary>
        /// <param name="d">The destination, at least <see cref="MaxChars"/> chars</param>
        /// <param name="bits">The bits of the value (a minus sign is written if the sign bit is set)</param>
        /// <param name="a">The value (not negative)</param>
        /// <param name="scaled">The value multiplied by 10^decimals and rounded to an integer (less than 10^13 + 1)</param>
        /// <param name="decimals">The number of decimals</param>
        /// <returns>The number of chars written (at most 30)</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int WriteScaled(Span<Char> d, ulong bits, double a, ulong scaled, int decimals)
        {
            if (scaled == 0)
                return WriteZero(d, (long)bits < 0);
            //  The integer part is the value without decimals, one more if the decimals were rounded up to the next integer
            var scale = Pow10[decimals];
            var ip = (ulong)(long)a;
            var fp = scaled - ip * scale;
            if (fp >= scale)
            {
                fp -= scale;
                ++ip;
            }
            ref var p = ref MemoryMarshal.GetReference(d);
            p = '-';
            int pos = (int)(bits >> 63);
            if ((ip <= 1_000_000) && (decimals <= QuickDecimals) && BitConverter.IsLittleEndian)
                return WriteTable(ref p, pos, (uint)ip, (uint)fp, decimals);
            if (ip < 10)
            {
                Unsafe.Add(ref p, pos) = (Char)('0' + (int)ip);
                ++pos;
            }
            else if (ip <= uint.MaxValue)
            {
                var u = (uint)ip;
                int n = u < 100 ? 2 : (u < 1000 ? 3 : (u < 10000 ? 4 : (u < 100000 ? 5 : (u < 1000000 ? 6 : (u < 10000000 ? 7 : (u < 100000000 ? 8 : (u < 1000000000 ? 9 : 10)))))));
                for (int i = pos + n - 1; i >= pos; --i)
                {
                    var q = u / 10;
                    Unsafe.Add(ref p, i) = (Char)('0' + (int)(u - q * 10));
                    u = q;
                }
                pos += n;
            }
            else
            {
                //  10 to 13 digits
                int n = 10;
                for (var x = ip / 10_000_000_000UL; x != 0; x /= 10)
                    ++n;
                for (int i = pos + n - 1; i >= pos; --i)
                {
                    var q = ip / 10;
                    Unsafe.Add(ref p, i) = (Char)('0' + (int)(ip - q * 10));
                    ip = q;
                }
                pos += n;
            }
            if (fp == 0)
                return pos;
            Unsafe.Add(ref p, pos) = '.';
            ++pos;
            //  Without the trailing zeros
            int fd = decimals;
            if (fp <= uint.MaxValue)
            {
                var u = (uint)fp;
                for (; ; )
                {
                    var q = u / 10;
                    if ((u - q * 10) != 0)
                        break;
                    u = q;
                    --fd;
                }
                for (int i = pos + fd - 1; i >= pos; --i)
                {
                    var q = u / 10;
                    Unsafe.Add(ref p, i) = (Char)('0' + (int)(u - q * 10));
                    u = q;
                }
            }
            else
            {
                while ((fp % 10) == 0)
                {
                    fp /= 10;
                    --fd;
                }
                for (int i = pos + fd - 1; i >= pos; --i)
                {
                    var q = fp / 10;
                    Unsafe.Add(ref p, i) = (Char)('0' + (int)(fp - q * 10));
                    fp = q;
                }
            }
            return pos + fd;
        }

        /// <summary>
        /// The 3 digits of 0 to 999 (with leading zeros) as chars: the first digit in the lowest 16 bits, the highest 16 bits are zero
        /// </summary>
        static readonly ulong[] Pad3 = CreatePad3();

        /// <summary>
        /// The number of digits of the 3 digits of 0 to 999 (with leading zeros) that are left when the trailing zeros are removed: 0 for 0, 1 for 100, 3 for 123
        /// </summary>
        static readonly Byte[] Trail3 = CreateTrail3();

        /// <summary>
        /// Multiply decimals (index: the number of decimals, 0 to 3) by this to get 3 digits
        /// </summary>
        static readonly uint[] Up3 = [1000, 100, 10, 1];

        /// <summary>
        /// Multiply decimals (index: the number of decimals, 0 to 6) by this to get 6 digits
        /// </summary>
        static readonly uint[] Up6 = [1000000, 100000, 10000, 1000, 100, 10, 1];

        static ulong[] CreatePad3()
        {
            var t = new ulong[1000];
            for (uint i = 0; i < 1000; ++i)
                t[i] = ('0' + (i / 100)) | ((ulong)('0' + ((i / 10) % 10)) << 16) | ((ulong)('0' + (i % 10)) << 32);
            return t;
        }

        static Byte[] CreateTrail3()
        {
            var t = new Byte[1000];
            for (int i = 1; i < 1000; ++i)
                t[i] = (Byte)((i % 10) != 0 ? 3 : ((i % 100) != 0 ? 2 : 1));
            return t;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int WriteZero(Span<Char> d, bool neg)
        {
            if (neg)
            {
                d[0] = '-';
                d[1] = '0';
                return 2;
            }
            d[0] = '0';
            return 1;
        }

        /// <summary>
        /// The largest power of ten used to scale a value to 15 significant digits (smaller values use the .NET formatting, unless they round to zero)
        /// </summary>
        const int MaxPow = 22;

        static readonly String[] Formats = CreateFormats();

        static String[] CreateFormats()
        {
            var f = new String[MaxFastDecimals + 1];
            for (int i = 0; i < f.Length; ++i)
                f[i] = "0." + new String('#', i);
            return f;
        }

        static readonly String[] Digits = ["0", "1", "2", "3", "4", "5", "6", "7", "8", "9"];

        static readonly ulong[] Pow10 =
        [
            1UL, 10UL, 100UL, 1_000UL, 10_000UL, 100_000UL, 1_000_000UL, 10_000_000UL, 100_000_000UL, 1_000_000_000UL,
            10_000_000_000UL, 100_000_000_000UL, 1_000_000_000_000UL, 10_000_000_000_000UL, 100_000_000_000_000UL, 1_000_000_000_000_000UL,
            10_000_000_000_000_000UL, 100_000_000_000_000_000UL, 1_000_000_000_000_000_000UL, 10_000_000_000_000_000_000UL,
        ];

        /// <summary>
        /// 10^decimals (index)
        /// </summary>
        static readonly double[] Pow10Double =
        [
            1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15,
        ];

        /// <summary>
        /// Values that are less than this when multiplied by 10^decimals can use the quick way (the value then always has more than 15 significant digits before the last decimal)
        /// </summary>
        const double ScaledBelow = 1e13;

        /// <summary>
        /// 10^20, 10^21 and 10^22
        /// </summary>
        static readonly UInt128[] Pow10Big =
        [
            (UInt128)10_000_000_000_000_000_000UL * 10,
            (UInt128)10_000_000_000_000_000_000UL * 100,
            (UInt128)10_000_000_000_000_000_000UL * 1000,
        ];

        /// <summary>
        /// Values below this are always rounded to zero for the number of decimals (index): 4 * 10^-(decimals + 1)
        /// </summary>
        static readonly double[] ZeroBelow =
        [
            4e-1, 4e-2, 4e-3, 4e-4, 4e-5, 4e-6, 4e-7, 4e-8, 4e-9, 4e-10, 4e-11, 4e-12, 4e-13, 4e-14, 4e-15, 4e-16,
        ];

    }

}
