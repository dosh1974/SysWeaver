using System;
using System.Collections.Concurrent;
using WaterTrans.GlyphLoader.Geometry;

namespace SysWeaver.Media
{
    /// <summary>
    /// The outline of a glyph at a font size as flat data (immutable, shared), see <see cref="SvgFont.GetOutline(ushort, double)"/>
    /// </summary>
    internal sealed class SvgGlyphOutline
    {
        internal SvgGlyphOutline(Byte[] cmds, double[] pts, double advance, PathGeometry fallback)
        {
            Cmds = cmds;
            Pts = pts;
            Advance = advance;
            Fallback = fallback;
        }

        /// <summary>
        /// The commands in path order: 'M' (start of a figure, 1 point), 'L' (1 point), 'Q' (2 points), 'C' (3 points) and 'z' (end of a figure, no points)
        /// </summary>
        public readonly Byte[] Cmds;

        /// <summary>
        /// The x and y coordinates of all points in command order (at the font size, the pen position is at 0, 0 and y grows downwards)
        /// </summary>
        public readonly double[] Pts;

        /// <summary>
        /// The horizontal advance at the font size
        /// </summary>
        public readonly double Advance;

        /// <summary>
        /// The geometry, only set if it contains a segment type that the flat data can't describe (then <see cref="Cmds"/> and <see cref="Pts"/> are empty)
        /// </summary>
        public readonly PathGeometry Fallback;

        /// <summary>
        /// True if the glyph has no outline (ex: a space)
        /// </summary>
        public bool IsEmpty => (Cmds.Length == 0) && (Fallback == null);
    }

    public sealed partial class SvgFont
    {
        /// <summary>
        /// The glyph outlines that have been used, per glyph index and font size (the same values as the font reader computes, it re-creates the outline on every call)
        /// </summary>
        readonly ConcurrentDictionary<(ushort, double), SvgGlyphOutline> Outlines = new ConcurrentDictionary<(ushort, double), SvgGlyphOutline>();

        /// <summary>
        /// The most cached outlines per font, the cache is cleared when it's full (text is normally rendered using a few sizes)
        /// </summary>
        const int MaxOutlines = 4096;

        /// <summary>
        /// Get the (cached) outline of a glyph
        /// </summary>
        /// <param name="glyphIndex">The glyph index (from the character map of the font)</param>
        /// <param name="size">The font size (em size in output units)</param>
        /// <returns>The outline</returns>
        internal SvgGlyphOutline GetOutline(ushort glyphIndex, double size)
        {
            var c = Outlines;
            var key = (glyphIndex, size);
            if (c.TryGetValue(key, out var o))
                return o;
            o = CreateOutline(glyphIndex, size);
            if (c.Count >= MaxOutlines)
                c.Clear();
            c.TryAdd(key, o);
            return o;
        }

        /// <summary>
        /// Check if a character has a glyph with an outline (false for missing characters and characters without a shape, ex: a space)
        /// </summary>
        /// <param name="c">The character</param>
        /// <returns>True if the character produces an outline</returns>
        internal bool HasOutline(Char c)
        {
            var tf = TF;
            if (!tf.CharacterToGlyphMap.TryGetValue((int)c, out var glyphIndex))
                return false;
            return !GetOutline(glyphIndex, OutlineTestSize).IsEmpty;
        }

        /// <summary>
        /// The font size used to test if a glyph has an outline (the size the brand texts are shaped at, so the outlines are shared)
        /// </summary>
        internal const double OutlineTestSize = 100;

        SvgGlyphOutline CreateOutline(ushort glyphIndex, double size)
        {
            var tf = TF;
            var geometry = tf.GetGlyphOutline(glyphIndex, size);
            var advance = tf.AdvanceWidths[glyphIndex] * size;
            var figs = geometry.Figures;
            int nc = 0;
            int np = 0;
            foreach (var f in figs)
            {
                nc += 2;
                ++np;
                foreach (var s in f.Segments)
                {
                    ++nc;
                    switch (s)
                    {
                        case LineSegment:
                            ++np;
                            break;
                        case QuadraticBezierSegment:
                            np += 2;
                            break;
                        case BezierSegment:
                            np += 3;
                            break;
                        default:
                            return new SvgGlyphOutline([], [], advance, geometry);
                    }
                }
            }
            var cmds = new Byte[nc];
            var pts = new double[np * 2];
            int ci = 0;
            int pi = 0;
            foreach (var f in figs)
            {
                cmds[ci++] = (Byte)'M';
                var p = f.StartPoint;
                pts[pi++] = p.X;
                pts[pi++] = p.Y;
                foreach (var s in f.Segments)
                {
                    switch (s)
                    {
                        case LineSegment l:
                            cmds[ci++] = (Byte)'L';
                            p = l.Point;
                            pts[pi++] = p.X;
                            pts[pi++] = p.Y;
                            break;
                        case QuadraticBezierSegment q:
                            cmds[ci++] = (Byte)'Q';
                            p = q.Point1;
                            pts[pi++] = p.X;
                            pts[pi++] = p.Y;
                            p = q.Point2;
                            pts[pi++] = p.X;
                            pts[pi++] = p.Y;
                            break;
                        case BezierSegment b:
                            cmds[ci++] = (Byte)'C';
                            p = b.Point1;
                            pts[pi++] = p.X;
                            pts[pi++] = p.Y;
                            p = b.Point2;
                            pts[pi++] = p.X;
                            pts[pi++] = p.Y;
                            p = b.Point3;
                            pts[pi++] = p.X;
                            pts[pi++] = p.Y;
                            break;
                    }
                }
                cmds[ci++] = (Byte)'z';
            }
            return new SvgGlyphOutline(cmds, pts, advance, null);
        }
    }
}
