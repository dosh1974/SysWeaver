using System;
using System.Collections.Generic;
using System.IO;

namespace SysWeaver.Minifier.SvgPacking
{
    /// <summary>
    /// Re-layout of a stream of varints as byte planes (compresses better): a token per value (values below the limit as is, else the byte count of the rest),
    /// then the lowest byte of every value that has one, then the next byte, and so on
    /// </summary>
    static class Planes
    {
        /// <summary>
        /// The mode stored in the blob for streams in this layout
        /// </summary>
        public const int TokenMode = 2;

        /// <summary>
        /// Values below this are stored in the token
        /// </summary>
        const int TokenLimit = 0xF0;

        public static Byte[] ToPlanes(ReadOnlySpan<Byte> varints)
        {
            var vals = new List<ulong>();
            var s = new InStream(varints.ToArray(), 0, varints.Length);
            while (!s.AtEnd)
                vals.Add(s.VarU());
            var o = new OutStream();
            o.VarU((ulong)vals.Count);
            o.Byte(TokenLimit);
            const ulong lim = TokenLimit;
            var sizes = new int[vals.Count];
            int maxSize = 0;
            for (int i = 0; i < vals.Count; ++i)
            {
                var v = vals[i];
                if (v < lim)
                {
                    o.Byte((int)v);
                    continue;
                }
                v -= lim;
                vals[i] = v;
                int n = 1;
                while ((n < 8) && ((v >> (8 * n)) != 0))
                    ++n;
                sizes[i] = n;
                maxSize = Math.Max(maxSize, n);
                o.Byte(TokenLimit + n - 1);
            }
            for (int p = 0; p < maxSize; ++p)
            {
                for (int i = 0; i < vals.Count; ++i)
                {
                    if (sizes[i] > p)
                        o.Byte((int)(vals[i] >> (8 * p)));
                }
            }
            return o.Span.ToArray();
        }

        public static Byte[] FromPlanes(Byte[] data, int offset, int length)
        {
            var s = new InStream(data, offset, length);
            var count = s.Int();
            if (count > length)
                throw new InvalidDataException("Bad plane count");
            var lim = s.Byte();
            var sizes = new int[count];
            var vals = new ulong[count];
            int maxSize = 0;
            for (int i = 0; i < count; ++i)
            {
                var t = s.Byte();
                if (t < lim)
                {
                    vals[i] = (ulong)t;
                    continue;
                }
                var n = t - lim + 1;
                if (n > 8)
                    throw new InvalidDataException("Bad plane token");
                sizes[i] = n;
                maxSize = Math.Max(maxSize, n);
            }
            for (int p = 0; p < maxSize; ++p)
            {
                for (int i = 0; i < count; ++i)
                {
                    if (sizes[i] > p)
                        vals[i] |= (ulong)s.Byte() << (8 * p);
                }
            }
            var o = new OutStream();
            for (int i = 0; i < count; ++i)
                o.VarU(sizes[i] > 0 ? vals[i] + (ulong)lim : vals[i]);
            return o.Span.ToArray();
        }
    }
}
