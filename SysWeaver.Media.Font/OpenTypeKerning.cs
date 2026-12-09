using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace SysWeaver.Media
{
    /// <summary>
    /// Reads the kerning of an OpenType / TrueType font file: the pair adjustments (x advance of the first glyph) of the GPOS "kern" feature
    /// (pair positioning formats 1 and 2, also inside extension lookups), and the legacy "kern" table (format 0) for pairs GPOS doesn't have.
    /// Only the pairs between a given set of glyphs are read (class based pairs would otherwise be every glyph of a class against every glyph of another)
    /// </summary>
    static class OpenTypeKerning
    {
        /// <summary>
        /// The kerning pairs between some glyphs
        /// </summary>
        /// <param name="font">The font file data (a TrueType collection uses its first font)</param>
        /// <param name="glyphs">The glyphs to get the pairs of (both glyphs of a pair must be in it)</param>
        /// <returns>The non zero adjustments in em units (font units / units per em), keyed by (first glyph, second glyph)</returns>
        public static Dictionary<(ushort First, ushort Second), double> Read(ReadOnlySpan<byte> font, IReadOnlySet<ushort> glyphs)
        {
            var res = new Dictionary<(ushort, ushort), double>();
            if ((font.Length < 12) || (glyphs.Count == 0))
                return res;
            int dir = 0;
            if (U32(font, 0) == 0x74746366)    // "ttcf"
                dir = (int)U32(font, 12);
            int head = Table(font, dir, "head"), gpos = Table(font, dir, "GPOS"), kern = Table(font, dir, "kern");
            if (head < 0)
                return res;
            double upm = U16(font, head + 18);
            if (!(upm > 0))
                return res;
            //  Pairs that a subtable decided (also with 0): later subtables and the kern table don't change them
            var decided = new Dictionary<(ushort, ushort), int>();
            if (gpos >= 0)
                try
                {
                    Gpos(font, gpos, glyphs, decided);
                }
                catch (IndexOutOfRangeException)
                {
                }
                catch (ArgumentOutOfRangeException)
                {
                }
            if (kern >= 0)
                try
                {
                    Kern(font, kern, glyphs, decided);
                }
                catch (IndexOutOfRangeException)
                {
                }
                catch (ArgumentOutOfRangeException)
                {
                }
            foreach (var kv in decided)
                if (kv.Value != 0)
                    res[kv.Key] = kv.Value / upm;
            return res;
        }

        static ushort U16(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt16BigEndian(d.Slice(o, 2));
        static short S16(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadInt16BigEndian(d.Slice(o, 2));
        static uint U32(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt32BigEndian(d.Slice(o, 4));

        /// <summary>
        /// The offset of a table, -1 if missing
        /// </summary>
        static int Table(ReadOnlySpan<byte> d, int dir, String tag)
        {
            uint t = ((uint)tag[0] << 24) | ((uint)tag[1] << 16) | ((uint)tag[2] << 8) | tag[3];
            int n = U16(d, dir + 4);
            for (int i = 0; i < n; ++i)
            {
                var r = dir + 12 + i * 16;
                if (U32(d, r) == t)
                    return (int)U32(d, r + 8);
            }
            return -1;
        }

        static void Gpos(ReadOnlySpan<byte> d, int gpos, IReadOnlySet<ushort> glyphs, Dictionary<(ushort, ushort), int> decided)
        {
            int features = gpos + U16(d, gpos + 6), lookups = gpos + U16(d, gpos + 8);
            //  The lookups of every "kern" feature (of any script and language), applied in lookup list order
            var used = new SortedSet<int>();
            int fc = U16(d, features);
            for (int i = 0; i < fc; ++i)
            {
                var r = features + 2 + i * 6;
                if (U32(d, r) != 0x6B65726E)    // "kern"
                    continue;
                var f = features + U16(d, r + 4);
                int lc = U16(d, f + 2);
                for (int k = 0; k < lc; ++k)
                    used.Add(U16(d, f + 4 + k * 2));
            }
            int lookupCount = U16(d, lookups);
            foreach (var li in used)
            {
                if (li >= lookupCount)
                    continue;
                var l = lookups + U16(d, lookups + 2 + li * 2);
                int type = U16(d, l), sc = U16(d, l + 4);
                for (int s = 0; s < sc; ++s)
                {
                    var st = l + U16(d, l + 6 + s * 2);
                    var stType = type;
                    if (type == 9)
                    {
                        //  Extension: the real type and a 32 bit offset
                        stType = U16(d, st + 2);
                        st += (int)U32(d, st + 4);
                    }
                    if (stType == 2)
                        PairPos(d, st, glyphs, decided);
                }
            }
        }

        /// <summary>
        /// The x advance in a value record, 0 if it has none
        /// </summary>
        static int XAdvance(ReadOnlySpan<byte> d, int o, int format) => (format & 4) == 0 ? 0 : S16(d, o + 2 * System.Numerics.BitOperations.PopCount((uint)(format & 3)));

        static int ValueSize(int format) => 2 * System.Numerics.BitOperations.PopCount((uint)(format & 0xff));

        static void PairPos(ReadOnlySpan<byte> d, int st, IReadOnlySet<ushort> glyphs, Dictionary<(ushort, ushort), int> decided)
        {
            int format = U16(d, st), coverage = st + U16(d, st + 2), vf1 = U16(d, st + 4), vf2 = U16(d, st + 6);
            int s1 = ValueSize(vf1), s2 = ValueSize(vf2);
            //  The covered glyphs of the set with their coverage index
            var firsts = new List<(ushort Glyph, int Index)>();
            Coverage(d, coverage, glyphs, firsts);
            if (firsts.Count == 0)
                return;
            if (format == 1)
            {
                int setCount = U16(d, st + 8);
                foreach (var (g, ci) in firsts)
                {
                    if (ci >= setCount)
                        continue;
                    var ps = st + U16(d, st + 10 + ci * 2);
                    int n = U16(d, ps), rs = 2 + s1 + s2;
                    for (int i = 0; i < n; ++i)
                    {
                        var r = ps + 2 + i * rs;
                        var second = U16(d, r);
                        if (glyphs.Contains(second))
                            decided.TryAdd((g, second), XAdvance(d, r + 2, vf1));
                    }
                }
            }
            else if (format == 2)
            {
                int cd1 = st + U16(d, st + 8), cd2 = st + U16(d, st + 10), c1n = U16(d, st + 12), c2n = U16(d, st + 14), rs = s1 + s2;
                //  The class of every glyph of the set as a second glyph (glyphs not in the class definition are class 0)
                var seconds = new List<(ushort Glyph, int Class)>();
                foreach (var g in glyphs)
                    seconds.Add((g, ClassOf(d, cd2, g)));
                foreach (var (g, _) in firsts)
                {
                    var c1 = ClassOf(d, cd1, g);
                    if (c1 >= c1n)
                        continue;
                    var row = st + 16 + c1 * c2n * rs;
                    foreach (var (sg, c2) in seconds)
                        if (c2 < c2n)
                            decided.TryAdd((g, sg), XAdvance(d, row + c2 * rs, vf1));
                }
            }
        }

        static void Coverage(ReadOnlySpan<byte> d, int c, IReadOnlySet<ushort> glyphs, List<(ushort, int)> res)
        {
            int format = U16(d, c);
            if (format == 1)
            {
                int n = U16(d, c + 2);
                for (int i = 0; i < n; ++i)
                {
                    var g = U16(d, c + 4 + i * 2);
                    if (glyphs.Contains(g))
                        res.Add((g, i));
                }
            }
            else if (format == 2)
            {
                int n = U16(d, c + 2);
                for (int i = 0; i < n; ++i)
                {
                    var r = c + 4 + i * 6;
                    int start = U16(d, r), end = U16(d, r + 2), index = U16(d, r + 4);
                    if (end - start + 1 > glyphs.Count)
                    {
                        foreach (var g in glyphs)
                            if ((g >= start) && (g <= end))
                                res.Add((g, index + g - start));
                    }
                    else
                        for (int g = start; g <= end; ++g)
                            if (glyphs.Contains((ushort)g))
                                res.Add(((ushort)g, index + g - start));
                }
            }
        }

        static int ClassOf(ReadOnlySpan<byte> d, int c, ushort g)
        {
            int format = U16(d, c);
            if (format == 1)
            {
                int start = U16(d, c + 2), n = U16(d, c + 4);
                return (g >= start) && (g < start + n) ? U16(d, c + 6 + (g - start) * 2) : 0;
            }
            if (format == 2)
            {
                //  Ranges sorted by start glyph: a binary search
                int n = U16(d, c + 2), lo = 0, hi = n - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1, r = c + 4 + mid * 6;
                    if (g < U16(d, r))
                        hi = mid - 1;
                    else if (g > U16(d, r + 2))
                        lo = mid + 1;
                    else
                        return U16(d, r + 4);
                }
            }
            return 0;
        }

        /// <summary>
        /// The legacy kern table: horizontal format 0 subtables (the Windows version, version 0)
        /// </summary>
        static void Kern(ReadOnlySpan<byte> d, int kern, IReadOnlySet<ushort> glyphs, Dictionary<(ushort, ushort), int> decided)
        {
            if (U16(d, kern) != 0)
                return;
            int n = U16(d, kern + 2), o = kern + 4;
            for (int t = 0; t < n; ++t)
            {
                int length = U16(d, o + 2), coverage = U16(d, o + 4);
                //  Horizontal, not minimum, not cross stream, format 0
                if (((coverage & 0x7) == 1) && ((coverage >> 8) == 0))
                {
                    int pairs = U16(d, o + 6);
                    for (int i = 0; i < pairs; ++i)
                    {
                        var r = o + 14 + i * 6;
                        ushort a = U16(d, r), b = U16(d, r + 2);
                        if (glyphs.Contains(a) && glyphs.Contains(b))
                            decided.TryAdd((a, b), S16(d, r + 4));
                    }
                }
                o += length;
            }
        }
    }
}
