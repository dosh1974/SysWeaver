using System;
using System.Linq;
using System.Threading.Tasks;

namespace SysWeaver.Media
{
    public static partial class AudioArt
    {
        sealed partial class Painter
        {
            /// <summary>Half relative to its own range, half its rank (a series that is high all the time still shows its sections)</summary>
            static float[] RelativeRank(float[] v, float lo)
            {
                var r = Relative(v, lo);
                var idx = Enumerable.Range(0, v.Length).OrderBy(i => v[i]).ToArray();
                for (int k = 0; k < idx.Length; ++k)
                    r[idx[k]] = 0.5f * r[idx[k]] + 0.5f * k / Math.Max(1, idx.Length - 1);
                return r;
            }

            /// <summary>A series relative to its own range: the lo percentile maps to 0, the maximum to 1</summary>
            static float[] Relative(float[] v, float lo)
            {
                var l = Columns.Percentile(v, lo);
                var h = Math.Max(l + 0.02f, v.Length > 0 ? v.Max() : 1);
                var o = new float[v.Length];
                for (int i = 0; i < v.Length; ++i)
                    o[i] = Math.Clamp((v[i] - l) / (h - l), 0, 1);
                return o;
            }

            #region Halo

            /// <summary>The loudness over time as spokes around a ring (time runs clockwise from the top), the bass as an inner ring</summary>
            void Halo()
            {
                var cx = W * 0.5;
                var cy = H * 0.5;
                var minS = Math.Min(W, H);
                var r0 = minS * 0.2;
                //  (the spokes end within 46% of the smaller side: a margin all around)
                var len = minS * 0.26 - 3 * U;
                //  Spokes: about 5 units apart on the inner circle
                var n = Math.Clamp((int)(2 * Math.PI * r0 / (Rnd.Range(4.5, 7) * U)), 48, 300);
                var cols = new Columns(A, 0, A.Frames, n, 30);
                var level = Relative(SmoothSeries(cols.Level, 1), 0.05f);
                var bass = Relative(SmoothSeries(cols.BandMean(0, AudioAnalysis.BandCount / 5, true), 2), 0.05f);
                double Ang(double t) => -Math.PI / 2 + 2 * Math.PI * t;
                var arc = 2 * Math.PI * r0 / n;
                var halfW = Math.Max(0.6 * U, arc * Rnd.Range(0.22, 0.32));
                //  A variation: each spoke as a column of dots (an LED ring)
                //  (LED dots only where they are large enough to read)
                var dots = L.Variant % 2 == 1 && H / Ss >= 200;
                var glow = GetGlow();
                //  A dark inner disc (the voice ring reads on it)
                M.Capsule(cx, cy, cx, cy, r0 - 2 * U);
                M.Paint(I, L.BgTop * 0.6f, 0.75f, false);
                //  The start (12 o'clock): a small bright mark on the inner edge, time runs clockwise from it
                {
                    var my = cy - r0 + 0.5 * U;
                    var mw = Math.Max(1.5 * U, 0.9 * Ss);
                    M.Capsule(cx, my - 1.5 * U, cx, my + 8 * U, mw);
                    M.Paint(I, L.Highlight, 0.8f, true);
                    M.Capsule(cx, my - 1.5 * U, cx, my + 8 * U, mw * 2.5);
                    M.Paint(GetGlow(), L.Highlight, 0.5f, true);
                }
                var dark = L.Primary * 0.32f;
                for (int i = 0; i < n; ++i)
                {
                    var a = Ang((i + 0.5) / n);
                    var ca = Math.Cos(a);
                    var sa = Math.Sin(a);
                    var lv = Math.Pow(level[i], 1.15);
                    //  (a minimum length: the outline stays round, no empty sectors)
                    var l = Math.Max(1.5 * U, (0.35 + 0.65 * lv) * len);
                    var ra = r0 + 3 * U;
                    var rb = ra + l;
                    var tone = (float)N01(cols.Centroid[i], 8.5, 11.5);
                    var tip = Rgb.Lerp(Rgb.Lerp(L.Primary, L.Highlight, 0.3f), L.Secondary, 0.35f * tone) * (float)(0.6 + 0.4 * lv);
                    void Shape()
                    {
                        if (!dots)
                        {
                            M.Capsule(cx + ca * ra, cy + sa * ra, cx + ca * rb, cy + sa * rb, halfW);
                            return;
                        }
                        //  (dots a little larger than the spoke width, on a fixed radial grid: the rings line up)
                        var dr = halfW * 1.15;
                        var stepR = dr * 3.2;
                        for (var r = ra + dr; r <= rb + dr * 0.5; r += stepR)
                            M.Capsule(cx + ca * r, cy + sa * r, cx + ca * r, cy + sa * r, dr);
                    }
                    Func<int, int, Rgb> col = (x, y) =>
                    {
                        var d = Math.Sqrt((x + 0.5 - cx) * (x + 0.5 - cx) + (y + 0.5 - cy) * (y + 0.5 - cy));
                        var t = (float)Math.Clamp((d - ra) / Math.Max(1, l), 0, 1);
                        return Rgb.Lerp(dark, tip, t * t);
                    };
                    Shape();
                    M.Paint(glow, col, 0.45f, true);
                    Shape();
                    M.Paint(I, col, 0.95f, false);
                }
                HaloVoice(cols, cx, cy, r0);
            }

            /// <summary>The voice as a thin ring inside the halo: a larger ring for a higher voice, lit where there is singing</summary>
            void HaloVoice(Columns c, double cx, double cy, double r0)
            {
                //  (not over a DJ mix or a live set: a lead synth reads as a voice there)
                var vis = (float)(N01(L.Vocal, 0.6, 0.85) * (1 - N01(L.Duration, 900, 1200)));
                var n = c.Count;
                if (vis <= 0 || n < 8)
                    return;
                var lit = VoiceLit(c);
                var vp = c.Pitch.Where(x => !float.IsNaN(x)).ToArray();
                var med = vp.Length > 0 ? Columns.Percentile(vp, 0.5f) : 8.0f;
                var register = 0.3 * N01(med, 7.3, 8.9) + 0.7 * L.Female;
                var rv = r0 * (0.4 + 0.3 * register);
                //  The melody moves the ring in and out (held over the gaps, smoothed)
                var p = new float[n];
                float last = med;
                for (int i = 0; i < n; ++i)
                {
                    var x = c.Pitch[i];
                    if (!float.IsNaN(x) && Math.Abs(x - med) < 1.0f)
                        last = x;
                    p[i] = last;
                }
                p = SmoothSeries(SmoothSeries(SmoothSeries(p, Math.Max(3, n / 20)), Math.Max(3, n / 20)), Math.Max(2, n / 40));
                //  (the melody over the voice's own range: the ring is short, a few semitones already shape it, it never is a plain circle)
                var pr = Math.Max(0.06f, 0.5f * (Columns.Percentile(p, 0.9f) - Columns.Percentile(p, 0.1f)));
                var pm = Columns.Percentile(p, 0.5f);
                //  A clean closed circle, gently breathing with the melody (no modulation where the start meets the end)
                var steps = 720;
                var xs = new double[steps + 1];
                var ys = new double[steps + 1];
                for (int s = 0; s <= steps; ++s)
                {
                    var t = (double)s / steps;
                    var a = -Math.PI / 2 + 2 * Math.PI * t;
                    var ends = Smooth01((float)(Math.Min(t, 1 - t) / 0.06));
                    var r = rv + r0 * 0.07 * ends * Math.Tanh((p[Math.Clamp((int)(t * n), 0, n - 1)] - pm) / pr);
                    xs[s] = cx + Math.Cos(a) * r;
                    ys[s] = cy + Math.Sin(a) * r;
                }
                //  (dim where there's no singing: fades, never gaps)
                float LitAt(int x, int y)
                {
                    var a = Math.Atan2(y + 0.5 - cy, x + 0.5 - cx) + Math.PI / 2;
                    if (a < 0)
                        a += 2 * Math.PI;
                    var t = a / (2 * Math.PI);
                    return 0.45f + 0.55f * lit[Math.Clamp((int)(t * n), 0, n - 1)];
                }
                var width = VoiceWidth;
                M.Polyline(xs, ys, width * 2.5);
                M.Paint(GetGlow(), (x, y) => L.Thread * LitAt(x, y), vis * 0.45f, true);
                M.Polyline(xs, ys, width);
                M.Paint(I, (x, y) => L.Thread * LitAt(x, y), vis, true);
            }

            #endregion//Halo

            #region Flow

            /// <summary>Frequency ranges as flowing streams stacked around the middle (treble on top, bass at the bottom)</summary>
            void Flow()
            {
                var (x0, x1) = PlotX();
                var pw = x1 - x0;
                var cols = new Columns(A, 0, A.Frames, pw, 30);
                var bc = AudioAnalysis.BandCount;
                var groups = 6;
                var sm = Math.Max(2, (int)(pw / 110.0 * (1 + 1.5 * L.Smooth)));
                //  (half the real loudness: quiet intros and outros stay visible, no pinched ends)
                var rel = Relative(cols.Level, 0.05f);
                var level = SmoothSeries(rel.Select((v, i) => 0.7f * v + 0.3f * Math.Clamp(cols.Level[i], 0, 1)).ToArray(), sm);
                var e = new float[groups][];
                for (int g = 0; g < groups; ++g)
                {
                    //  (half relative to the band's own range, half its real level: a heavy bass shows)
                    var mr = cols.BandMean(g * bc / groups, (g + 1) * bc / groups, true);
                    var ma = cols.BandMean(g * bc / groups, (g + 1) * bc / groups, false);
                    e[g] = SmoothSeries(mr.Select((v, i) => 0.35f * v + 0.65f * ma[i]).ToArray(), sm);
                }
                //  The thickness of each stream: its band level, scaled by the loudness
                var th = new double[groups, pw];
                var total = new double[pw];
                for (int c = 0; c < pw; ++c)
                    for (int g = 0; g < groups; ++g)
                    {
                        var v = (0.15 + 0.85 * e[g][c]) * (0.08 + 0.92 * level[c]);
                        th[g, c] = v;
                        total[c] += v;
                    }
                //  The stack is shifted by the balance of the treble (top three) and the bass (bottom three) streams, against the song's own usual balance,
                //  and by how bright the whole song is: a bass heavy song hangs low, a bright one rises, a brighter part lifts (the outline is not a mirror)
                var bal = new float[pw];
                for (int c = 0; c < pw; ++c)
                {
                    var upper = 0.0;
                    for (int g = groups / 2; g < groups; ++g)
                        upper += th[g, c];
                    bal[c] = (float)((2 * upper - total[c]) / Math.Max(1e-6, total[c]));
                }
                var balMed = Columns.Percentile(bal, 0.5f);
                var shift = bal.Select(b => Math.Clamp(1.6 * (b - balMed) + 0.5 * (L.Bright - 0.5), -0.3, 0.3)).ToArray();
                var maxHalf = 1e-6;
                for (int c = 0; c < pw; ++c)
                    maxHalf = Math.Max(maxHalf, total[c] * (0.5 + Math.Abs(shift[c])));
                //  (with a voice the streams move down a little: the voice has its own band above them)
                var vocal = L.Vocal > 0.6;
                var scale = H * (vocal ? 0.27 : 0.31) / maxHalf;
                var yc = H * (vocal ? 0.57 : 0.5);
                //  Gently tapered ends
                var taper = pw * 0.008;
                var tops = new double[groups + 1, pw];
                for (int c = 0; c < pw; ++c)
                {
                    var tp = Smooth01((float)(Math.Min(c, pw - 1 - c) / taper));
                    var y = yc - total[c] * (0.5 + shift[c]) * scale * tp;
                    for (int g = groups - 1; g >= 0; --g)
                    {
                        tops[groups - 1 - g, c] = y;
                        y += th[g, c] * scale * tp;
                    }
                    tops[groups, c] = y;
                }
                //  (the shape tilts, the frame stays balanced: the whole stack is centered again)
                {
                    double yMin = double.MaxValue, yMax = double.MinValue;
                    for (int c = 0; c < pw; ++c)
                    {
                        yMin = Math.Min(yMin, tops[0, c]);
                        yMax = Math.Max(yMax, tops[groups, c]);
                    }
                    var dy = yc - 0.5 * (yMin + yMax);
                    for (int g = 0; g <= groups; ++g)
                        for (int c = 0; c < pw; ++c)
                            tops[g, c] += dy;
                }
                var glow = GetGlow();
                var xs = new double[pw];
                var ys = new double[pw];
                //  Modern songs: the streams as separate ribbons with a dark gap between them (traditional songs: one body)
                var gap = L.Modern > 0.6 ? Math.Max(1.5 * U, H * 0.006) : 0;
                var gc = new double[pw];
                if (gap > 0)
                    for (int c = 0; c < pw; ++c)
                    {
                        //  (the gap shrinks where the stack is thin, so the ends stay closed)
                        gc[c] = gap * Math.Min(1, (tops[groups, c] - tops[0, c]) / (H * 0.1));
                        for (int k = 0; k <= groups; ++k)
                            tops[k, c] += (k - groups * 0.5) * gc[c];
                    }
                for (int k = 0; k < groups; ++k)
                {
                    //  k = 0 is the top (treble) stream
                    var t = (float)k / (groups - 1);
                    //  (one hue family: from the primary a little towards the accent)
                    var cc = Rgb.Lerp(L.Blend(0.2f * (1 - t)), L.Highlight, 0.15f * (1 - t));
                    for (int c = 0; c < pw; ++c)
                        M.Span(x0 + c, tops[k, c], tops[k + 1, c] - gc[c]);
                    var kk = k;
                    M.Paint(I, (x, y) =>
                    {
                        var c = Math.Clamp(x - x0, 0, pw - 1);
                        var a = tops[kk, c];
                        var b = tops[kk + 1, c];
                        var f = (float)Math.Clamp((y + 0.5 - a) / Math.Max(1, b - a), 0, 1);
                        //  Lighter at the top edge of each stream
                        return cc * (0.3f + 0.45f * (1 - f) * (1 - f));
                    }, 0.95f, false);
                    for (int c = 0; c < pw; ++c)
                    {
                        xs[c] = x0 + c + 0.5;
                        ys[c] = tops[k, c];
                    }
                    M.Polyline(xs, ys, 0.6 * U);
                    M.Paint(I, Rgb.Lerp(cc, L.Highlight, 0.3f), 0.55f, true);
                    M.Polyline(xs, ys, 0.6 * U);
                    M.Paint(glow, cc, 0.35f, true);
                }
                VoiceThread(cols, x0, H * 0.06, H * 0.24);
            }

            #endregion//Flow

            #region Pixels

            /// <summary>The spectrum over time on an LED dot matrix (bass at the bottom), the hits glowing hot</summary>
            void Pixels()
            {
                var (x0, x1) = PlotX();
                var pw = x1 - x0;
                var vocal = L.Vocal > 0.6;
                var top = H * (vocal ? 0.27 : 0.16);
                var bottom = H * 0.86;
                //  (bold LEDs: at most about 45 columns, every lit one clearly above the unlit ones)
                var rows = Math.Clamp((int)Math.Round((bottom - top) / (Rnd.Range(24, 31) * U)), 6, 22);
                var pitch = (bottom - top) / rows;
                var count = Math.Max(8, (int)(pw / pitch));
                var px = (double)pw / count;
                var cols = new Columns(A, 0, A.Frames, count, 30);
                var level = RelativeRank(SmoothSeries(cols.Level, 1), 0.05f);
                var bc = AudioAnalysis.BandCount;
                var round = Rnd.Next() < 0.5;
                var hue = Rnd.Next() < 0.5 ? L.Primary : L.Secondary;
                var rad = Math.Min(px, pitch) * Rnd.Range(0.3, 0.38);
                var glow = GetGlow();
                for (int c = 0; c < count; ++c)
                {
                    var x = x0 + (c + 0.5) * px;
                    //  A level meter: lit up to the loudness (relative to the song), each LED as bright as its band
                    var lit = (0.08 + 0.92 * Math.Pow(level[c], 1.5)) * rows;
                    for (int r = 0; r < rows; ++r)
                    {
                        var band = (r + 0.5) / rows * (bc - 1);
                        var y = bottom - (r + 0.5) * pitch;
                        var inside = (float)Math.Clamp(lit - r, 0, 1);
                        var peakDot = r == (int)Math.Max(0, Math.Ceiling(lit) - 1) && lit > 0.5;
                        var on = inside * (0.3f + 0.45f * cols.SpecRelAt(c, band)) + (peakDot ? 0.45f : 0);
                        on = Math.Min(1, on);
                        var rowC = Rgb.Lerp(hue * 0.9f, Rgb.Lerp(hue, L.Highlight, 0.35f), (float)r / Math.Max(1, rows - 1));
                        //  (additive: no dark discs over the glow; the unlit LEDs barely there)
                        var colr = Rgb.Lerp(rowC * 0.03f, Rgb.Lerp(rowC, L.Highlight, Math.Max(0, on - 0.75f) * 2.4f), on);
                        if (round)
                            M.Capsule(x, y, x, y, rad);
                        else
                            M.RoundRect(x - rad, y - rad, x + rad, y + rad, rad * 0.35);
                        M.Paint(I, colr, 1, true);
                        if (on > 0.25f)
                            Light(glow, x, y, rad * 1.3, rowC, (on - 0.25f) * 0.5f);
                    }
                }
                if (vocal)
                    VoiceThread(new Columns(A, 0, A.Frames, pw, 30), x0, H * 0.06, top - H * 0.03);
            }

            #endregion//Pixels
        }
    }
}
