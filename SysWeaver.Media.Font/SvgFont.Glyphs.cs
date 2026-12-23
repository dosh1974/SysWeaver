using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using WaterTrans.GlyphLoader.Geometry;

namespace SysWeaver.Media
{
    /// <summary>
    /// The outline and metrics of a glyph, see <see cref="SvgFont.TryGetGlyph(out SvgFontGlyph, Char, double, double, double, int)"/>.
    /// All values are in output units (the em size passed to <see cref="SvgFont.TryGetGlyph(out SvgFontGlyph, Char, double, double, double, int)"/>), y grows downwards.
    /// </summary>
    public sealed class SvgFontGlyph
    {
        public override string ToString() => String.Concat('\'', Char, "' advance ", Advance.ToString("0.##", CultureInfo.InvariantCulture), Path == null ? " (no outline)" : "");

        internal SvgFontGlyph(int c, String path, double advance, double minX, double minY, double maxX, double maxY)
        {
            CodePoint = c;
            Char = c <= Char.MaxValue ? (Char)c : '\uFFFD';
            Path = path;
            Advance = advance;
            MinX = minX;
            MinY = minY;
            MaxX = maxX;
            MaxY = maxY;
        }

        /// <summary>
        /// The character, U+FFFD for one outside the Basic Multilingual Plane (see <see cref="CodePoint"/>)
        /// </summary>
        public readonly Char Char;

        /// <summary>
        /// The unicode code point of the character
        /// </summary>
        public readonly int CodePoint;

        /// <summary>
        /// The svg path data of the outline (absolute coordinates, the pen position on the baseline is at the requested origin), null if the glyph has no outline (ex: a space)
        /// </summary>
        public readonly String Path;

        /// <summary>
        /// The horizontal advance (the distance to the pen position of the next glyph, without kerning)
        /// </summary>
        public readonly double Advance;

        /// <summary>
        /// The bounds of the outline (including curve control points, so it may be slightly larger than the drawn shape), all zero if there is no outline
        /// </summary>
        public readonly double MinX, MinY, MaxX, MaxY;
    }

    public sealed partial class SvgFont
    {
        /// <summary>
        /// The distance from the top of the line to the baseline (ascent) for a font size
        /// </summary>
        /// <param name="size">The font size (em size in output units)</param>
        /// <returns>The ascent in output units</returns>
        public double GetAscent(double size) => TF.Baseline * size;

        /// <summary>
        /// The line height (ascent + descent) for a font size
        /// </summary>
        /// <param name="size">The font size (em size in output units)</param>
        /// <returns>The line height in output units</returns>
        public double GetLineHeight(double size) => TF.Height * size;

        /// <summary>
        /// Check if the font has a glyph for a character
        /// </summary>
        /// <param name="c">The character</param>
        /// <returns>True if the font has a glyph for the character</returns>
        public bool HasGlyph(Char c) => TF.CharacterToGlyphMap.ContainsKey(c);

        /// <summary>
        /// Get the outline and metrics of a glyph
        /// </summary>
        /// <param name="glyph">The glyph, null if the font doesn't have a glyph for the character</param>
        /// <param name="c">The character</param>
        /// <param name="size">The font size (em size in output units)</param>
        /// <param name="x">The x position of the pen (the origin of the glyph)</param>
        /// <param name="y">The y position of the baseline</param>
        /// <param name="maxDecimals">The maximum number of decimals in the path coordinates</param>
        /// <returns>True if the font has a glyph for the character</returns>
        public bool TryGetGlyph(out SvgFontGlyph glyph, Char c, double size, double x = 0, double y = 0, int maxDecimals = 3)
            => TryGetGlyph(out glyph, (int)c, size, x, y, maxDecimals);

        /// <summary>
        /// Get the outline and metrics of the glyph of a unicode code point (hieroglyphs, cuneiform and emoji are outside the range of a Char)
        /// </summary>
        /// <param name="glyph">The glyph, null if the font doesn't have a glyph for the code point</param>
        /// <param name="c">The code point</param>
        /// <param name="size">The font size (em size in output units)</param>
        /// <param name="x">The x position of the pen (the origin of the glyph)</param>
        /// <param name="y">The y position of the baseline</param>
        /// <param name="maxDecimals">The maximum number of decimals in the path coordinates</param>
        /// <returns>True if the font has a glyph for the code point</returns>
        public bool TryGetGlyph(out SvgFontGlyph glyph, int c, double size, double x = 0, double y = 0, int maxDecimals = 3)
        {
            var tf = TF;
            if (!tf.CharacterToGlyphMap.TryGetValue(c, out var glyphIndex))
            {
                glyph = null;
                return false;
            }
            var geometry = tf.GetGlyphOutline(glyphIndex, size);
            var advance = tf.AdvanceWidths[glyphIndex] * size;
            var figs = geometry.Figures;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            var sb = PathBuilder ??= new StringBuilder(1024);
            sb.Clear();
            var fmt = DecimalFormats[Math.Clamp(maxDecimals, 0, 15)];
            var inv = CultureInfo.InvariantCulture;
            void Add(Point p)
            {
                var px = p.X + x;
                var py = p.Y + y;
                minX = Math.Min(minX, px);
                minY = Math.Min(minY, py);
                maxX = Math.Max(maxX, px);
                maxY = Math.Max(maxY, py);
                Span<Char> t = stackalloc Char[64];
                if (px.TryFormat(t, out var l, fmt, inv))
                    sb.Append(t.Slice(0, l));
                else
                    sb.Append(px.ToString(fmt, inv));
                sb.Append(' ');
                if (py.TryFormat(t, out l, fmt, inv))
                    sb.Append(t.Slice(0, l));
                else
                    sb.Append(py.ToString(fmt, inv));
                sb.Append(' ');
            }
            foreach (var f in figs)
            {
                sb.Append('M');
                Add(f.StartPoint);
                foreach (var s in f.Segments)
                {
                    switch (s)
                    {
                        case LineSegment l:
                            sb.Append('L');
                            Add(l.Point);
                            break;
                        case QuadraticBezierSegment q:
                            sb.Append('Q');
                            Add(q.Point1);
                            Add(q.Point2);
                            break;
                        case BezierSegment b:
                            sb.Append('C');
                            Add(b.Point1);
                            Add(b.Point2);
                            Add(b.Point3);
                            break;
                    }
                }
                if (f.IsClosed)
                    sb.Append('Z');
            }
            if (minX > maxX)
            {
                glyph = new SvgFontGlyph(c, null, advance, 0, 0, 0, 0);
                return true;
            }
            var len = sb.Length;
            while ((len > 0) && (sb[len - 1] == ' '))
                --len;
            glyph = new SvgFontGlyph(c, sb.ToString(0, len), advance, minX, minY, maxX, maxY);
            if (sb.Capacity > 65536)
                PathBuilder = null;
            return true;
        }

        /// <summary>
        /// Reused (per thread) to build glyph paths
        /// </summary>
        [ThreadStatic]
        static StringBuilder PathBuilder;

        /// <summary>
        /// Number format strings with up to N decimals ("0", "0.#", "0.##" ...)
        /// </summary>
        static readonly String[] DecimalFormats = CreateDecimalFormats();

        static String[] CreateDecimalFormats()
        {
            var f = new String[16];
            f[0] = "0";
            for (int i = 1; i < 16; ++i)
                f[i] = "0." + new String('#', i);
            return f;
        }

        /// <summary>
        /// Get the kerning (pair adjustments of the OpenType "kern" feature, or of the legacy kern table) between the characters of a set.
        /// The adjustment is added to the advance of the first character when it's followed by the second character.
        /// </summary>
        /// <param name="chars">The characters to get kerning pairs for</param>
        /// <param name="size">The font size (em size in output units)</param>
        /// <returns>The non zero adjustments keyed by (first, second) character</returns>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public IReadOnlyDictionary<(Char First, Char Second), double> GetKerning(IEnumerable<Char> chars, double size)
        {
            var map = TF.CharacterToGlyphMap;
            //  The characters of every glyph (almost always one)
            var glyphToChars = new Dictionary<ushort, (Char First, List<Char> More)>();
            foreach (var c in chars)
            {
                if (!map.TryGetValue(c, out var gi))
                    continue;
                if (!glyphToChars.TryGetValue(gi, out var l))
                {
                    glyphToChars.Add(gi, (c, null));
                    continue;
                }
                if ((l.First == c) || (l.More?.Contains(c) ?? false))
                    continue;
                l.More ??= new List<Char>(1);
                l.More.Add(c);
                glyphToChars[gi] = l;
            }
            var res = new Dictionary<(Char, Char), double>();
            if (glyphToChars.Count == 0)
                return res;
            foreach (var pair in OpenTypeKerning.Read(Data, new HashSet<ushort>(glyphToChars.Keys)))
            {
                var amount = pair.Value * size;
                var fl = glyphToChars[pair.Key.First];
                var sl = glyphToChars[pair.Key.Second];
                if ((fl.More == null) && (sl.More == null))
                {
                    res.TryAdd((fl.First, sl.First), amount);
                    continue;
                }
                foreach (var f in Chars(fl))
                    foreach (var s in Chars(sl))
                        res.TryAdd((f, s), amount);
            }
            return res;
        }

        static IEnumerable<Char> Chars((Char First, List<Char> More) c)
        {
            yield return c.First;
            if (c.More != null)
                foreach (var x in c.More)
                    yield return x;
        }

    }
}
