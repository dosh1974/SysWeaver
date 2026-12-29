using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace SysWeaver.Media;

/// <summary>
/// Generated (deterministic) app icons, app logos and user icons in the style of the SysWeaver brand guide:
/// a "thread" mark on a soft square tile, slate / steel / copper colors (derived from a <see cref="HashColors"/> theme, see <see cref="BrandPalette"/>),
/// Saira Semi Condensed SemiBold for initials and wordmarks and Barlow for sub titles, flat colors (no effects).
/// The initials are combined with one of several thread motifs (woven over / under the letters and each other), see <see cref="MarkMotif"/>.
/// The same name, colors and seed always gives the same result, and the logo of an app uses the same mark as the app icon.
/// </summary>
public static class SvgSceneBrandExt
{
    /// <summary>
    /// Add a generated app icon (made for a 256 x 256 scene, other sizes are scaled to fit and centered)
    /// </summary>
    /// <param name="scene">The scene to add the icon to</param>
    /// <param name="name">The name of the app</param>
    /// <param name="color">The colors to use (should be the app colors, <see cref="HashColors.AppColors"/>), null to derive them from the name and seed</param>
    /// <param name="seed">A seed, used to derive the colors (if <paramref name="color"/> is null) and to vary the design</param>
    /// <param name="opaque">If true the icon is full bleed (a square covering the scene), else a soft square with transparent corners</param>
    public static void AddAppIcon(this SvgScene scene, String name, HashColors color = null, int seed = 0, bool opaque = false)
        => AddIcon(scene, MarkDesign.Create(name, color, seed, false), opaque);

    /// <summary>
    /// Add a generated user icon (made for a 256 x 256 scene, other sizes are scaled to fit and centered).
    /// The initials are the first letters of the first and last name (an email address uses the part before the '@').
    /// </summary>
    /// <param name="scene">The scene to add the icon to</param>
    /// <param name="name">The user name</param>
    /// <param name="color">The colors to use, null to derive them from the name and seed (recommended, makes users distinguishable)</param>
    /// <param name="seed">A seed, used to derive the colors (if <paramref name="color"/> is null) and to vary the design</param>
    /// <param name="opaque">If true the icon is full bleed (a square covering the scene), else a circle or soft square with a transparent background</param>
    public static void AddUserIcon(this SvgScene scene, String name, HashColors color = null, int seed = 0, bool opaque = false)
        => AddIcon(scene, MarkDesign.Create(name, color, seed, true), opaque);

    /// <summary>
    /// Add a generated app logo (made for a 512 x 384 scene, other sizes are scaled to fit and centered): the app mark (same as <see cref="AddAppIcon"/>)
    /// with the name as a wordmark and an optional sub title, stacked or side by side, on a solid panel (optionally framed by a plain weave).
    /// </summary>
    /// <param name="scene">The scene to add the logo to</param>
    /// <param name="name">The name of the app</param>
    /// <param name="subTitle">An optional sub title (ignored if null, empty or the same as the name)</param>
    /// <param name="color">The colors to use (should be the app colors, <see cref="HashColors.AppColors"/>), null to derive them from the name and seed</param>
    /// <param name="seed">A seed, used to derive the colors (if <paramref name="color"/> is null) and to vary the design</param>
    /// <param name="opaque">If true the panel covers the scene, else the panel is a soft rectangle with transparent corners</param>
    public static void AddAppLogo(this SvgScene scene, String name, String subTitle, HashColors color = null, int seed = 0, bool opaque = false)
    {
        const double LW = 512;
        const double LH = 384;
        var d = MarkDesign.Create(name, color, seed, false);
        name = d.Name.Trim();
        var pal = d.LogoPalette;
        var bg = pal.Background;
        var w = scene.Width;
        var h = scene.Height;
        var s = Math.Min(w / LW, h / LH);
        var g = new SvgTextBuilder(16384);
        try
        {
            if (opaque)
                AppendBackground(ref g, w, h, bg);
            AppendGroup(ref g, (w - LW * s) * 0.5, (h - LH * s) * 0.5, s);
            if (!opaque)
            {
                g.Append("<rect width='512' height='384' rx='40' fill='");
                g.Append(bg);
                g.Append("'/>");
            }
            const double m = 40;
            //  Minimum cap heights (in the 512 x 384 layout): a name that would get smaller is wrapped to two lines, a smaller sub title is dropped
            const double MinNameCap = 26;
            const double MinSubCap = 9;
            //  Text
            var sub = subTitle?.Trim();
            if (String.IsNullOrEmpty(sub) || String.Equals(sub, name, StringComparison.OrdinalIgnoreCase))
                sub = null;
            var cw = LW - 2 * m;
            var ch = LH - 2 * m;
            //  A mark without a tile has more padding (the tile is the clear space), so draw it larger
            var markScale = d.LogoShowTile ? 1.0 : 1.35;
            var markPal = d.LogoShowTile ? d.Palette : pal;
            var one = new BrandText(name, BrandFonts.Saira);
            var hasName = !one.IsEmpty;
            var horizontal = d.LogoHorizontal && hasName;
            if (horizontal)
            {
                var icon = ch * (sub != null ? 0.5 : 0.46);
                //  Very short names (ex: "X"): a larger tile, so the lockup is not a tiny tile beside a lone letter
                if (CountLettersOrDigits(name) <= 2)
                    icon *= 1.35;
                var gap = icon * (d.LogoShowTile ? 0.17 : 0.26);
                var textW = cw - icon - gap;
                var capN = Math.Min(icon * 0.5, textW / one.WidthPerCap);
                if (capN < MinNameCap)
                {
                    horizontal = false;
                }
                else
                {
                    var nameW = capN * one.WidthPerCap;
                    var subCount = SubTitleLines(sub, capN * 0.42, MinSubCap, textW, out var capS, out var subW, out var sub0, out var sub1);
                    var gapS = subCount > 0 ? Math.Max(capN * 0.36, one.DescentPerCap * capN + capS * 0.5) : 0;
                    var blockH = capN + (subCount > 0 ? gapS + capS + (subCount - 1) * capS * 1.7 : 0);
                    var totalW = icon + gap + Math.Max(nameW, subW);
                    var x0 = m + (cw - totalW) * 0.5;
                    var mark = icon * markScale;
                    DrawMark(scene, ref g, d, markPal, x0 + (icon - mark) * 0.5, m + (ch - mark) * 0.5, mark, d.LogoShowTile, false, 0);
                    var tx = x0 + icon + gap;
                    var ty = m + (ch - blockH) * 0.5;
                    Wordmark(ref g, one, 0, capN, tx, ty, pal, d.LogoHighlightStart, d.LogoHighlightLength);
                    var sy = ty + capN + gapS;
                    for (int i = 0; i < subCount; ++i)
                    {
                        var line = i == 0 ? sub0 : sub1;
                        Fill(ref g, line.Place(capS, tx, sy), pal.Secondary);
                        sy += capS * 1.7;
                    }
                }
            }
            if (!horizontal)
            {
                var icon = ch * (sub != null ? 0.46 : 0.54);
                if (!hasName)
                    icon = ch * 0.8;
                var gap1 = ch * (d.LogoShowTile ? 0.08 : 0.06);
                double capN = 0;
                BrandText name0 = null;
                BrandText name1 = null;
                int split = 0;
                var nameCount = hasName ? NameLines(name, one, ch * 0.15, MinNameCap, cw, out capN, out name0, out name1, out split) : 0;
                if (nameCount > 1)
                    icon *= 0.8;
                var lineStep = nameCount > 0 ? capN * (1.3 + MaxDescent(name0, name1)) : 0;
                var nameH = nameCount > 0 ? capN + (nameCount - 1) * lineStep : 0;
                double capS = 0;
                BrandText sub0 = null;
                BrandText sub1 = null;
                var subCount = hasName ? SubTitleLines(sub, ch * 0.064, MinSubCap, cw, out capS, out _, out sub0, out sub1) : 0;
                var gapS = subCount > 0 ? Math.Max(ch * 0.06, (name1 ?? name0).DescentPerCap * capN + ch * 0.03) : 0;
                var total = icon + (hasName ? gap1 + nameH : 0) + (subCount > 0 ? gapS + capS + (subCount - 1) * capS * 1.7 : 0);
                var y0 = m + (ch - total) * 0.5;
                var mark = icon * markScale;
                DrawMark(scene, ref g, d, markPal, (LW - mark) * 0.5, y0 + (icon - mark) * 0.5, mark, d.LogoShowTile, false, 0);
                if (hasName)
                {
                    var ty = y0 + icon + gap1;
                    for (int i = 0; i < nameCount; ++i)
                    {
                        var text = i == 0 ? name0 : name1;
                        Wordmark(ref g, text, i == 0 ? 0 : split, capN, (LW - capN * text.WidthPerCap) * 0.5, ty, pal, d.LogoHighlightStart, d.LogoHighlightLength);
                        ty += lineStep;
                    }
                    var sy = y0 + icon + gap1 + nameH + gapS;
                    for (int i = 0; i < subCount; ++i)
                    {
                        var line = i == 0 ? sub0 : sub1;
                        Fill(ref g, line.Place(capS, (LW - capS * line.WidthPerCap) * 0.5, sy), pal.Secondary);
                        sy += capS * 1.7;
                    }
                }
            }
            g.Append("</g>");
            scene.AddGeometry(g.ToString());
        }
        finally
        {
            g.Dispose();
        }
    }

    /// <summary>
    /// Add a generated app banner (made for a 1260 x 280 scene, other sizes are scaled to fit and centered): the app icon (same as <see cref="AddAppIcon"/>) in the
    /// left 280 x 280 square, with the tile background stretched to the full width, and the name as a wordmark with an optional sub title to the right.
    /// </summary>
    /// <param name="scene">The scene to add the banner to</param>
    /// <param name="name">The name of the app</param>
    /// <param name="subTitle">An optional sub title (ignored if null, empty or the same as the name)</param>
    /// <param name="color">The colors to use (should be the app colors, <see cref="HashColors.AppColors"/>), null to derive them from the name and seed</param>
    /// <param name="seed">A seed, used to derive the colors (if <paramref name="color"/> is null) and to vary the design</param>
    /// <param name="opaque">If true the banner covers the scene, else the banner is a soft rectangle with transparent corners (the same corners as the icon)</param>
    public static void AddAppBanner(this SvgScene scene, String name, String subTitle, HashColors color = null, int seed = 0, bool opaque = false)
    {
        const double BW = 1260;
        const double BH = 280;
        var d = MarkDesign.Create(name, color, seed, false);
        name = d.Name.Trim();
        var pal = d.Palette;
        var w = scene.Width;
        var h = scene.Height;
        var s = Math.Min(w / BW, h / BH);
        var g = new SvgTextBuilder(16384);
        try
        {
            if (opaque)
                AppendBackground(ref g, w, h, pal.Background);
            AppendGroup(ref g, (w - BW * s) * 0.5, (h - BH * s) * 0.5, s);
            //  The icon, with the tile stretched to the full width (small scenes get the same small variant as the icon would at that size)
            var px = BH * s;
            DrawMark(scene, ref g, d, pal, 0, 0, BH, true, opaque, px <= SmallSize ? px : 0, U * BW / BH);
            //  Text, left aligned next to the icon (the mark has its own padding inside the tile) and centered vertically on the icon
            const double m = 30;
            const double gap = 6;
            //  Minimum cap heights (in the 1260 x 280 layout): a name that would get smaller is wrapped to two lines, a smaller sub title is dropped
            const double MinNameCap = 46;
            const double MinSubCap = 10;
            var sub = subTitle?.Trim();
            if (String.IsNullOrEmpty(sub) || String.Equals(sub, name, StringComparison.OrdinalIgnoreCase))
                sub = null;
            var one = new BrandText(name, BrandFonts.Saira);
            if (!one.IsEmpty)
            {
                var tx = BH + gap;
                var textW = BW - tx - m;
                var nameCount = NameLines(name, one, sub != null ? 92 : 110, MinNameCap, textW, out var capN, out var name0, out var name1, out var split);
                var lineStep = capN * (1.3 + MaxDescent(name0, name1));
                var subCount = SubTitleLines(sub, capN * 0.5, MinSubCap, textW, out var capS, out _, out var sub0, out var sub1);
                var gapS = subCount > 0 ? Math.Max(capN * 0.36, (name1 ?? name0).DescentPerCap * capN + capS * 0.5) : 0;
                var subStep = capS * 1.7;
                var nameH = capN + (nameCount - 1) * lineStep;
                var blockH = nameH + (subCount > 0 ? gapS + capS + (subCount - 1) * subStep : 0);
                //  Too tall (two name lines and two sub title lines): scale the whole text block down
                var k = Math.Min(1, (BH - 2 * m) / blockH);
                capN *= k;
                lineStep *= k;
                capS *= k;
                gapS *= k;
                subStep *= k;
                nameH *= k;
                blockH *= k;
                var ty = (BH - blockH) * 0.5;
                var sy = ty + nameH + gapS;
                for (int i = 0; i < nameCount; ++i)
                {
                    var text = i == 0 ? name0 : name1;
                    Wordmark(ref g, text, i == 0 ? 0 : split, capN, tx, ty, pal, d.LogoHighlightStart, d.LogoHighlightLength);
                    ty += lineStep;
                }
                for (int i = 0; i < subCount; ++i)
                {
                    var line = i == 0 ? sub0 : sub1;
                    Fill(ref g, line.Place(capS, tx, sy), pal.Secondary);
                    sy += subStep;
                }
            }
            g.Append("</g>");
            scene.AddGeometry(g.ToString());
        }
        finally
        {
            g.Dispose();
        }
    }

    /// <summary>
    /// Layout a name: one line if it fits at a cap height of at least minCap, else split into two lines at the word (or camel case) boundary closest to the middle
    /// </summary>
    /// <param name="name">The name</param>
    /// <param name="one">The name shaped as a single line</param>
    /// <param name="maxCap">The max cap height</param>
    /// <param name="minCap">The min cap height</param>
    /// <param name="width">The available width</param>
    /// <param name="cap">The cap height to use</param>
    /// <param name="a">The first line</param>
    /// <param name="b">The second line (null if there is one line), starts at char <paramref name="split"/> of the name</param>
    /// <param name="split">The char offset of the second line in the name</param>
    /// <returns>The number of lines (1 or 2)</returns>
    static int NameLines(String name, BrandText one, double maxCap, double minCap, double width, out double cap, out BrandText a, out BrandText b, out int split)
    {
        cap = Math.Min(maxCap, width / one.WidthPerCap);
        a = one;
        b = null;
        split = 0;
        if (cap >= minCap)
            return 1;
        var words = MarkDesign.SplitWords(name);
        var wc = words.Count;
        if (wc < 2)
            return 1;
        //  The start of the word (not the first) that is closest to the middle, the first one if several are equally close
        var mid = name.Length / 2;
        split = words[1].Start;
        var best = Math.Abs(split - mid);
        for (int i = 2; i < wc; ++i)
        {
            var start = words[i].Start;
            var dist = Math.Abs(start - mid);
            if (dist < best)
            {
                best = dist;
                split = start;
            }
        }
        a = new BrandText(name.Substring(0, split).TrimEnd(), BrandFonts.Saira);
        b = new BrandText(name.Substring(split), BrandFonts.Saira);
        cap = Math.Min(maxCap, width / Math.Max(a.WidthPerCap, b.WidthPerCap));
        return 2;
    }

    /// <summary>
    /// The largest descent of one or two lines (as the max of a sequence: a NaN is only returned if all are NaN)
    /// </summary>
    static double MaxDescent(BrandText a, BrandText b)
    {
        var v = a.DescentPerCap;
        if (b == null)
            return v;
        var x = b.DescentPerCap;
        if (double.IsNaN(v))
            return x;
        return x > v ? x : v;
    }

    /// <summary>
    /// The number of letters and digits in a text
    /// </summary>
    static int CountLettersOrDigits(String s)
    {
        int c = 0;
        foreach (var x in s)
            if (Char.IsLetterOrDigit(x))
                ++c;
        return c;
    }

    /// <summary>
    /// Layout a sub title: one line if it fits at (close to) the max cap height, else split into two lines (at the space closest to the middle).
    /// Nothing is returned if the sub title would get smaller than minCap.
    /// </summary>
    /// <param name="sub">The sub title, null for none</param>
    /// <param name="maxCap">The max cap height</param>
    /// <param name="minCap">The min cap height</param>
    /// <param name="width">The available width</param>
    /// <param name="cap">The cap height to use</param>
    /// <param name="maxWidth">The width of the widest line</param>
    /// <param name="a">The first line (null if there are no lines)</param>
    /// <param name="b">The second line (null if there are less than two lines)</param>
    /// <returns>The number of lines (0, 1 or 2)</returns>
    static int SubTitleLines(String sub, double maxCap, double minCap, double width, out double cap, out double maxWidth, out BrandText a, out BrandText b)
    {
        cap = 0;
        maxWidth = 0;
        a = null;
        b = null;
        if (sub == null)
            return 0;
        var one = new BrandText(sub, BrandFonts.BarlowMedium);
        if (one.IsEmpty)
            return 0;
        var oneCap = Math.Min(maxCap, width / one.WidthPerCap);
        var mid = sub.Length / 2;
        var split = -1;
        for (int i = 0; i < sub.Length; ++i)
            if ((sub[i] == ' ') && ((split < 0) || (Math.Abs(i - mid) < Math.Abs(split - mid))))
                split = i;
        //  Only wrap if the width actually limits the size
        if ((oneCap >= maxCap * 0.85) || (split < 0))
        {
            if (oneCap < minCap)
                return 0;
            cap = oneCap;
            a = one;
            maxWidth = cap * one.WidthPerCap;
            return 1;
        }
        var l0 = new BrandText(sub.Substring(0, split), BrandFonts.BarlowMedium);
        var l1 = new BrandText(sub.Substring(split + 1), BrandFonts.BarlowMedium);
        var wpc = Math.Max(l0.WidthPerCap, l1.WidthPerCap);
        var twoCap = Math.Min(maxCap, width / wpc);
        if (twoCap < minCap)
            return 0;
        cap = twoCap;
        maxWidth = cap * wpc;
        a = l0;
        b = l1;
        return 2;
    }


    #region Implementation

    /// <summary>
    /// The size of the mark coordinate system
    /// </summary>
    const double U = 256;

    /// <summary>
    /// The number of decimals of sizes and positions ("0.##")
    /// </summary>
    const int FD = 2;

    /// <summary>
    /// The number of decimals of scales ("0.#####")
    /// </summary>
    const int SD = 5;

    static String F(double v) => DecimalFormat.ToString(v, FD);

    /// <summary>
    /// A rectangle covering the scene
    /// </summary>
    static void AppendBackground(ref SvgTextBuilder g, double w, double h, String color)
    {
        g.Append("<rect width='");
        g.Append(w, FD);
        g.Append("' height='");
        g.Append(h, FD);
        g.Append("' fill='");
        g.Append(color);
        g.Append("'/>");
    }

    /// <summary>
    /// The start of a translated and scaled group
    /// </summary>
    static void AppendGroup(ref SvgTextBuilder g, double x, double y, double scale)
    {
        g.Append("<g transform='translate(");
        g.Append(x, FD);
        g.Append(' ');
        g.Append(y, FD);
        g.Append(") scale(");
        g.Append(scale, SD);
        g.Append(")'>");
    }

    /// <summary>
    /// Append an element (that ends with "/>") with a fill attribute added
    /// </summary>
    static void AppendWithFill(ref SvgTextBuilder g, String element, String fill)
    {
        g.Append(element.AsSpan(0, element.Length - 2));
        g.Append(" fill='");
        g.Append(fill);
        g.Append("'/>");
    }

    static void Fill(ref SvgTextBuilder g, BrandText.Placed glyphs, String color)
    {
        var start = g.Length;
        g.Append("<path d='");
        if (!glyphs.Append(ref g))
        {
            g.Length = start;
            return;
        }
        g.Append("' fill='");
        g.Append(color);
        g.Append("'/>");
    }

    static void Wordmark(ref SvgTextBuilder g, BrandText text, int offset, double cap, double x, double capTop, BrandPalette pal, int highlightStart, int highlightLength)
    {
        var glyphs = text.Place(cap, x, capTop);
        var map = text.CharIndex;
        if ((highlightStart < 0) || (map == null))
        {
            Fill(ref g, glyphs, pal.Text);
            return;
        }
        //  The glyphs outside of the highlight, then the highlighted glyphs in
        //  the accent letter color (at least 4.5:1, the wordmark is not "large text" at the minimum logo size)
        for (int pass = 0; pass < 2; ++pass)
        {
            var start = g.Length;
            g.Append("<path d='");
            if (!glyphs.Append(ref g, map, offset, highlightStart, highlightLength, pass != 0))
            {
                g.Length = start;
                continue;
            }
            g.Append("' fill='");
            g.Append(pass == 0 ? pal.Text : pal.AccentLetters);
            g.Append("'/>");
        }
    }

    static void AddIcon(SvgScene scene, MarkDesign d, bool opaque)
    {
        var w = scene.Width;
        var h = scene.Height;
        var size = Math.Min(w, h);
        var g = new SvgTextBuilder(8192);
        try
        {
            if (opaque)
                AppendBackground(ref g, w, h, d.Palette.Background);
            DrawMark(scene, ref g, d, d.Palette, (w - size) * 0.5, (h - size) * 0.5, size, true, opaque, size <= SmallSize ? size : 0);
            scene.AddGeometry(g.ToString());
        }
        finally
        {
            g.Dispose();
        }
    }

    /// <summary>
    /// The most threads of a mark
    /// </summary>
    const int MaxThreads = 3;

    /// <summary>
    /// The most ranges where a thread goes over other threads
    /// </summary>
    const int MaxOver = 8;

    /// <summary>
    /// The most points of a thread
    /// </summary>
    const int MaxThreadPoints = 161;

    /// <summary>
    /// A thread (a stroked poly line with round caps), the points are in a shared buffer
    /// </summary>
    struct Thread
    {
        /// <summary>
        /// The index of the first value (the x of the first point) in the buffer
        /// </summary>
        public int Start;
        /// <summary>
        /// The number of points
        /// </summary>
        public int Count;
        public String Color;
        public double Width;
        /// <summary>
        /// The number of point index ranges where this thread goes over other threads (drawn before the letters)
        /// </summary>
        public int OverCount;
    }

    [InlineArray(MaxThreads)]
    struct Threads
    {
        Thread First;
    }

    /// <summary>
    /// Points on a cubic bezier curve
    /// </summary>
    /// <returns>The number of points</returns>
    static int Cubic(Span<double> dst, double p0x, double p0y, double p1x, double p1y, double p2x, double p2y, double p3x, double p3y, int n = 64)
    {
        for (int i = 0; i <= n; ++i)
        {
            var t = (double)i / n;
            var it = 1 - t;
            var a = it * it * it;
            var b = 3 * it * it * t;
            var c = 3 * it * t * t;
            var e = t * t * t;
            dst[i * 2] = a * p0x + b * p1x + c * p2x + e * p3x;
            dst[i * 2 + 1] = a * p0y + b * p1y + c * p2y + e * p3y;
        }
        return n + 1;
    }

    /// <summary>
    /// Points on an ellipse arc
    /// </summary>
    /// <returns>The number of points</returns>
    static int Ellipse(Span<double> dst, double cx, double cy, double rx, double ry, double tiltDegrees, double t0, double t1, int n)
    {
        var th = tiltDegrees * Math.PI / 180;
        var ct = Math.Cos(th);
        var st = Math.Sin(th);
        for (int i = 0; i <= n; ++i)
        {
            var t = t0 + (t1 - t0) * i / n;
            var ex = rx * Math.Cos(t);
            var ey = ry * Math.Sin(t);
            dst[i * 2] = cx + ex * ct - ey * st;
            dst[i * 2 + 1] = cy + ex * st + ey * ct;
        }
        return n + 1;
    }

    static void MirrorX(Span<double> pts, int count, bool mirror)
    {
        if (!mirror)
            return;
        for (int i = 0; i < count; ++i)
            pts[i * 2] = U - pts[i * 2];
    }

    /// <summary>
    /// Append the path data of a poly line
    /// </summary>
    static void AppendPolyLine(ref SvgTextBuilder g, scoped ReadOnlySpan<double> pts, int from, int to)
    {
        for (int i = from; i <= to; ++i)
        {
            g.Append(i == from ? 'M' : 'L');
            g.Append(pts[i * 2], FD);
            g.Append(' ');
            g.Append(pts[i * 2 + 1], FD);
        }
    }

    /// <summary>
    /// Append a stroked poly line
    /// </summary>
    static void Stroke(ref SvgTextBuilder g, scoped ReadOnlySpan<double> pts, int from, int to, String color, double width)
    {
        g.Append("<path d='");
        AppendPolyLine(ref g, pts, from, to);
        g.Append("' fill='none' stroke='");
        g.Append(color);
        g.Append("' stroke-width='");
        g.Append(width, FD);
        g.Append("' stroke-linecap='round' stroke-linejoin='round'/>");
    }

    /// <summary>
    /// Draw a part of a thread over what's already drawn, with a gap (in the background color) around it
    /// </summary>
    static void Over(ref SvgTextBuilder g, scoped ReadOnlySpan<double> pts, String color, double width, int from, int to, String bg, double gap)
    {
        //  The gap has round caps, so trim it to end where the thread part ends
        var trim = width * 0.5 + gap;
        int a = from;
        double len = 0;
        while ((a < to) && (len < trim))
        {
            len += Dist(pts[a * 2], pts[a * 2 + 1], pts[a * 2 + 2], pts[a * 2 + 3]);
            ++a;
        }
        int b = to;
        len = 0;
        while ((b > a) && (len < trim))
        {
            len += Dist(pts[b * 2], pts[b * 2 + 1], pts[b * 2 - 2], pts[b * 2 - 1]);
            --b;
        }
        if (b > a)
            Stroke(ref g, pts, a, b, bg, width + gap * 2);
        Stroke(ref g, pts, from, to, color, width);
    }

    static double Dist(double ax, double ay, double bx, double by)
    {
        var dx = ax - bx;
        var dy = ay - by;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>
    /// The path data of a plain weave: the threads and the thread in a different color (null if there is none)
    /// </summary>
    sealed class WeavePaths
    {
        public String Tone;
        public String Copper;
    }

    /// <summary>
    /// The weaves that have been drawn (the mark only uses one size, with a few different columns)
    /// </summary>
    static readonly ConcurrentDictionary<(double Width, double Height, double Pitch, double Tw, double Gap, int Column), WeavePaths> Weaves = new();

    /// <summary>
    /// The most cached weaves
    /// </summary>
    const int MaxWeaves = 64;

    static void WeaveRect(ref SvgTextBuilder sb, double x, double y, double w, double h)
    {
        if ((w > 0) && (h > 0))
        {
            sb.Append('M');
            sb.Append(x, FD);
            sb.Append(' ');
            sb.Append(y, FD);
            sb.Append('h');
            sb.Append(w, FD);
            sb.Append('v');
            sb.Append(h, FD);
            sb.Append('h');
            sb.Append(-w, FD);
            sb.Append('z');
        }
    }

    static WeavePaths CreateWeave(double width, double height, double pitch, double tw, double gap, int copperColumn)
    {
        int nx = (int)Math.Ceiling(width / pitch);
        int ny = (int)Math.Ceiling(height / pitch);
        var off = (pitch - tw) * 0.5;
        var tp = new SvgTextBuilder(4096);
        var cp = new SvgTextBuilder(256);
        try
        {
            //  Horizontal threads, under the vertical threads where (i + j) is even
            for (int j = 0; j < ny; ++j)
            {
                var y = j * pitch + off;
                var start = -pitch;
                for (int i = -1; i <= nx; ++i)
                {
                    if (((i + j + 2) & 1) != 0)
                        continue;
                    var xi = i * pitch + off;
                    WeaveRect(ref tp, start, y, xi - gap - start, tw);
                    start = xi + tw + gap;
                }
                WeaveRect(ref tp, start, y, (nx + 1) * pitch - start, tw);
            }
            //  Vertical threads, under the horizontal threads where (i + j) is odd
            for (int i = 0; i < nx; ++i)
            {
                var x = i * pitch + off;
                var isCopper = i == copperColumn;
                var start = -pitch;
                for (int j = -1; j <= ny; ++j)
                {
                    if (((i + j + 2) & 1) == 0)
                        continue;
                    var yj = j * pitch + off;
                    if (isCopper)
                        WeaveRect(ref cp, x, start, tw, yj - gap - start);
                    else
                        WeaveRect(ref tp, x, start, tw, yj - gap - start);
                    start = yj + tw + gap;
                }
                if (isCopper)
                    WeaveRect(ref cp, x, start, tw, (ny + 1) * pitch - start);
                else
                    WeaveRect(ref tp, x, start, tw, (ny + 1) * pitch - start);
            }
            return new WeavePaths
            {
                Tone = tp.Length > 0 ? tp.ToString() : null,
                Copper = cp.Length > 0 ? cp.ToString() : null,
            };
        }
        finally
        {
            tp.Dispose();
            cp.Dispose();
        }
    }

    /// <summary>
    /// Draw a tone on tone plain weave (like the brand weave pattern), covering 0, 0 - width, height (and a bit more)
    /// </summary>
    /// <param name="g">The output</param>
    /// <param name="width">The width of the area</param>
    /// <param name="height">The height of the area</param>
    /// <param name="pitch">The distance between threads</param>
    /// <param name="tw">The thread width</param>
    /// <param name="gap">The gap between a thread and a crossing thread above it</param>
    /// <param name="tone">The thread color</param>
    /// <param name="copperColumn">The index of a vertical thread to draw in a different color, -1 for none</param>
    /// <param name="copper">The color of that thread</param>
    static void Weave(ref SvgTextBuilder g, double width, double height, double pitch, double tw, double gap, String tone, int copperColumn, String copper)
    {
        //  The path data only depends on the geometry, so it's made once
        var cache = Weaves;
        var key = (width, height, pitch, tw, gap, copperColumn);
        if (!cache.TryGetValue(key, out var p))
        {
            p = CreateWeave(width, height, pitch, tw, gap, copperColumn);
            if (cache.Count < MaxWeaves)
                cache.TryAdd(key, p);
        }
        if (p.Tone != null)
        {
            g.Append("<path d='");
            g.Append(p.Tone);
            g.Append("' fill='");
            g.Append(tone);
            g.Append("'/>");
        }
        if (p.Copper != null)
        {
            g.Append("<path d='");
            g.Append(p.Copper);
            g.Append("' fill='");
            g.Append(copper);
            g.Append("'/>");
        }
    }

    /// <summary>
    /// Scenes up to this size (in pixels) get the small (favicon) variant: initials only (one letter at 20 px and below), larger and bolder,
    /// no thread motif (an optional solid accent band instead) and a one pixel edge, like the 32 px "small master" of the brand guide.
    /// </summary>
    public const double SmallSize = 48;

    /// <summary>
    /// The area that threads must stay inside
    /// </summary>
    readonly struct Area
    {
        /// <summary>
        /// 0 = no tile, 1 = a circle, 2 = a (rounded) square
        /// </summary>
        readonly int Kind;
        readonly double Safe;
        readonly double IR;

        public Area(int kind, double safe, double ir)
        {
            Kind = kind;
            Safe = safe;
            IR = ir;
        }

        public bool Inside(double x, double y)
        {
            switch (Kind)
            {
                case 0:
                    return (x >= 0.04 * U) && (x <= 0.96 * U) && (y >= 0.04 * U) && (y <= 0.96 * U);
                case 1:
                    return Dist(x, y, U * 0.5, U * 0.5) <= U * 0.5 - Safe;
                default:
                    {
                        //  Inside the tile shape inset by the safe distance (a rounded rect with the radius reduced by the inset)
                        var safe = Safe;
                        var ir = IR;
                        if ((x < safe) || (x > U - safe) || (y < safe) || (y > U - safe))
                            return false;
                        var ccx = Math.Clamp(x, safe + ir, U - safe - ir);
                        var ccy = Math.Clamp(y, safe + ir, U - safe - ir);
                        return Dist(x, y, ccx, ccy) <= ir + 0.001;
                    }
            }
        }
    }

    /// <summary>
    /// Find the longest run of points that are inside an area
    /// </summary>
    /// <param name="pts">The points</param>
    /// <param name="count">The number of points</param>
    /// <param name="inside">The area</param>
    /// <param name="start">The first point of the run</param>
    /// <returns>The number of points in the run</returns>
    static int KeepInside(ReadOnlySpan<double> pts, int count, in Area inside, out int start)
    {
        int bestStart = 0, bestLen = 0, cur = -1;
        for (int i = 0; i <= count; ++i)
        {
            var ok = (i < count) && inside.Inside(pts[i * 2], pts[i * 2 + 1]);
            if (ok && (cur < 0))
                cur = i;
            if (!ok && (cur >= 0))
            {
                if (i - cur > bestLen)
                {
                    bestLen = i - cur;
                    bestStart = cur;
                }
                cur = -1;
            }
        }
        start = bestStart;
        return bestLen;
    }

    /// <summary>
    /// The index of the point on a ring (of count points around cx, cy) that is closest to a position
    /// </summary>
    static int RingIndex(double ax, double ay, double cx, double cy, int count)
        => (int)Math.Round(((Math.Atan2(ay - cy, ax - cx) + Math.PI * 2) % (Math.PI * 2)) / (Math.PI * 2) * count) % count;

    const String SquareShape = "<rect width='256' height='256'/>";
    const String CircleShape = "<circle cx='128' cy='128' r='128'/>";

    /// <summary>
    /// The solid band behind the initials of a weave panel (up to the fill color)
    /// </summary>
    static readonly String WeaveBand = String.Concat("<rect x='", F(0.08 * U), "' y='", F(0.27 * U), "' width='", F(0.84 * U), "' height='", F(0.46 * U), "' rx='", F(0.06 * U), "' fill='");

    static void Letters(ref SvgTextBuilder g, BrandText.Placed glyphs, int from, int to, String color, double bold)
    {
        var start = g.Length;
        g.Append("<path d='");
        if (!glyphs.Append(ref g, from, to))
        {
            g.Length = start;
            return;
        }
        g.Append("' fill='");
        g.Append(color);
        if (bold > 0)
        {
            g.Append("' stroke='");
            g.Append(color);
            g.Append("' stroke-width='");
            g.Append(bold, FD);
            g.Append("' stroke-linejoin='round'/>");
        }
        else
        {
            g.Append("'/>");
        }
    }

    /// <summary>
    /// Draw a mark (initials + thread motif, optionally on a tile), the mark is designed in a 256 x 256 coordinate system and scaled to the size.
    /// </summary>
    /// <param name="scene">The scene (used to add masks)</param>
    /// <param name="g">The output</param>
    /// <param name="d">The design</param>
    /// <param name="pal">The palette to use</param>
    /// <param name="x">The left position</param>
    /// <param name="y">The top position</param>
    /// <param name="size">The size</param>
    /// <param name="tile">True to draw the tile (background)</param>
    /// <param name="square">True to draw a full bleed square tile</param>
    /// <param name="px">If greater than zero, draw the small variant made for this pixel size</param>
    /// <param name="tileWidth">The width of the tile (in the 256 x 256 mark coordinate system), a wider tile stretches the background to the right (the mark itself is unchanged)</param>
    [SkipLocalsInit]
    static void DrawMark(SvgScene scene, ref SvgTextBuilder g, MarkDesign d, BrandPalette pal, double x, double y, double size, bool tile, bool square, double px, double tileWidth = U)
    {
        var bg = pal.Background;
        var small = px > 0;
        AppendGroup(ref g, x, y, size / U);
        var circle = d.IsCircle && !square;
        var radius = d.TileRadius * U;
        var wide = tileWidth > U;
        if (tile)
        {
            var shape = square
                ? SquareShape
                : (circle ? CircleShape : String.Concat("<rect width='256' height='256' rx='", F(radius), "'/>"));
            //  A wide tile only stretches the background, the contents are still clipped to the square tile shape (so the mark is identical)
            if (!wide)
            {
                AppendWithFill(ref g, shape, bg);
            }
            else
            {
                g.Append("<rect width='");
                g.Append(tileWidth, FD);
                g.Append("' height='256'");
                if (!square)
                {
                    g.Append(" rx='");
                    g.Append(radius, FD);
                    g.Append('\'');
                }
                g.Append(" fill='");
                g.Append(bg);
                g.Append("'/>");
            }
            var mask = scene.AddMask(shape);
            g.Append("<g mask='url(#");
            g.Append(mask);
            g.Append(")'>");
        }
        var tw = d.ThreadWidth * U;
        var gap = tw * 0.42;
        var motif = small ? MarkMotif.None : d.Motif;
        //  Thread colors, the letters and the threads use different colors
        var threadColor = d.Letters switch
        {
            LetterStyle.Accent => pal.Main,
            LetterStyle.TwoTone => pal.Accent2,
            LetterStyle.Tint => pal.Accent,
            LetterStyle.TintTwoTone => pal.Accent,
            _ => pal.Accent,
        };
        var threadColor2 = threadColor == pal.Accent ? pal.Accent2 : pal.Accent;
        //  Safe area: threads (including their round caps) stay at least 8% inside the tile
        var safe = 0.08 * U + tw * 0.5;
        Area inside;
        if (!tile)
            inside = new Area(0, 0, 0);
        else if (circle)
            inside = new Area(1, safe, 0);
        else
            inside = new Area(2, safe, Math.Max(0, (square ? 0 : radius) - safe));

        //  Small variant accent shape (a solid band or bar, at least 3 pixels), not at the tiniest sizes where the letters need all the space
        var smallAccent = small && tile && (px >= 24) ? d.SmallAccent : 0;
        var barSize = Math.Max(0.2 * U, 3 * U / Math.Max(px, 1));
        //  The band uses a color the letters don't use
        var bandColor = d.Letters switch
        {
            LetterStyle.TwoTone => pal.Tint,
            LetterStyle.Accent => pal.Tint,
            _ => pal.Accent,
        };
        if (smallAccent == 1)
        {
            g.Append("<rect y='");
            g.Append(U - barSize, FD);
            g.Append("' width='256' height='");
            g.Append(barSize, FD);
            g.Append("' fill='");
            g.Append(bandColor);
            g.Append("'/>");
        }
        else if (smallAccent == 2)
        {
            g.Append("<rect width='");
            g.Append(barSize, FD);
            g.Append("' height='256' fill='");
            g.Append(bandColor);
            g.Append("'/>");
        }

        //  Letter layout, at the smallest sizes two letters are kept (the condensed font allows it), so apps sharing a first letter still differ
        var initials = d.Initials;
        if (small && (initials.Length > 2))
            initials = initials.Substring(0, 2);
        //  Upper case only at the smallest sizes (a lower case letter is only about 5 px high at 16 px)
        if (small && (px <= 20))
            initials = initials.ToUpperInvariant();
        var n = initials.Length;
        var text = new BrandText(initials, d.Font);
        double cap, maxW;
        if (small)
        {
            cap = (n == 1 ? 0.56 : (px <= 20 ? 0.44 : 0.46)) * U;
            maxW = (n == 1 ? 0.7 : (px <= 20 ? 0.9 : 0.84)) * U;
        }
        else
        {
            cap = (n == 1 ? 0.44 : (n == 2 ? 0.38 : 0.29)) * U;
            maxW = (n == 1 ? 0.56 : (n == 2 ? 0.66 : 0.72)) * U;
        }
        double cx = U * 0.5;
        double cy = U * 0.5;
        if (smallAccent == 1)
        {
            cap *= 0.9;
            cy -= barSize * 0.5;
        }
        else if (smallAccent == 2)
        {
            maxW = Math.Min(maxW, U - barSize - 0.12 * U);
            cx += barSize * 0.5;
        }
        switch (motif)
        {
            case MarkMotif.None:
                if (!small)
                {
                    cap *= 1.06;
                    maxW *= 1.06;
                }
                break;
            case MarkMotif.Swoosh:
                cy -= 0.06 * U;
                if (!d.IsUser)
                {
                    //  Room for the rising end of the hook
                    maxW *= 0.9;
                    cx += (d.Mirror ? 0.05 : -0.05) * U;
                }
                break;
            case MarkMotif.WeavePanel:
                cap = Math.Min(cap, 0.28 * U);
                maxW = Math.Min(maxW, 0.66 * U);
                break;
            case MarkMotif.Waves:
                cap *= 0.9;
                cy -= 0.08 * U;
                break;
            case MarkMotif.Underline:
                cy -= 0.05 * U;
                break;
        }
        if (circle)
            maxW *= 0.92;
        if ((text.WidthPerCap > 0) && (text.WidthPerCap * cap > maxW))
            cap = maxW / text.WidthPerCap;
        var lw = text.WidthPerCap * cap;
        var glyphs = text.Place(cap, cx - lw * 0.5, cy - cap * 0.5);
        var baseline = cy + cap * 0.5;

        //  Threads, the points of all threads are in one buffer (each thread has room for the most points)
        Span<double> pts = stackalloc double[MaxThreads * MaxThreadPoints * 2];
        //  Per thread: the point index ranges where it goes over other threads (from, to)
        Span<int> over = stackalloc int[MaxThreads * MaxOver * 2];
        var threadData = new Threads();
        Span<Thread> threads = threadData;
        int threadCount = 0;
        const int Stride = MaxThreadPoints * 2;
        bool halo = motif != MarkMotif.None;
        if (n == 0)
        {
            //  No drawable initials (ex: non latin names): interlocked thread rings (weaving over / under each other),
            //  the ring count and arrangement varies, so these marks differ in shape (not only in color)
            const int count = 120;
            //  The centers (x, y)
            Span<double> centers = stackalloc double[MaxThreads * 2];
            int numCenters;
            double rr;
            switch (d.FallbackVariant)
            {
                case 1:
                    centers[0] = 0.32 * U;
                    centers[1] = 0.5 * U;
                    centers[2] = 0.5 * U;
                    centers[3] = 0.5 * U;
                    centers[4] = 0.68 * U;
                    centers[5] = 0.5 * U;
                    numCenters = 3;
                    rr = 0.14 * U;
                    break;
                case 2:
                    centers[0] = 0.39 * U;
                    centers[1] = 0.55 * U;
                    centers[2] = 0.61 * U;
                    centers[3] = 0.45 * U;
                    numCenters = 2;
                    rr = 0.18 * U;
                    break;
                default:
                    centers[0] = 0.4 * U;
                    centers[1] = 0.5 * U;
                    centers[2] = 0.6 * U;
                    centers[3] = 0.5 * U;
                    numCenters = 2;
                    rr = 0.19 * U;
                    break;
            }
            var rw = rr * 0.38;
            for (int i = 0; i < numCenters; ++i)
            {
                ref var t = ref threads[threadCount];
                t.Start = threadCount * Stride;
                t.Count = Ellipse(pts.Slice(t.Start), centers[i * 2], centers[i * 2 + 1], rr, rr, 0, 0, Math.PI * 2, count);
                t.Color = i == 0 ? pal.Main : (i == 1 ? pal.Accent : pal.Accent2);
                t.Width = rw > 0 ? rw : tw;
                t.OverCount = 0;
                ++threadCount;
            }
            //  Each pair of overlapping rings cross twice: the first ring goes over at one crossing, the second at the other
            for (int i = 0; i < numCenters; ++i)
            {
                for (int j = i + 1; j < numCenters; ++j)
                {
                    var ax = centers[i * 2];
                    var ay = centers[i * 2 + 1];
                    var bx = centers[j * 2];
                    var by = centers[j * 2 + 1];
                    var dd = Dist(ax, ay, bx, by);
                    if ((dd >= rr * 2) || (dd <= 0))
                        continue;
                    //  The crossing points
                    var mx = (ax + bx) * 0.5;
                    var my = (ay + by) * 0.5;
                    var hh = Math.Sqrt(rr * rr - dd * dd * 0.25);
                    var ox = -(by - ay) / dd * hh;
                    var oy = (bx - ax) / dd * hh;
                    var span = count / 18;
                    var ia = RingIndex(mx + ox, my + oy, ax, ay, count);
                    var ib = RingIndex(mx - ox, my - oy, bx, by, count);
                    if ((ia - span >= 0) && (ia + span <= count))
                        AddOver(over, ref threads[i], i, ia - span, ia + span);
                    if ((ib - span >= 0) && (ib + span <= count))
                        AddOver(over, ref threads[j], j, ib - span, ib + span);
                }
            }
            halo = false;
        }
        else
        {
            switch (motif)
            {
                case MarkMotif.Swoosh:
                    {
                        var lb = glyphs.GetBounds();
                        int count;
                        if (d.IsUser)
                        {
                            //  Under the letters, never crossing them
                            var by = baseline;
                            count = Cubic(pts, lb.MinX - 0.05 * U, by + 0.15 * U, cx - 0.1 * U, by + 0.21 * U, lb.MaxX - 0.04 * U, by + 0.13 * U, lb.MaxX + 0.07 * U, by + 0.02 * U);
                        }
                        else
                        {
                            //  An asymmetric hook: a flat thread under the letters that rises steeply past the last letter (not a centered "smile")
                            var by = baseline + 0.1 * U;
                            //  The curve is made unmirrored (rising at the right) and mirrored afterwards
                            var ex = d.Mirror ? U - lb.MinX + 0.13 * U : lb.MaxX + 0.13 * U;
                            count = Cubic(pts, 0.1 * U, by + 0.02 * U, 0.55 * U, by + 0.04 * U, ex, by + 0.03 * U, ex + 0.02 * U, cy + cap * 0.05);
                        }
                        MirrorX(pts, count, d.Mirror);
                        ref var t = ref threads[0];
                        t.Count = KeepInside(pts, count, inside, out var first);
                        t.Start = first * 2;
                        t.Color = threadColor;
                        t.Width = tw;
                        t.OverCount = 0;
                        threadCount = 1;
                    }
                    break;
                case MarkMotif.WeavePanel:
                    {
                        Weave(ref g, U, U, 32, 9, 2.5, pal.Surface, d.Mirror ? 7 - d.CopperColumn : d.CopperColumn, pal.Accent);
                        g.Append(WeaveBand);
                        g.Append(bg);
                        g.Append("'/>");
                        halo = false;
                    }
                    break;
                case MarkMotif.Waves:
                    {
                        //  A calm braid of two thinner threads under the letters (one period, two over / under crossings), ending inside the tile
                        const int count = 160;
                        var bw = 0.04 * U;
                        var y0 = baseline + 0.12 * U + bw;
                        var amp = 0.032 * U;
                        var freq = Math.PI * 2 * 1.0 / (0.7 * U);
                        double x0 = 0, x1 = U;
                        while ((x0 < U * 0.5) && !(inside.Inside(x0, y0 - amp) && inside.Inside(x0, y0 + amp)))
                            x0 += 1;
                        while ((x1 > U * 0.5) && !(inside.Inside(x1, y0 - amp) && inside.Inside(x1, y0 + amp)))
                            x1 -= 1;
                        for (int k = 0; k < 2; ++k)
                        {
                            var phase = k == 0 ? d.Phase : d.Phase + Math.PI;
                            ref var t = ref threads[k];
                            t.Start = k * Stride;
                            var dst = pts.Slice(t.Start);
                            for (int i = 0; i <= count; ++i)
                            {
                                var wx = x0 + (x1 - x0) * i / count;
                                dst[i * 2] = wx;
                                dst[i * 2 + 1] = y0 + amp * Math.Sin(wx * freq + phase);
                            }
                            t.Count = count + 1;
                            t.Color = k == 0 ? threadColor : threadColor2;
                            t.Width = bw > 0 ? bw : tw;
                            t.OverCount = 0;
                        }
                        threadCount = 2;
                        var half = (int)Math.Round(0.07 * U / ((x1 - x0) / count));
                        int cross = 0;
                        for (int i = 1; i <= count; ++i)
                        {
                            var s0 = Math.Sin(pts[(i - 1) * 2] * freq + d.Phase);
                            var s1 = Math.Sin(pts[i * 2] * freq + d.Phase);
                            if ((s0 < 0) == (s1 < 0))
                                continue;
                            var w = cross & 1;
                            AddOver(over, ref threads[w], w, Math.Max(0, i - half), Math.Min(count, i + half));
                            ++cross;
                        }
                    }
                    break;
                case MarkMotif.Underline:
                    {
                        var lb = glyphs.GetBounds();
                        var uy = baseline + 0.085 * U;
                        var ux0 = lb.MinX + tw * 0.5;
                        var ux1 = lb.MaxX - tw * 0.5;
                        if (d.Mirror)
                            ux1 = ux0 + (ux1 - ux0) * 0.55;
                        pts[0] = ux0;
                        pts[1] = uy;
                        pts[2] = ux1;
                        pts[3] = uy;
                        ref var t = ref threads[0];
                        t.Start = 0;
                        t.Count = 2;
                        t.Color = threadColor;
                        t.Width = tw;
                        t.OverCount = 0;
                        threadCount = 1;
                    }
                    break;
            }
        }
        //  Threads behind the letters
        for (int i = 0; i < threadCount; ++i)
        {
            ref var t = ref threads[i];
            if (t.Count > 1)
                Stroke(ref g, pts.Slice(t.Start), 0, t.Count - 1, t.Color, t.Width);
        }
        for (int i = 0; i < threadCount; ++i)
        {
            ref var t = ref threads[i];
            var tp = pts.Slice(t.Start);
            for (int k = 0; k < t.OverCount; ++k)
            {
                var o = (i * MaxOver + k) * 2;
                Over(ref g, tp, t.Color, t.Width, over[o], over[o + 1], bg, gap);
            }
        }
        //  Letters, with a gap to the threads behind
        if (halo && (threadCount > 0) && (glyphs.Count > 0))
        {
            g.Append("<path d='");
            glyphs.Append(ref g);
            g.Append("' fill='");
            g.Append(bg);
            g.Append("' stroke='");
            g.Append(bg);
            g.Append("' stroke-width='");
            g.Append(gap * 2, FD);
            g.Append("' stroke-linejoin='round'/>");
        }
        //  Small sizes: slightly bolder letters (a third of a pixel)
        var bold = small ? U / px * 0.33 : 0;
        var all = int.MaxValue;
        switch (d.Letters)
        {
            case LetterStyle.TwoTone:
                Letters(ref g, glyphs, 0, 1, d.TwoToneFirst ?? pal.Main, bold);
                Letters(ref g, glyphs, 1, all, pal.AccentLetters, bold);
                break;
            case LetterStyle.Accent:
                Letters(ref g, glyphs, 0, all, pal.AccentLetters, bold);
                break;
            case LetterStyle.Tint:
                Letters(ref g, glyphs, 0, all, pal.Tint, bold);
                break;
            case LetterStyle.TintTwoTone:
                Letters(ref g, glyphs, 0, 1, d.TintFirst ?? pal.Main, bold);
                Letters(ref g, glyphs, 1, all, pal.Tint, bold);
                break;
            default:
                Letters(ref g, glyphs, 0, all, pal.Main, bold);
                break;
        }
        if (tile)
        {
            //  A thin edge, so the tile is visible on any background: one pixel for small sizes,
            //  a subtle tone on tone edge for large bright tiles (none for large dark tiles, no "outline" effect)
            var edge = small ? pal.Edge : pal.EdgeLarge;
            //  The edge of a wide tile is outside of the (square) mask
            if (wide)
                g.Append("</g>");
            if (!square && (edge != null))
            {
                var ew = small ? U / px : 0.012 * U;
                var h = ew * 0.5;
                if (circle && !wide)
                {
                    g.Append("<circle cx='128' cy='128' r='");
                    g.Append(128 - h, FD);
                }
                else
                {
                    g.Append("<rect x='");
                    g.Append(h, FD);
                    g.Append("' y='");
                    g.Append(h, FD);
                    g.Append("' width='");
                    g.Append(tileWidth - ew, FD);
                    g.Append("' height='");
                    g.Append(U - ew, FD);
                    g.Append("' rx='");
                    g.Append(Math.Max(0, radius - h), FD);
                }
                g.Append("' fill='none' stroke='");
                g.Append(pal.Edge);
                g.Append("' stroke-width='");
                g.Append(ew, FD);
                g.Append("'/>");
            }
            if (!wide)
                g.Append("</g>");
        }
        g.Append("</g>");
    }

    /// <summary>
    /// Add a point index range where a thread goes over other threads
    /// </summary>
    static void AddOver(Span<int> over, ref Thread t, int thread, int from, int to)
    {
        var c = t.OverCount;
        if (c >= MaxOver)
            throw new InvalidOperationException("Too many thread crossings!");
        var o = (thread * MaxOver + c) * 2;
        over[o] = from;
        over[o + 1] = to;
        t.OverCount = c + 1;
    }

    #endregion
}
