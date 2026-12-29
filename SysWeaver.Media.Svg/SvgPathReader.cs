using System;
using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace SysWeaver.Media
{

    /// <summary>
    /// Reads the commands of svg path data one by one (the command letter and its numbers), without any heap allocations (the numbers are read into a pooled buffer).
    /// The grammar is the one documented at <see cref="SvgPath.Process"/>.
    /// </summary>
    internal ref struct SvgPathReader
    {
        ReadOnlySpan<Char> Path;
        int Pos;
        /// <summary>
        /// The command that numbers are currently read for (0 before the first command and after the last)
        /// </summary>
        Char Cur;
        Double[] Buf;

        /// <summary>
        /// The numbers of the command returned by the last <see cref="Read"/>, valid until the next <see cref="Read"/>
        /// </summary>
        public Span<Double> Nums;

        public SvgPathReader(ReadOnlySpan<Char> path)
        {
            Path = path;
            Pos = 0;
            Cur = (Char)0;
            Buf = ArrayPool<Double>.Shared.Rent(64);
            Nums = default;
        }

        /// <summary>
        /// Start reading another path (reusing the buffer)
        /// </summary>
        public void Reset(ReadOnlySpan<Char> path)
        {
            Path = path;
            Pos = 0;
            Cur = (Char)0;
            Nums = default;
        }

        /// <summary>
        /// Must be called when done (returns the buffer)
        /// </summary>
        public void Dispose()
        {
            var b = Buf;
            if (b != null)
            {
                Buf = null;
                ArrayPool<Double>.Shared.Return(b);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Grow()
        {
            var b = Buf;
            var n = ArrayPool<Double>.Shared.Rent(b.Length * 2);
            b.AsSpan().CopyTo(n);
            Buf = n;
            ArrayPool<Double>.Shared.Return(b);
        }

        /// <summary>
        /// Read the next command
        /// </summary>
        /// <param name="code">The command letter (any letter except 'e' and 'E', unknown commands are returned too)</param>
        /// <returns>False if there are no more commands</returns>
        /// <exception cref="FormatException">The path contains an invalid char or number</exception>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public bool Read(out Char code)
        {
            var path = Path;
            var l = path.Length;
            int i = Pos;
            int count = 0;
            var buf = Buf;
            var cur = Cur;
            while (i < l)
            {
                Char c = path[i];
                //  Separators: any white space and ','
                if ((c == ' ') || (c == ','))
                {
                    ++i;
                    continue;
                }
                //  Numbers
                if (((uint)(c - '0') > 9u) && (c != '-') && (c != '.') && (c != '+'))
                {
                    if (Char.IsWhiteSpace(c))
                    {
                        ++i;
                        continue;
                    }
                    //  Commands (an 'e' / 'E' is only valid as an exponent)
                    if (Char.IsLetter(c) && ((c | 0x20) != 'e'))
                    {
                        ++i;
                        var prev = cur;
                        cur = c;
                        if (prev != 0)
                        {
                            Pos = i;
                            Cur = cur;
                            Nums = buf.AsSpan(0, count);
                            code = prev;
                            return true;
                        }
                        //  Numbers before the first command are ignored
                        count = 0;
                        continue;
                    }
                }
                if (count >= buf.Length)
                {
                    Grow();
                    buf = Buf;
                }
                //  The large-arc-flag and sweep-flag of an arc are single chars, they don't need a separator ("0110 10")
                if (((c == '0') || (c == '1')) && ((cur | 0x20) == 'a'))
                {
                    var ai = count % 7;
                    if ((ai == 3) || (ai == 4))
                    {
                        buf[count++] = c - '0';
                        ++i;
                        continue;
                    }
                }
                //  A number: optional sign, digits, optional '.' + digits, optional exponent.
                //  A '.' after the decimals or a sign starts a new number ("1.5.5" is 1.5 and .5, "1-2" is 1 and -2)
                var start = i;
                bool neg = false;
                if ((c == '-') || (c == '+'))
                {
                    neg = c == '-';
                    ++i;
                }
                //  Up to 18 digits are accumulated exactly
                ulong m = 0;
                int digits = 0;
                int frac = 0;
                while (i < l)
                {
                    var dd = (uint)(path[i] - '0');
                    if (dd > 9u)
                        break;
                    if (digits < 18)
                        m = m * 10 + dd;
                    ++digits;
                    ++i;
                }
                if ((i < l) && (path[i] == '.'))
                {
                    ++i;
                    while (i < l)
                    {
                        var dd = (uint)(path[i] - '0');
                        if (dd > 9u)
                            break;
                        if (digits < 18)
                            m = m * 10 + dd;
                        ++digits;
                        ++frac;
                        ++i;
                    }
                }
                bool simple = true;
                if ((i < l) && ((path[i] | 0x20) == 'e'))
                {
                    var e = i + 1;
                    if ((e < l) && ((path[e] == '-') || (path[e] == '+')))
                        ++e;
                    if ((e < l) && Char.IsAsciiDigit(path[e]))
                    {
                        simple = false;
                        i = e + 1;
                        while ((i < l) && Char.IsAsciiDigit(path[i]))
                            ++i;
                    }
                }
                if (i == start)
                    throw new FormatException("Invalid char '" + c + "' at position " + i.ToString(CultureInfo.InvariantCulture) + " in the path");
                double num;
                //  An integer below 2^53 divided by a power of ten (at most 10^22) is correctly rounded, so this is the same value as double.Parse gives
                if (simple && (digits > 0) && (digits <= 15))
                {
                    num = m;
                    if (frac > 0)
                        num /= Pow10[frac];
                    if (neg)
                        num = -num;
                }
                else
                {
                    if (!double.TryParse(path.Slice(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out num))
                        throw new FormatException("Invalid number \"" + path.Slice(start, i - start).ToString() + "\" at position " + start.ToString(CultureInfo.InvariantCulture) + " in the path");
                }
                buf[count++] = num;
            }
            Pos = i;
            if (cur != 0)
            {
                Cur = (Char)0;
                Nums = buf.AsSpan(0, count);
                code = cur;
                return true;
            }
            Nums = default;
            code = (Char)0;
            return false;
        }

        static readonly double[] Pow10 = [1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15];
    }


    /// <summary>
    /// Receives the points of a path, see <see cref="SvgPathTracker.Apply{T}(ref T, char, ReadOnlySpan{double})"/>
    /// </summary>
    internal interface ISvgPointSink
    {
        void Point(double x, double y);
    }

    /// <summary>
    /// A sink that ignores the points
    /// </summary>
    internal struct SvgNoPoints : ISvgPointSink
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Point(double x, double y)
        {
        }
    }

    /// <summary>
    /// A sink that calls a delegate
    /// </summary>
    internal struct SvgDelegatePoints : ISvgPointSink
    {
        public Action<double, double> OnPoint;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Point(double x, double y) => OnPoint(x, y);
    }

    /// <summary>
    /// A sink that updates the bounds of a <see cref="SvgMinMaxState"/>
    /// </summary>
    internal struct SvgMinMaxPoints : ISvgPointSink
    {
        public SvgMinMaxState State;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Point(double x, double y)
        {
            var s = State;
            if (x < s.MinX)
                s.MinX = x;
            if (x > s.MaxX)
                s.MaxX = x;
            if (y < s.MinY)
                s.MinY = y;
            if (y > s.MaxY)
                s.MaxY = y;
        }
    }

    /// <summary>
    /// Tracks the current point (and the start of the current sub path) of a path while its commands are applied
    /// </summary>
    internal struct SvgPathTracker
    {
        /// <summary>
        /// The current point
        /// </summary>
        public double X, Y;

        /// <summary>
        /// The start of the current sub path (a close path command moves the current point here)
        /// </summary>
        public double SX, SY;

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ThrowTooFew()
            => throw new ArgumentOutOfRangeException("index", "Index was out of range. Must be non-negative and less than the size of the collection.");

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static double At(ReadOnlySpan<double> nums, int i)
        {
            if ((uint)i >= (uint)nums.Length)
                ThrowTooFew();
            return nums[i];
        }

        /// <summary>
        /// Apply a command: update the current point and report all points of the command (the absolute coordinates of every end point and of the explicit control points of C, S and Q)
        /// </summary>
        /// <typeparam name="T">The type of the point sink</typeparam>
        /// <param name="sink">Receives the points</param>
        /// <param name="c">The command</param>
        /// <param name="nums">The numbers of the command</param>
        /// <exception cref="FormatException">The command isn't supported</exception>
        /// <exception cref="ArgumentOutOfRangeException">The command has too few numbers</exception>
        public void Apply<T>(ref T sink, Char c, ReadOnlySpan<double> nums) where T : struct, ISvgPointSink
        {
            var nl = nums.Length;
            var x = X;
            var y = Y;
            switch (c)
            {
                case 'm':
                    for (int i = 0; i < nl; i += 2)
                    {
                        x += nums[i];
                        y += At(nums, i + 1);
                        if (i == 0)
                        {
                            SX = x;
                            SY = y;
                        }
                        sink.Point(x, y);
                    }
                    break;
                case 'M':
                    for (int i = 0; i < nl; i += 2)
                    {
                        x = nums[i];
                        y = At(nums, i + 1);
                        if (i == 0)
                        {
                            SX = x;
                            SY = y;
                        }
                        sink.Point(x, y);
                    }
                    break;
                case 'L':
                case 'T':
                    for (int i = 0; i < nl; i += 2)
                    {
                        x = nums[i];
                        y = At(nums, i + 1);
                        sink.Point(x, y);
                    }
                    break;
                case 'l':
                case 't':
                    for (int i = 0; i < nl; i += 2)
                    {
                        x += nums[i];
                        y += At(nums, i + 1);
                        sink.Point(x, y);
                    }
                    break;
                case 'H':
                    for (int i = 0; i < nl; ++i)
                    {
                        x = nums[i];
                        sink.Point(x, y);
                    }
                    break;
                case 'h':
                    for (int i = 0; i < nl; ++i)
                    {
                        x += nums[i];
                        sink.Point(x, y);
                    }
                    break;
                case 'V':
                    for (int i = 0; i < nl; ++i)
                    {
                        y = nums[i];
                        sink.Point(x, y);
                    }
                    break;
                case 'v':
                    for (int i = 0; i < nl; ++i)
                    {
                        y += nums[i];
                        sink.Point(x, y);
                    }
                    break;
                case 'C':
                    for (int i = 0; i < nl; i += 6)
                    {
                        sink.Point(nums[i], At(nums, i + 1));
                        sink.Point(At(nums, i + 2), At(nums, i + 3));
                        x = At(nums, i + 4);
                        y = At(nums, i + 5);
                        sink.Point(x, y);
                    }
                    break;
                case 'c':
                    for (int i = 0; i < nl; i += 6)
                    {
                        sink.Point(x + nums[i], y + At(nums, i + 1));
                        sink.Point(x + At(nums, i + 2), y + At(nums, i + 3));
                        x += At(nums, i + 4);
                        y += At(nums, i + 5);
                        sink.Point(x, y);
                    }
                    break;
                case 'S':
                case 'Q':
                    for (int i = 0; i < nl; i += 4)
                    {
                        sink.Point(nums[i], At(nums, i + 1));
                        x = At(nums, i + 2);
                        y = At(nums, i + 3);
                        sink.Point(x, y);
                    }
                    break;
                case 's':
                case 'q':
                    for (int i = 0; i < nl; i += 4)
                    {
                        sink.Point(x + nums[i], y + At(nums, i + 1));
                        x += At(nums, i + 2);
                        y += At(nums, i + 3);
                        sink.Point(x, y);
                    }
                    break;
                case 'A':
                    for (int i = 0; i < nl; i += 7)
                    {
                        x = At(nums, i + 5);
                        y = At(nums, i + 6);
                        sink.Point(x, y);
                    }
                    break;
                case 'a':
                    for (int i = 0; i < nl; i += 7)
                    {
                        x += At(nums, i + 5);
                        y += At(nums, i + 6);
                        sink.Point(x, y);
                    }
                    break;
                case 'z':
                case 'Z':
                    x = SX;
                    y = SY;
                    break;
                default:
                    throw new FormatException("Path command '" + c + "' not understood!");
            }
            X = x;
            Y = y;
        }
    }


    /// <summary>
    /// Builds a text in a pooled buffer (no heap allocations until <see cref="ToString"/>), with fast number formatting
    /// </summary>
    internal ref struct SvgTextBuilder
    {
        Char[] Buf;
        int Len;

        public SvgTextBuilder(int capacity)
        {
            Buf = ArrayPool<Char>.Shared.Rent(Math.Max(capacity, 64));
            Len = 0;
        }

        /// <summary>
        /// Must be called when done (returns the buffer)
        /// </summary>
        public void Dispose()
        {
            var b = Buf;
            if (b != null)
            {
                Buf = null;
                ArrayPool<Char>.Shared.Return(b);
            }
        }

        /// <summary>
        /// The number of chars, can be set to a smaller value to remove chars from the end
        /// </summary>
        public int Length
        {
            readonly get => Len;
            set => Len = value;
        }

        public void Clear() => Len = 0;

        /// <summary>
        /// The last char (the builder may not be empty)
        /// </summary>
        public Char Last => Buf[Len - 1];

        public ReadOnlySpan<Char> AsSpan() => Buf.AsSpan(0, Len);

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Grow(int extra)
        {
            var b = Buf;
            var n = ArrayPool<Char>.Shared.Rent(Math.Max(b.Length * 2, Len + extra));
            b.AsSpan(0, Len).CopyTo(n);
            Buf = n;
            ArrayPool<Char>.Shared.Return(b);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Append(Char c)
        {
            var l = Len;
            if (l >= Buf.Length)
                Grow(1);
            Buf[l] = c;
            Len = l + 1;
        }

        public void Append(scoped ReadOnlySpan<Char> s)
        {
            var l = Len;
            if ((Buf.Length - l) < s.Length)
                Grow(s.Length);
            s.CopyTo(Buf.AsSpan(l));
            Len = l + s.Length;
        }

        public void Append(String s) => Append(s.AsSpan());

        /// <summary>
        /// Append a number, the same text as value.ToString("0.###", invariant) with <paramref name="maxDecimals"/> '#'
        /// </summary>
        public void Append(double value, int maxDecimals)
        {
            var l = Len;
            if ((Buf.Length - l) < DecimalFormat.MaxChars)
                Grow(DecimalFormat.MaxChars);
            if (DecimalFormat.TryFormat(Buf.AsSpan(l), out var w, value, maxDecimals))
            {
                Len = l + w;
                return;
            }
            Append(value.ToString(DecimalFormat.GetFormatString(maxDecimals), CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Append a char and a point: the same text as Append(before), Append(x, maxDecimals), Append(' '), Append(y, maxDecimals)
        /// (one check of the buffer and one call for all of it)
        /// </summary>
        public void AppendPoint(Char before, double x, double y, int maxDecimals)
        {
            const int need = 2 * DecimalFormat.MaxChars + 2;
            var l = Len;
            if ((Buf.Length - l) < need)
                Grow(need);
            var buf = Buf;
            buf[l] = before;
            ++l;
            if (DecimalFormat.TryFormat(buf.AsSpan(l, DecimalFormat.MaxChars), out var w, x, maxDecimals))
            {
                l += w;
                buf[l] = ' ';
                ++l;
                if (DecimalFormat.TryFormat(buf.AsSpan(l, DecimalFormat.MaxChars), out w, y, maxDecimals))
                {
                    Len = l + w;
                    return;
                }
                Len = l;
                Append(y, maxDecimals);
                return;
            }
            Len = l;
            Append(x, maxDecimals);
            Append(' ');
            Append(y, maxDecimals);
        }

        /// <summary>
        /// Append an integer (invariant)
        /// </summary>
        public void Append(int value)
        {
            var l = Len;
            if ((Buf.Length - l) < 12)
                Grow(12);
            value.TryFormat(Buf.AsSpan(l), out var w, default, CultureInfo.InvariantCulture);
            Len = l + w;
        }

        public override String ToString() => new String(Buf, 0, Len);

        /// <summary>
        /// Get the text and return the buffer
        /// </summary>
        public String ToStringAndDispose()
        {
            var s = new String(Buf, 0, Len);
            Dispose();
            return s;
        }
    }

}
