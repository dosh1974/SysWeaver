using System.Globalization;
using System;
using System.IO;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SysWeaver.Media;


/// <summary>
/// A shaped line of text (glyph outlines at a fixed size), with the font metrics needed to place it using the cap height
/// (so that descenders, like the "y" in SysWeaver, don't change the size or position of the text).
/// The glyphs are kept as numbers (the same values as the glyph paths of <see cref="SvgPath.GetSvgTextPaths(string, SvgFont, double, int)"/> with 2 decimals),
/// text is only made when placed glyphs are appended to the output.
/// </summary>
sealed class BrandText
{
    const double Size = 100;

    /// <summary>
    /// The number of decimals of the shaped glyphs and of the placed glyphs
    /// </summary>
    const int Decimals = 2;

    /// <summary>
    /// The outline of every glyph (null if the glyphs are kept as text, see <see cref="Paths"/>)
    /// </summary>
    readonly SvgGlyphOutline[] Glyphs;

    /// <summary>
    /// The x and y coordinates of all glyphs (absolute coordinates at the shaping size, rounded to 2 decimals), in the order of the outline commands
    /// </summary>
    readonly double[] Pts;

    /// <summary>
    /// The index in <see cref="Pts"/> of the first coordinate of every glyph
    /// </summary>
    readonly int[] Starts;

    /// <summary>
    /// The glyph paths (absolute coordinates at the shaping size), only used when a glyph has a shape that can't be kept as numbers (else null)
    /// </summary>
    readonly List<String> Paths;

    /// <summary>
    /// The number of glyphs (with a shape)
    /// </summary>
    public readonly int Count;

    /// <summary>
    /// The index of the char in the text for each glyph, null if the mapping is unknown
    /// </summary>
    public readonly int[] CharIndex;

    /// <summary>
    /// The bounds of all glyphs
    /// </summary>
    public readonly SvgMinMaxState Bounds;

    /// <summary>
    /// The y position of the top of a capital letter ("H")
    /// </summary>
    public readonly double CapTop;

    /// <summary>
    /// The y position of the base line
    /// </summary>
    public readonly double Baseline;

    /// <summary>
    /// The cap height (Baseline - CapTop)
    /// </summary>
    public double CapHeight => Baseline - CapTop;

    /// <summary>
    /// The width of the text when the cap height is 1
    /// </summary>
    public double WidthPerCap => Bounds.Width / CapHeight;

    /// <summary>
    /// The depth of the descenders (below the base line) when the cap height is 1
    /// </summary>
    public double DescentPerCap => Math.Max(0, Bounds.MaxY - Baseline) / CapHeight;

    /// <summary>
    /// True if there are no glyphs
    /// </summary>
    public bool IsEmpty => Count == 0;

    /// <summary>
    /// The cap metrics of a font
    /// </summary>
    sealed class Cap
    {
        public double Top;
        public double Base;
    }

    static readonly ConditionalWeakTable<SvgFont, Cap> Caps = new ConditionalWeakTable<SvgFont, Cap>();

    static readonly ConditionalWeakTable<SvgFont, Cap>.CreateValueCallback CreateCap = static font =>
    {
        var h = SvgPath.GetMinMaxForPaths(SvgPath.GetSvgTextPaths("H", font, Size, Decimals));
        return new Cap
        {
            Top = h.MinY,
            Base = h.MaxY,
        };
    };

    public BrandText(String text, SvgFont font)
    {
        var tf = font?.TF;
        if (tf == null)
            throw new ArgumentNullException(nameof(font), "No font supplied!");
        var tl = text.Length;
        var map = tf.CharacterToGlyphMap;
        //  The outline of every char (null for chars that the font doesn't have)
        var outlines = new SvgGlyphOutline[tl];
        int count = 0;
        int numPts = 0;
        bool asText = false;
        for (int i = 0; i < tl; ++i)
        {
            if (!map.TryGetValue((int)text[i], out var glyphIndex))
                continue;
            var o = font.GetOutline(glyphIndex, Size);
            outlines[i] = o;
            if (o.Fallback != null)
            {
                asText = true;
                break;
            }
            var pl = o.Pts.Length;
            if (o.Cmds.Length > 0)
            {
                ++count;
                numPts += pl;
            }
        }
        var bounds = new SvgMinMaxState();
        if (asText)
        {
            //  A glyph with a shape that is only available as text
            var paths = SvgPath.GetSvgTextPaths(text, font, Size, Decimals);
            Paths = paths;
            Count = paths.Count;
            //  Glyphs without an outline (space, missing chars) don't produce a path, so map each path to a char
            var idx = new List<int>(tl);
            for (int i = 0; i < tl; ++i)
                if (HasGlyph(font, text[i]))
                    idx.Add(i);
            CharIndex = idx.Count == paths.Count ? idx.ToArray() : null;
            bounds = SvgPath.GetMinMaxForPaths(paths);
        }
        else
        {
            var glyphs = count == tl ? outlines : new SvgGlyphOutline[count];
            var starts = new int[count + 1];
            var pts = new double[numPts];
            var charIndex = new int[count];
            int numIndex = 0;
            int g = 0;
            int pi = 0;
            double x = 0;
            double y = 0;
            var oy = y + tf.Baseline * Size;
            double minX = bounds.MinX;
            double minY = bounds.MinY;
            double maxX = bounds.MaxX;
            double maxY = bounds.MaxY;
            for (int i = 0; i < tl; ++i)
            {
                var o = outlines[i];
                if (o == null)
                    continue;
                if (o.Cmds.Length > 0)
                {
                    glyphs[g] = o;
                    starts[g] = pi;
                    //  Chars without a visible glyph (white space) aren't mapped, as before
                    if (!Char.IsWhiteSpace(text[i]))
                        charIndex[numIndex++] = i;
                    ++g;
                    var src = o.Pts;
                    for (int k = 0; (k + 1) < src.Length; k += 2)
                    {
                        //  The same values as the glyph path text has (rounded by the font reader)
                        var px = DecimalFormat.Round(src[k] + x, Decimals);
                        var py = DecimalFormat.Round(src[k + 1] + oy, Decimals);
                        pts[pi] = px;
                        pts[pi + 1] = py;
                        pi += 2;
                        if (px < minX)
                            minX = px;
                        if (px > maxX)
                            maxX = px;
                        if (py < minY)
                            minY = py;
                        if (py > maxY)
                            maxY = py;
                    }
                }
                x += o.Advance;
            }
            starts[count] = pi;
            bounds.MinX = minX;
            bounds.MinY = minY;
            bounds.MaxX = maxX;
            bounds.MaxY = maxY;
            Glyphs = glyphs;
            Starts = starts;
            Pts = pts;
            Count = count;
            CharIndex = numIndex == count ? charIndex : null;
        }
        Bounds = bounds;
        var cap = Caps.GetValue(font, CreateCap);
        CapTop = cap.Top;
        Baseline = cap.Base;
    }

    /// <summary>
    /// Check if a font have a visible glyph for a char
    /// </summary>
    /// <param name="font">The font</param>
    /// <param name="c">The char</param>
    /// <returns>True if the char produces an outline</returns>
    public static bool HasGlyph(SvgFont font, Char c)
        => !Char.IsWhiteSpace(c) && font.HasOutline(c);

    /// <summary>
    /// Place the glyphs: scaled and translated
    /// </summary>
    /// <param name="capHeight">The cap height to use</param>
    /// <param name="left">The left position of the text (glyph bounds)</param>
    /// <param name="capTop">The y position of the top of the capital letters</param>
    /// <returns>The placed glyphs</returns>
    public Placed Place(double capHeight, double left, double capTop)
    {
        var s = capHeight / CapHeight;
        var ox = left - Bounds.MinX * s;
        var oy = capTop - CapTop * s;
        List<String> paths = null;
        if (Paths != null)
        {
            paths = new List<String>(Paths);
            SvgPath.TransformPaths(paths, s, s, ox, oy, Decimals);
        }
        return new Placed(this, s, ox, oy, paths);
    }

    /// <summary>
    /// The glyphs of a text, scaled and translated. The path data is the same text as <see cref="SvgPath.TransformPaths"/> makes of the glyph paths (2 decimals).
    /// </summary>
    public readonly struct Placed
    {
        readonly BrandText T;
        readonly double S;
        readonly double OX;
        readonly double OY;
        /// <summary>
        /// The placed glyph paths, only when the glyphs are kept as text
        /// </summary>
        readonly List<String> Paths;

        internal Placed(BrandText t, double s, double ox, double oy, List<String> paths)
        {
            T = t;
            S = s;
            OX = ox;
            OY = oy;
            Paths = paths;
        }

        /// <summary>
        /// The number of glyphs
        /// </summary>
        public int Count => T.Count;

        /// <summary>
        /// Append the path data of one glyph
        /// </summary>
        void AppendGlyph(ref SvgTextBuilder b, int glyph)
        {
            var t = T;
            var pts = t.Pts;
            int pi = t.Starts[glyph];
            var s = S;
            var ox = OX;
            var oy = OY;
            foreach (var cmd in t.Glyphs[glyph].Cmds)
            {
                if (cmd == (Byte)'z')
                {
                    b.Append('z');
                    continue;
                }
                //  The command and its points: "Qx y x y"
                int n = cmd == (Byte)'Q' ? 2 : (cmd == (Byte)'C' ? 3 : 1);
                var before = (Char)cmd;
                do
                {
                    b.AppendPoint(before, pts[pi] * s + ox, pts[pi + 1] * s + oy, Decimals);
                    before = ' ';
                    pi += 2;
                }
                while (--n > 0);
            }
        }

        /// <summary>
        /// Append the joined path data of some glyphs
        /// </summary>
        /// <param name="b">The text to append to</param>
        /// <param name="from">The first glyph</param>
        /// <param name="to">The glyph after the last glyph (clamped to the number of glyphs)</param>
        /// <returns>False if nothing was appended (no glyphs)</returns>
        public bool Append(ref SvgTextBuilder b, int from, int to)
        {
            var count = T.Count;
            if (to > count)
                to = count;
            if (from >= to)
                return false;
            var paths = Paths;
            if (paths != null)
            {
                var d = SvgPath.JoinPaths(paths.GetRange(from, to - from));
                if (String.IsNullOrEmpty(d))
                    return false;
                b.Append(d);
                return true;
            }
            //  Every glyph ends with a 'z', so the joined path is all glyphs after each other
            for (int i = from; i < to; ++i)
                AppendGlyph(ref b, i);
            return true;
        }

        /// <summary>
        /// Append the joined path data of all glyphs
        /// </summary>
        /// <param name="b">The text to append to</param>
        /// <returns>False if nothing was appended (no glyphs)</returns>
        public bool Append(ref SvgTextBuilder b) => Append(ref b, 0, int.MaxValue);

        /// <summary>
        /// Append the joined path data of the glyphs that are inside (or outside) of a range of chars
        /// </summary>
        /// <param name="b">The text to append to</param>
        /// <param name="charIndex">The char index of every glyph</param>
        /// <param name="offset">Added to the char indices</param>
        /// <param name="start">The first char of the range</param>
        /// <param name="length">The number of chars in the range</param>
        /// <param name="inside">True to append the glyphs inside the range, false to append the other glyphs</param>
        /// <returns>False if nothing was appended (no glyphs)</returns>
        public bool Append(ref SvgTextBuilder b, int[] charIndex, int offset, int start, int length, bool inside)
        {
            var count = T.Count;
            var paths = Paths;
            List<String> sel = null;
            bool any = false;
            for (int i = 0; i < count; ++i)
            {
                var c = charIndex[i] + offset;
                if (((c >= start) && (c < start + length)) != inside)
                    continue;
                if (paths != null)
                {
                    sel ??= new List<String>();
                    sel.Add(paths[i]);
                    continue;
                }
                AppendGlyph(ref b, i);
                any = true;
            }
            if (sel != null)
            {
                var d = SvgPath.JoinPaths(sel);
                if (String.IsNullOrEmpty(d))
                    return false;
                b.Append(d);
                return true;
            }
            return any;
        }

        /// <summary>
        /// The bounds of the placed glyphs (of the values in the path data, so rounded to 2 decimals)
        /// </summary>
        public SvgMinMaxState GetBounds()
        {
            var paths = Paths;
            if (paths != null)
                return SvgPath.GetMinMaxForPaths(paths);
            var mm = new SvgMinMaxState();
            var t = T;
            if (t.Count <= 0)
                return mm;
            var s = S;
            var ox = OX;
            var oy = OY;
            var tb = t.Bounds;
            //  The number in the text never decreases when the coordinate increases (and neither does the placed coordinate of a glyph coordinate when the scale is positive),
            //  so the bounds of the numbers in the path data are the numbers of the placed bounds.
            //  A zero is an exception: the text can be "0" or "-0", then the order of the points decides.
            if ((s > 0) && (!tb.IsEmpty))
            {
                var minX = DecimalFormat.RoundAsText(tb.MinX * s + ox, Decimals);
                var maxX = DecimalFormat.RoundAsText(tb.MaxX * s + ox, Decimals);
                var minY = DecimalFormat.RoundAsText(tb.MinY * s + oy, Decimals);
                var maxY = DecimalFormat.RoundAsText(tb.MaxY * s + oy, Decimals);
                if (IsPlain(minX) && IsPlain(maxX) && IsPlain(minY) && IsPlain(maxY))
                {
                    mm.MinX = minX;
                    mm.MaxX = maxX;
                    mm.MinY = minY;
                    mm.MaxY = maxY;
                    return mm;
                }
            }
            //  The numbers of every point, in the order of the path data
            var pts = t.Pts;
            var pe = t.Starts[t.Count];
            double x0 = mm.MinX;
            double x1 = mm.MaxX;
            double y0 = mm.MinY;
            double y1 = mm.MaxY;
            bool plain = true;
            for (int pi = 0; pi < pe; pi += 2)
            {
                var x = DecimalFormat.RoundAsText(pts[pi] * s + ox, Decimals);
                var y = DecimalFormat.RoundAsText(pts[pi + 1] * s + oy, Decimals);
                plain &= double.IsFinite(x) & double.IsFinite(y);
                if (x < x0)
                    x0 = x;
                if (x > x1)
                    x1 = x;
                if (y < y0)
                    y0 = y;
                if (y > y1)
                    y1 = y;
            }
            if (!plain)
                return GetBoundsOfText();
            mm.MinX = x0;
            mm.MaxX = x1;
            mm.MinY = y0;
            mm.MaxY = y1;
            return mm;
        }

        /// <summary>
        /// A number that is the same in every order of the points: not a zero ("0" or "-0"), an infinity or not a number
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool IsPlain(double v) => (v != 0) && double.IsFinite(v);

        /// <summary>
        /// The bounds of the placed glyphs, read from the path data (for coordinates that aren't numbers, the path reader decides what they mean)
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        SvgMinMaxState GetBoundsOfText()
        {
            var mm = new SvgMinMaxState();
            var count = T.Count;
            var b = new SvgTextBuilder(1024);
            try
            {
                for (int i = 0; i < count; ++i)
                {
                    b.Clear();
                    AppendGlyph(ref b, i);
                    SvgPath.UpdateMinMax(mm, b.AsSpan());
                }
            }
            finally
            {
                b.Dispose();
            }
            return mm;
        }
    }

    /// <summary>
    /// Format a number for svg (invariant, max 2 decimals)
    /// </summary>
    public static String F(double v) => DecimalFormat.ToString(v, 2);
}
