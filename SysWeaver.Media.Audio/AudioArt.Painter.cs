using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SysWeaver.Media
{
    public static partial class AudioArt
    {
        /// <summary>Paints a sound in its style</summary>
        sealed partial class Painter
        {
            public Painter(AudioAnalysis a, Look look, Img img, int ss)
            {
                A = a;
                L = look;
                I = img;
                W = img.W;
                H = img.H;
                //  Small images (rendered larger, ss times) get bolder details: lines stay at least about half an output pixel wide
                U = Math.Max(Math.Min(W, H) / 720.0, ss * 0.35);
                Rnd = new Rng(look.Seed ^ 0xA5A5A5A5UL);
                M = new Mask(W, H);
                Ss = ss;
            }

            /// <summary>The supersampling factor (render pixels per output pixel)</summary>
            readonly int Ss;

            readonly AudioAnalysis A;
            readonly Look L;
            readonly Img I;
            readonly int W, H;
            /// <summary>The size unit: 1 at 720 pixels (the smaller side), larger for small images</summary>
            readonly double U;
            readonly Rng Rnd;
            readonly Mask M;
            Img Glow;

            Img GetGlow() => Glow ??= new Img(W, H);

            public void Paint()
            {
                Background();
                switch (L.Style)
                {
                    case Styles.NeonBars:
                        NeonBars();
                        break;
                    case Styles.Aurora:
                        Aurora();
                        break;
                    case Styles.Ridges:
                        Ridges();
                        break;
                    case Styles.Silhouette:
                        Silhouette();
                        break;
                    case Styles.Constellation:
                        Constellation();
                        break;
                    case Styles.Halo:
                        Halo();
                        break;
                    case Styles.Flow:
                        Flow();
                        break;
                    case Styles.Pixels:
                        Pixels();
                        break;
                    default:
                        Spectrogram();
                        break;
                }
                if (Glow != null)
                {
                    Glow.Blur(9 * U);
                    I.AddImage(Glow, 0.85f);
                }
                Finish();
            }

            #region Common

            /// <summary>The plot area: left and right pixel</summary>
            (int X0, int X1) PlotX()
            {
                var m = (int)Math.Round(W * 0.045);
                return (m, W - m);
            }

            /// <summary>The background color of a pixel (without the nebula)</summary>
            Rgb BgAt(int x, int y)
            {
                var t = (float)y / Math.Max(1, H - 1);
                return Rgb.Lerp(L.BgTop, L.BgBottom, t * t * (3 - 2 * t));
            }

            void Background()
            {
                //  One family: a near black gradient, a soft glow tinted by the key behind the subject and a faint color wash
                var seed = (uint)L.Seed;
                var sc = 1.4f / (float)Math.Min(W, H);
                var tint = (L.Style == Styles.Aurora ? Rgb.OkLch(0.6, 0.06, Cool(L.Hue + 40)) : Rgb.Lerp(L.Primary, L.Secondary, 0.35f)) * 0.025f;
                var ox = (float)Rnd.Range(0, 100);
                var oy = (float)Rnd.Range(0, 100);
                var gx = W * 0.5f;
                var gy = H * 0.58f;
                var bgGlow = L.Style == Styles.Aurora ? Rgb.OkLch(0.17, 0.035, Cool(L.Hue)) : L.BgGlow;
                var gr = 1f / (0.75f * (float)Math.Sqrt(W * (double)W + H * (double)H) * 0.5f);
                Parallel.For(0, H, y =>
                {
                    var o = y * W;
                    var dy = (y - gy) * gr * 1.6f;
                    for (int x = 0; x < W; ++x)
                    {
                        var c = BgAt(x, y);
                        var dx = (x - gx) * gr;
                        c = c + bgGlow * (MathF.Exp(-(dx * dx + dy * dy) * 2.2f) * 0.55f);
                        var n1 = Noise.Fbm(x * sc + ox, y * sc + oy, seed, 2);
                        c = c + tint * Smooth01((n1 - 0.35f) * 1.5f);
                        I.Set(o + x, c);
                    }
                });
                Bg = new Img(W, H);
                Array.Copy(I.R, Bg.R, I.R.Length);
                Array.Copy(I.G, Bg.G, I.G.Length);
                Array.Copy(I.B, Bg.B, I.B.Length);
            }

            /// <summary>The painted background (before the subject)</summary>
            Img Bg;

            /// <summary>The painted background color of a pixel</summary>
            Rgb BgPix(int x, int y) => Bg.Get(Math.Clamp(y, 0, H - 1) * W + Math.Clamp(x, 0, W - 1));

            /// <summary>Aurora colors: a hue mapped to the cool range (green, teal, blue, violet, pink), never brown</summary>
            static double Cool(double h) => 125 + ((h % 360 + 360) % 360) / 360 * 235;

            static float Smooth01(float x)
            {
                x = Math.Clamp(x, 0, 1);
                return x * x * (3 - 2 * x);
            }

            /// <summary>Vignette</summary>
            void Finish()
            {
                var strength = 0.42f;
                var cx = W * 0.5f;
                var cy = H * 0.5f;
                var inv = 1f / (float)Math.Sqrt(cx * cx + cy * cy);
                Parallel.For(0, H, y =>
                {
                    var o = y * W;
                    var dy = (y - cy) * inv;
                    for (int x = 0; x < W; ++x)
                    {
                        var dx = (x - cx) * inv;
                        var r2 = dx * dx * 0.8f + dy * dy * 1.2f;
                        var v = 1 - strength * MathF.Pow(r2, 1.4f);
                        var i = o + x;
                        I.R[i] *= v;
                        I.G[i] *= v;
                        I.B[i] *= v;
                    }
                });
            }

            /// <summary>A soft round light (additive)</summary>
            void Light(Img img, double x, double y, double radius, Rgb c, float a)
            {
                var r = radius * 3;
                var x0 = Math.Max(0, (int)(x - r));
                var x1 = Math.Min(W, (int)(x + r) + 1);
                var y0 = Math.Max(0, (int)(y - r));
                var y1 = Math.Min(H, (int)(y + r) + 1);
                var inv = 1.0 / (radius * radius);
                for (int yy = y0; yy < y1; ++yy)
                {
                    var dy = yy + 0.5 - y;
                    for (int xx = x0; xx < x1; ++xx)
                    {
                        var dx = xx + 0.5 - x;
                        var v = (float)Math.Exp(-(dx * dx + dy * dy) * inv) * a;
                        if (v > 0.002f)
                            img.Add(yy * W + xx, c, v);
                    }
                }
            }

            /// <summary>A star glint: a core and four thin spikes</summary>
            void Glint(double x, double y, double size, Rgb c, float a)
            {
                Light(I, x, y, size * 0.35, c, a * 1.4f);
                Light(GetGlow(), x, y, size * 0.8, c, a * 0.8f);
                var len = size * 3.2;
                M.Capsule(x - len, y, x + len, y, 0.45 * U, 1);
                M.Capsule(x, y - len * 0.75, x, y + len * 0.75, 0.45 * U, 1);
                M.Paint(I, (px, py) =>
                {
                    var d = Math.Max(Math.Abs(px + 0.5 - x) / len, Math.Abs(py + 0.5 - y) / (len * 0.75));
                    return c * (float)Math.Pow(Math.Max(0, 1 - d), 2.5);
                }, a, true);
            }

            /// <summary>The strongest onsets (columns), at most count, at least minGap columns apart</summary>
            static List<int> TopOnsets(Columns c, int count, int minGap, float minStrength)
            {
                var idx = Enumerable.Range(0, c.Count).Where(i => c.Flux[i] >= minStrength && c.Level[i] > 0.25f).OrderByDescending(i => c.Flux[i] * (0.5f + c.Level[i])).ToList();
                var picked = new List<int>();
                foreach (var i in idx)
                {
                    if (picked.Count >= count)
                        break;
                    if (picked.Any(p => Math.Abs(p - i) < minGap))
                        continue;
                    picked.Add(i);
                }
                return picked;
            }

            /// <summary>How lit the voice is per column: where there is singing (fades in and out, no short gaps)</summary>
            static float[] VoiceLit(Columns c)
            {
                var n = c.Count;
                var voiced = SmoothSeries(c.Voiced, Math.Max(2, n / 70));
                var vTop = Math.Max(0.05f, Columns.Percentile(voiced, 0.97f));
                var lit = new float[n];
                for (int i = 0; i < n; ++i)
                    lit[i] = Smooth01((voiced[i] / vTop - 0.4f) / 0.4f) * (0.25f + 0.75f * Math.Min(1, c.Level[i] * 1.5f));
                //  (short gaps are bridged: a line, not dashes)
                lit = Closing(lit, Math.Max(2, n / 24));
                lit = SmoothSeries(SmoothSeries(lit, Math.Max(2, n / 40)), Math.Max(2, n / 40));
                //  (pauses up to about a seventh of the length: dimmed, not a hole; longer instrumental parts have no voice)
                var bridged = Closing(lit, Math.Max(2, n / 14));
                for (int i = 0; i < n; ++i)
                    lit[i] = Math.Max(lit[i], 0.3f * bridged[i]);
                //  (never past the end of the music, nor over silence)
                var sound = SmoothSeries(c.Level.Select(x => Smooth01(x * 8)).ToArray(), Math.Max(1, n / 120));
                for (int i = 0; i < n; ++i)
                    lit[i] *= sound[i];
                return lit;
            }

            /// <summary>A morphological closing (the maximum, then the minimum over a window): fills dips narrower than the window</summary>
            static float[] Closing(float[] v, int radius)
            {
                static float[] Run(float[] s, int r, bool max)
                {
                    var n = s.Length;
                    var o = new float[n];
                    for (int i = 0; i < n; ++i)
                    {
                        var m = s[i];
                        for (int j = Math.Max(0, i - r), je = Math.Min(n - 1, i + r); j <= je; ++j)
                            m = max ? Math.Max(m, s[j]) : Math.Min(m, s[j]);
                        o[i] = m;
                    }
                    return o;
                }
                return Run(Run(v, radius, true), radius, false);
            }

            /// <summary>The half width of the voice line: the line is at least about 1 output pixel wide</summary>
            double VoiceWidth => Math.Max(1.15 * U, 0.45 * Ss);

            /// <summary>
            /// The voice (only for vocals): a glowing line at the height of the voice's register (higher voices higher), gently following the
            /// melody, lit where there is singing
            /// </summary>
            void VoiceThread(Columns c, int x0, double yHigh, double yLow)
            {
                //  (not over a DJ mix or a live set: a lead synth reads as a voice there)
                var vis = (float)(N01(L.Vocal, 0.6, 0.85) * (1 - N01(L.Duration, 900, 1200)));
                var n = c.Count;
                if (vis <= 0 || n < 8)
                    return;
                var lit = VoiceLit(c);
                //  The register: the median pitch of the voiced parts and the voice model
                var vp = c.Pitch.Where(x => !float.IsNaN(x)).ToArray();
                var med = vp.Length > 0 ? Columns.Percentile(vp, 0.5f) : 8.0f;
                var register = 0.3 * N01(med, 7.3, 8.9) + 0.7 * L.Female;
                //  (the band is the voice's own: higher voices higher in it, the melody moves within it)
                var yc = yLow + (yHigh - yLow) * (0.25 + 0.5 * register);
                //  The melody: pitch held over the gaps, heavily smoothed, limited around the register
                var p = new float[n];
                float last = med;
                for (int i = 0; i < n; ++i)
                {
                    var x = c.Pitch[i];
                    if (!float.IsNaN(x) && Math.Abs(x - med) < 1.0f)
                        last = x;
                    p[i] = last;
                }
                p = SmoothSeries(SmoothSeries(p, Math.Max(2, n / 45)), Math.Max(2, n / 90));
                //  (over the voice's own range, at least about an octave: flat singing stays flat)
                var pm = Columns.Percentile(p, 0.5f);
                var pr = Math.Max(0.4f, 0.5f * (Columns.Percentile(p, 0.92f) - Columns.Percentile(p, 0.08f)));
                var bend = Math.Abs(yHigh - yLow) * 0.24;
                var xs = new double[n];
                var ys = new double[n];
                for (int i = 0; i < n; ++i)
                {
                    xs[i] = x0 + i + 0.5;
                    ys[i] = Math.Clamp(yc - Math.Tanh((p[i] - pm) / pr) * bend, Math.Min(yHigh, yLow), Math.Max(yHigh, yLow));
                }
                var width = VoiceWidth;
                Rgb At(int x) => L.Thread * lit[Math.Clamp(x - x0, 0, n - 1)];
                //  A dark halo keeps it readable on anything
                M.Polyline(xs, ys, width * 3.5);
                M.Paint(I, (_, _) => L.BgTop, (x, _) => vis * 0.35f * lit[Math.Clamp(x - x0, 0, n - 1)]);
                M.Polyline(xs, ys, width * 2.5);
                M.Paint(GetGlow(), (x, _) => At(x), vis * 0.3f, true);
                M.Polyline(xs, ys, width);
                M.Paint(I, (x, _) => At(x), vis, true);
                M.Polyline(xs, ys, width * 0.4);
                M.Paint(I, (x, _) => L.Highlight * lit[Math.Clamp(x - x0, 0, n - 1)], vis * 0.6f, true);
            }

            #endregion//Common

            #region Neon bars

            void NeonBars()
            {
                var (x0, x1) = PlotX();
                var pw = x1 - x0;
                var floorY = H * 0.74;
                //  The bars stay below the voice (if any)
                double maxH = H * (L.Vocal > 0.6 ? 0.42 : 0.52);
                var dur = Math.Max(0.01, A.Duration);
                //  Bars on the beat grid: as many beats per bar as needed to make the bars wide enough
                var beat = L.Bpm > 30 ? 60.0 / L.Bpm : 0.5;
                var minBar = Math.Max(Rnd.Range(11, 24) * U, pw / Rnd.Range(28, 40));
                var k = 1;
                while (k < 4096 && pw / (dur / (beat * k)) < minBar)
                    k *= 2;
                var barSec = beat * k;
                var pxPerSec = pw / dur;
                var start = A.BeatPhase % barSec - barSec;
                var cols = new Columns(A, 0, A.Frames, pw, 30);
                var gap = Rnd.Range(0.18, 0.45);
                var round = L.Variant % 3 == 0 ? 0.5 : 0.15 + 0.35 * Rnd.Next();
                var barPrimary = Rnd.Next() < 0.5;
                var barC = barPrimary ? L.Primary : L.Secondary;
                var bars = new List<(double X0, double X1, double Level, double Tone, double Hit)>();
                for (var t = start; t < dur; t += barSec)
                {
                    var bx0 = x0 + Math.Max(0, t) * pxPerSec;
                    var bx1 = x0 + Math.Min(dur, t + barSec) * pxPerSec;
                    //  (no partial bars at the start and end)
                    if (bx1 - bx0 < Math.Max(2 * U, barSec * pxPerSec * 0.6))
                        continue;
                    int c0 = (int)(bx0 - x0), c1 = Math.Min(pw, (int)Math.Ceiling(bx1 - x0));
                    double lv = 0, tone = 0, hit = 0;
                    for (int c = c0; c < c1; ++c)
                    {
                        lv += cols.Level[c];
                        tone += cols.Centroid[c];
                        hit = Math.Max(hit, cols.Flux[c]);
                    }
                    var cn = Math.Max(1, c1 - c0);
                    bars.Add((bx0, bx1, lv / cn, N01(tone / cn, 8.5, 11.5), hit));
                }
                //  Relative levels: the quietest bars low, the loudest high (a song that is loud all the time still shows its sections)
                if (bars.Count > 2)
                {
                    var lvs = bars.Select(b => (float)b.Level).ToArray();
                    var lo = Columns.Percentile(lvs, 0.05f);
                    var hi = lvs.Max();
                    var sorted = (float[])lvs.Clone();
                    Array.Sort(sorted);
                    if (hi - lo > 0.01)
                        for (int i = 0; i < bars.Count; ++i)
                        {
                            var b = bars[i];
                            //  Half the level, half the rank among the bars
                            var r = Math.Clamp((b.Level - lo) / (hi - lo), 0, 1);
                            var rank = Math.Clamp((double)Array.BinarySearch(sorted, (float)b.Level) / Math.Max(1, sorted.Length - 1), 0, 1);
                            var mapped = b.Level < lo ? 0.2 * b.Level / Math.Max(0.01, lo) : 0.2 + 0.8 * (0.5 * r + 0.5 * rank);
                            bars[i] = (b.X0, b.X1, Math.Clamp(mapped, 0.03, 1), b.Tone, b.Hit);
                        }
                }
                //  The floor: a low haze and a dim perspective grid, tinted like the bars
                var horizon = Rgb.Lerp(barC, L.Highlight * 0.5f, 0.5f) * 0.1f;
                for (int y = 0; y < H; ++y)
                {
                    var dy = (y - floorY) / (H * 0.07);
                    var v = (float)Math.Exp(-dy * dy);
                    if (v < 0.01f)
                        continue;
                    for (int x = 0; x < W; ++x)
                        I.Add(y * W + x, horizon, v);
                }
                {
                    var gridA = 0.1f;
                    var vx = W * 0.5;
                    for (int i = 1; i <= 9; ++i)
                    {
                        var t = Math.Pow(i / 9.0, 2.0);
                        var y = floorY + (H - floorY) * t;
                        M.Capsule(0, y, W, y, 0.5 * U);
                    }
                    for (int i = -14; i <= 14; ++i)
                        M.Capsule(vx + i * W * 0.012, floorY, vx + i * W * 0.14, H, 0.5 * U);
                    M.Paint(I, (x, y) => barC * (float)Math.Pow(Math.Max(0, (y - floorY) / (H - floorY)), 0.7), gridA, true);
                }
                var glow = GetGlow();
                //  An analogous ramp: dark primary at the floor, the light primary at the top (the accent only tints the tops)
                var dark = barC * 0.22f;
                var lit = Rgb.Lerp(barC, L.Highlight, 0.25f);
                foreach (var b in bars)
                {
                    var w = b.X1 - b.X0;
                    var bx0 = b.X0 + w * gap * 0.5;
                    var bx1 = b.X1 - w * gap * 0.5;
                    var hgt = Math.Max(2 * U, Math.Pow(b.Level, 1.2) * maxH);
                    var top = floorY - hgt;
                    var r = (bx1 - bx0) * round;
                    var highC = Rgb.Lerp(lit, barPrimary ? L.Secondary : L.Primary, (float)(0.25 * b.Tone)) * (float)(0.45 + 0.55 * b.Level);
                    Func<int, int, Rgb> col = (x, y) =>
                    {
                        var t = (float)Math.Clamp((floorY - y) / hgt, 0, 1);
                        return Rgb.Lerp(dark, highC, t * t * t);
                    };
                    var seg = Math.Max(3 * U, (bx1 - bx0) * 0.42);
                    //  (a variation: solid pills, no segments)
                    var segs = w > 9 * U && L.Variant % 3 != 0;
                    void Shape()
                    {
                        if (!segs)
                            M.RoundRect(bx0, top, bx1, floorY, r);
                        else
                        {
                            for (var y = floorY; y > top; y -= seg)
                                M.RoundRect(bx0, Math.Max(top, y - seg * 0.72), bx1, y, r * 0.5);
                        }
                    }
                    Shape();
                    M.Paint(glow, col, 0.5f, true);
                    Shape();
                    M.Paint(I, col, 0.92f, false);
                    //  Bright caps
                    var capH = Math.Max(1.5 * U, (bx1 - bx0) * 0.16);
                    M.RoundRect(bx0, top, bx1, top + capH, r);
                    M.Paint(I, L.Highlight, (float)(0.4 + 0.5 * b.Hit) * (float)(0.5 + 0.5 * b.Level), true);
                    M.RoundRect(bx0, top, bx1, top + 3 * U, r);
                    M.Paint(glow, L.Highlight, (float)(0.5 + 0.5 * b.Hit) * (float)(0.4 + 0.6 * b.Level), true);
                    //  The reflection
                    var rh = Math.Min(hgt * 0.4, H - floorY);
                    M.RoundRect(bx0, floorY + 2 * U, bx1, floorY + 2 * U + rh, r);
                    M.Paint(I, (x, y) => col(x, (int)(2 * floorY - y)) * (float)Math.Pow(Math.Max(0, 1 - (y - floorY) / rh), 2), 0.22f, true);
                }
                //  The voice following the tops of the bars
                var surf = new double[pw];
                Array.Fill(surf, floorY);
                foreach (var b in bars)
                {
                    var hgt = Math.Max(2 * U, Math.Pow(b.Level, 1.2) * maxH);
                    for (int c = Math.Max(0, (int)(b.X0 - x0)); c < Math.Min(pw, (int)Math.Ceiling(b.X1 - x0)); ++c)
                        surf[c] = floorY - hgt;
                }
                var env = new float[pw];
                var win = Math.Max(2, (int)(barSec * pxPerSec * 1.5));
                for (int c = 0; c < pw; ++c)
                {
                    var m = floorY;
                    for (int d = Math.Max(0, c - win); d <= Math.Min(pw - 1, c + win); ++d)
                        m = Math.Min(m, surf[d]);
                    env[c] = (float)m;
                }
                env = SmoothSeries(SmoothSeries(env, win), win);
                //  (the voice in its own band above the tallest bar)
                VoiceThread(cols, x0, H * 0.06, floorY - maxH - H * 0.06);
            }

            #endregion//Neon bars

            #region Aurora

            void Aurora()
            {
                //  Stars
                var count = (int)(W * H / (4200 * U * U));
                for (int i = 0; i < count; ++i)
                {
                    var x = Rnd.Next() * W;
                    var y = Math.Pow(Rnd.Next(), 1.4) * H * 0.75;
                    var b = (float)Math.Pow(Rnd.Next(), 6);
                    var r = (0.5 + 1.0 * b) * U;
                    Light(I, x, y, r, L.Highlight, 0.18f + 0.9f * b);
                }
                var (x0, x1) = PlotX();
                var pw = W;
                var cols = new Columns(A, -A.Frames * (double)x0 / (x1 - x0), A.Frames * (1 + (double)x0 / (x1 - x0)), pw, 30);
                var bc = AudioAnalysis.BandCount;
                var glow = GetGlow();
                //  The loudness over time drives the height and brightness of every curtain (quiet parts are low and dim)
                var level = SmoothSeries(cols.Level, Math.Max(2, pw / 90));
                {
                    //  (relative to the range of this sound, so the sections show)
                    var lo = Columns.Percentile(level, 0.1f);
                    var hi = Math.Max(lo + 0.05f, level.Max());
                    for (int i = 0; i < level.Length; ++i)
                        level[i] = 0.3f * level[i] + 0.7f * Math.Clamp((level[i] - lo) / (hi - lo), 0, 1);
                }
                //  Ribbons: the back ribbon is the treble, the front ribbon the bass
                var groups = 2;
                var hues = new[] { Cool(L.AccentHue), Cool(L.Hue) };
                var featherW = W * 0.09;
                //  (with a voice the curtains fade out below its band: the voice never crosses them)
                var voiceBand = L.Vocal > 0.6 ? H * 0.24 : 0;
                for (int g = 0; g < groups; ++g)
                {
                    var e = cols.BandMean(g == 0 ? bc / 2 : 0, g == 0 ? bc : bc / 2, true);
                    e = SmoothSeries(e, Math.Max(2, pw / 70));
                    var eTop = Math.Max(0.05f, Columns.Percentile(e, 0.98f));
                    var baseY = H * (0.6 + 0.05 * g);
                    var f1 = Rnd.Range(0.7, 1.6);
                    var f2 = Rnd.Range(2.2, 3.8);
                    var p1 = Rnd.Range(0, Math.PI * 2);
                    var p2 = Rnd.Range(0, Math.PI * 2);
                    var amp = H * Rnd.Range(0.04, 0.075);
                    var cHem = Rgb.OkLch(0.8, 0.12, hues[g]);
                    var cTop = Rgb.OkLch(0.55, 0.11, hues[g] + 55);
                    var rays = (uint)(L.Seed >> 8) + (uint)g * 7919;
                    var hemW = H * 0.004;
                    Parallel.For(0, W, x =>
                    {
                        //  Feathered at the sides of the image and where the sound starts and ends
                        var side = Smooth01((float)(Math.Min(x, W - 1 - x) / featherW));
                        var snd = Smooth01((float)(Math.Min(x - x0, x1 - x) / (W * 0.1)));
                        var lv = Math.Pow(level[x], 1.8);
                        var v = lv * (0.35 + 0.65 * Math.Clamp(e[x] / eTop, 0, 1)) * side * snd;
                        if (v < 0.01)
                            return;
                        var hem = baseY + amp * (Math.Sin(2 * Math.PI * f1 * x / W + p1) + 0.35 * Math.Sin(2 * Math.PI * f2 * x / W + p2));
                        //  Rays: vertical striations of different lengths
                        var rn = Noise.Fbm(x * 0.03f / (float)U, g * 5.3f, rays, 2);
                        var rayLen = 0.45 + 1.1 * rn;
                        var rv = Noise.Value(x * 0.09f / (float)U, g * 2.7f, rays + 1);
                        var ray = 0.12f + 0.88f * rv * rv;
                        var len = H * (0.03 + 0.4 * v) * rayLen;
                        var yTop = Math.Max(0, (int)(hem - len * 4.5));
                        var yBot = Math.Min(H, (int)(hem + hemW * 4));
                        for (int y = yTop; y < yBot; ++y)
                        {
                            var d = hem - y;
                            //  The curtain (striated by the rays) and the thin bright hem (continuous)
                            double cur = 0, hemA;
                            if (d >= 0)
                            {
                                cur = Math.Exp(-d / len) * 0.5;
                                hemA = Math.Exp(-d / (H * 0.006)) * 1.1;
                            }
                            else
                            {
                                var dd = d / hemW;
                                hemA = 1.7 * Math.Exp(-dd * dd);
                            }
                            //  (a bright hem, a translucent curtain above it)
                            var a = cur * ray + hemA * (0.6 + 0.4 * ray) * Smooth01((float)v * 4);
                            var t = (float)Math.Clamp(d / (len * 2.2), 0, 1);
                            var c = Rgb.Lerp(cHem, cTop, t);
                            var s = (float)(a * Math.Pow(v, 1.1) * 0.55);
                            //  (below the voice band the curtains fade out softly, at a height that varies along the sky: no flat top edge)
                            if (voiceBand > 0)
                                s *= Smooth01((float)((y - voiceBand + H * (0.03 - 0.06 * rn)) / (H * 0.16)));
                            I.Add(y * W + x, c, s);
                            glow.Add(y * W + x, c, s * 0.45f);
                        }
                    });
                }
                //  Hills from the bass
                var bass = SmoothSeries(cols.BandMean(0, bc / 4, true), Math.Max(3, pw / 25));
                var hill = Rgb.OkLch(0.06, 0.015, L.Hue + 200);
                //  (up to the hem: no empty band between the curtains and the hills), a dark gradient tinted by the hue
                var crest = new double[W];
                for (int x = 0; x < W; ++x)
                {
                    crest[x] = H * (0.76 - 0.12 * bass[x] * level[x]);
                    M.Span(x, crest[x], H);
                }
                var hillTop = Rgb.OkLch(0.13, 0.03, Cool(L.Hue));
                M.Paint(I, (x, y) => Rgb.Lerp(hillTop, hill, Smooth01((float)((y - crest[Math.Clamp(x, 0, W - 1)]) / (H * 0.12)))), 0.97f, false);
                VoiceThread(cols, 0, H * 0.06, H * 0.22);
            }

            #endregion//Aurora

            #region Ridges

            void Ridges()
            {
                var (x0, x1) = PlotX();
                var pw = x1 - x0;
                var cols = new Columns(A, 0, A.Frames, pw, 30);
                var bc = AudioAnalysis.BandCount;
                //  Fewer lines for small images (they stay readable)
                var lines = Math.Clamp((int)Math.Round(H / (56 * U)), 5, 14);
                var top0 = H * 0.24;
                var bot0 = H * 0.84;
                //  (smoother for small images)
                var smoothR = Math.Max(1, (int)(pw * Math.Max(1, U) / 160));
                var xs = new double[pw + 2];
                var ys = new double[pw + 2];
                var glow = GetGlow();
                var taper = pw * 0.04;
                var filled = Rnd.Next() < 0.5;
                //  Perspective: the front lines are further apart, larger, thicker and brighter
                static double Pos(double s) => s * (0.4 + 0.6 * s);
                for (int k = 0; k < lines; ++k)
                {
                    var s = (double)k / (lines - 1);
                    //  The back (top) line is the highest frequency, the front (bottom) line the bass
                    var band = (1 - s) * (bc - 1);
                    var v = new float[pw];
                    for (int c = 0; c < pw; ++c)
                        v[c] = cols.SpecRelAt(c, band) * (0.3f + 0.7f * cols.Level[c]);
                    v = SmoothSeries(v, smoothR);
                    var baseY = top0 + (bot0 - top0) * Pos(s);
                    var spacing = (bot0 - top0) * (Pos(Math.Min(1, s + 1.0 / (lines - 1))) - Pos(s) + (k == lines - 1 ? 0.05 : 0));
                    var amp = (bot0 - top0) / (lines - 1) * 2.6 * (0.6 + 0.7 * s);
                    xs[0] = x0 - 2 * U;
                    ys[0] = baseY;
                    for (int c = 0; c < pw; ++c)
                    {
                        var tp = Math.Clamp(Math.Min(c, pw - 1 - c) / taper, 0, 1);
                        tp = tp * tp * (3 - 2 * tp);
                        xs[c + 1] = x0 + c + 0.5;
                        ys[c + 1] = baseY - amp * Math.Pow(v[c], 1.6) * tp;
                    }
                    xs[pw + 1] = x1 + 2 * U;
                    ys[pw + 1] = baseY;
                    //  Hide what's behind (with the painted background)
                    for (int c = 1; c <= pw; ++c)
                        M.Span((int)xs[c], ys[c] + 0.6 * U, baseY + spacing * 3);
                    M.Paint(I, BgPix, 1, false);
                    if (filled)
                    {
                        //  A soft fill below the line, fading down
                        //  (it follows the line and fades out within the spacing: no hard bottom edge)
                        var depth = spacing * 0.6;
                        for (int c = 1; c <= pw; ++c)
                            M.Span((int)xs[c], ys[c], ys[c] + depth);
                        var fc = L.Blend(1 - s) * 0.16f;
                        M.Paint(I, (x, y) => fc * (float)Math.Pow(Math.Clamp(1 - (y - ys[Math.Clamp(x - x0 + 1, 1, pw)]) / depth, 0, 1), 1.5), 1, true);
                    }
                    var lc = L.Blend(1 - s) * (float)(0.55 + 0.45 * s);
                    var width = U * (0.6 + 1.0 * s);
                    var bright = 0.25 + 0.55 * s;
                    M.Polyline(xs, ys, width);
                    M.Paint(I, (x, y) => lc * (float)(bright + 0.9 * Math.Clamp((baseY - y) / amp, 0, 1)), 1, true);
                    M.Polyline(xs, ys, width);
                    M.Paint(glow, lc, (float)(0.2 + 0.25 * s), true);
                }
                VoiceThread(cols, x0, H * 0.06, H * 0.2);
            }

            #endregion//Ridges

            #region Silhouette

            void Silhouette()
            {
                var (x0, x1) = PlotX();
                var pw = x1 - x0;
                var cols = new Columns(A, 0, A.Frames, pw, 30);
                var bc = AudioAnalysis.BandCount;
                //  With a voice the shape moves down a little: the voice has its own band above it (never crossing the fill)
                var vocal = L.Vocal > 0.6;
                var yc = H * (vocal ? 0.57 : 0.5);
                var amp = H * (W >= 1.5 * H ? (vocal ? 0.29 : 0.34) : (vocal ? 0.24 : 0.27));
                //  Smooth music gets a flowing shape, percussive music a jagged one
                var level = SmoothSeries(cols.Level, Math.Max(1, (int)(pw / 500.0 * (1 + 6 * L.Smooth * (1 - L.Percussive)))));
                //  Relative to the track's own dynamics (a loud master still shows its sections, no flat slab)
                var rel = RelativeRank(level, 0.05f);
                //  Percussive songs get a comb (thin dark gaps, at least 4 pixels apart and 3 output pixels), others a solid shape
                var comb = pw / Ss > 300 && L.Percussive > 0.565 && L.Duration < 900;
                var combW = Math.Max(Math.Max(4, (int)Math.Round(5 * U)), 3 * Ss);
                var combGap = Math.Max(1, combW / 4);
                bool Skip(int c) => comb && (c % combW) >= combW - combGap;
                var glow = GetGlow();
                var half = new double[pw];
                for (int c = 0; c < pw; ++c)
                {
                    var lv = Math.Pow(0.12 + 0.88 * rel[c], 1.2) * Math.Min(1, level[c] * 4);
                    half[c] = Math.Max(0.6 * U, amp * lv);
                    if (Skip(c))
                        continue;
                    M.Span(x0 + c, yc - half[c], yc + half[c]);
                }
                Rgb Col(int x, int y)
                {
                    var c = Math.Clamp(x - x0, 0, pw - 1);
                    var d = Math.Clamp(Math.Abs(y + 0.5 - yc) / half[c], 0, 1);
                    var band = d * (bc - 1);
                    var v = cols.SpecAt(c, band);
                    var baseC = Rgb.Lerp(L.Primary, L.Secondary, (float)(d * 0.35)) * (0.75f + 0.45f * cols.Flux[c]);
                    //  A darker core, a brighter rim
                    var shade = (float)(0.35 + 0.65 * Math.Pow(d, 1.5));
                    var rim = (float)Math.Pow(d, 4) * 0.45f;
                    return baseC * shade * (0.12f + (0.75f + 0.4f * (float)L.Energy) * v * v) + Rgb.Lerp(L.Primary, L.Highlight, 0.45f) * rim;
                }
                M.Paint(glow, Col, 0.25f, true);
                for (int c = 0; c < pw; ++c)
                {
                    if (Skip(c))
                        continue;
                    M.Span(x0 + c, yc - half[c], yc + half[c]);
                }
                M.Paint(I, Col, 0.95f, false);
                VoiceThread(cols, x0, H * 0.06, H * 0.24);
            }

            #endregion//Silhouette

            #region Constellation

            void Constellation()
            {
                var (x0, x1) = PlotX();
                var pw = x1 - x0;
                var cols = new Columns(A, 0, A.Frames, pw, 30);
                //  Stars from the onsets, placed by their brightness (centroid, spread over the range of the sound)
                var count = (int)Math.Clamp(pw / (24 * U), 12, 80);
                var stars = TopOnsets(cols, count, Math.Max(1, (int)(5 * U)), 0.2f).OrderBy(i => i).ToList();
                var cens = stars.Select(c => cols.Centroid[c]).ToArray();
                var cLo = cens.Length > 0 ? Columns.Percentile(cens, 0.05f) : 8;
                var cHi = cens.Length > 0 ? Math.Max(cLo + 0.5f, Columns.Percentile(cens, 0.95f)) : 12;
                var pts = new List<(double X, double Y, double S)>();
                foreach (var c in stars)
                {
                    var t = N01(cols.Centroid[c], cLo, cHi);
                    var y = H * 0.82 - t * H * 0.64 + Rnd.Range(-0.025, 0.025) * H;
                    pts.Add((x0 + c, y, cols.Flux[c] * (0.4 + 0.6 * cols.Level[c])));
                }
                //  Link each star to its nearest earlier star (if close enough): constellations
                var maxD = Math.Min(W, H) * 0.1;
                for (int i = 1; i < pts.Count; ++i)
                {
                    var b = pts[i];
                    var best = -1;
                    var bd = maxD;
                    for (int j = i - 1; j >= 0 && b.X - pts[j].X < maxD; --j)
                    {
                        var dx = b.X - pts[j].X;
                        var dy = b.Y - pts[j].Y;
                        var d = Math.Sqrt(dx * dx + dy * dy);
                        if (d < bd)
                        {
                            bd = d;
                            best = j;
                        }
                    }
                    if (best >= 0)
                        M.Capsule(pts[best].X, pts[best].Y, b.X, b.Y, 0.5 * U);
                }
                M.Paint(I, L.Secondary, 0.35f, true);
                //  (a hierarchy: only the strongest few glint)
                var strong = pts.Select(p => p.S).OrderByDescending(v => v).Skip(Math.Max(1, pts.Count / 12)).FirstOrDefault();
                foreach (var p in pts)
                {
                    var t = (float)N01(p.Y, H * 0.15, H * 0.85);
                    var c = Rgb.Lerp(L.Highlight, L.Primary, t * 0.7f);
                    var s = (1.6 + 4.5 * p.S) * U;
                    if (p.S > strong && p.S > 0.4)
                        Glint(p.X, p.Y, s * 1.6, c, 0.9f);
                    else
                    {
                        Light(I, p.X, p.Y, s * 0.45, c, 1.2f);
                        Light(GetGlow(), p.X, p.Y, s, c, 0.6f);
                    }
                }
                VoiceThread(cols, x0, H * 0.05, H * 0.16);
            }

            #endregion//Constellation

            #region Spectrogram

            void Spectrogram()
            {
                //  The sound without the silence around it, at least 0.35 seconds (a click stays narrow): the tail ends 40 dB below the peak
                //  (30 dB in a small image), or where it sinks into the recording's own noise floor (a short event in a long hiss fills the picture)
                var fps = A.Frames / Math.Max(1e-6, A.Duration);
                var tiny = H / Ss < 128;
                var end = A.EndFrame;
                if (A.Frames > 0)
                {
                    float mx = -200;
                    for (int i = A.FirstFrame; i < A.EndFrame; ++i)
                        mx = Math.Max(mx, A.Loudness[i]);
                    var floorDb = Columns.Percentile(A.Loudness.AsSpan(A.FirstFrame, Math.Max(1, A.EndFrame - A.FirstFrame)).ToArray(), 0.2f);
                    var thr = Math.Max(mx - (tiny ? 30 : 40), floorDb > -95 && mx - floorDb > 20 ? floorDb + 6 : -200);
                    while (end > A.FirstFrame + 1 && A.Loudness[end - 1] < thr)
                        --end;
                }
                var pad = Math.Max(2, (end - A.FirstFrame) * 0.04);
                var f0 = Math.Max(0, A.FirstFrame - pad);
                var f1 = Math.Max(end + pad, f0 + 0.35 * fps);
                var (x0, x1) = PlotX();
                var pw = x1 - x0;
                var cols = new Columns(A, f0, f1, pw, 60, 1.5);
                var bc = AudioAnalysis.BandCount;
                //  Small images (under 128 output pixels high): no scales, no waveform, the plot fills the image
                var top = H * (tiny ? 0.06 : 0.08);
                var bottom = H * (tiny ? 0.92 : 0.72);
                var sh = bottom - top;
                var glow = GetGlow();
                //  The noise floor (a low percentile of each band over time) is taken away, so events pop out over hiss
                //  (less of it for a steady sound, where the floor is the sound: its texture keeps some contrast),
                //  then a per-file gain (the loudest cells are bright, quiet sounds aren't black) and a soft knee (what's left of the floor stays black)
                var spec = (float[])cols.Spec.Clone();
                {
                    var col = new float[pw];
                    for (int b = 0; b < bc; ++b)
                    {
                        for (int c = 0; c < pw; ++c)
                            col[c] = spec[c * bc + b];
                        var p30 = Columns.Percentile(col, 0.3f);
                        var p60 = Columns.Percentile(col, 0.6f);
                        var steady = (float)N01(p30 / Math.Max(0.02f, p60), 0.7, 0.95);
                        //  (noisy material: the whole floor, it is hiss or dither, not the sound)
                        var floor = p30 * (float)Math.Min(1, 0.85 - 0.35 * steady + 0.5 * L.Noisy);
                        for (int c = 0; c < pw; ++c)
                            spec[c * bc + b] = Math.Max(0, spec[c * bc + b] - floor) / Math.Max(0.25f, 1 - floor);
                    }
                    //  (columns more than about 55 dB below the peak are silence: the gain must not lift dither or a window tail)
                    //  (a soft gate over about 10 dB, held and smoothed over a few columns: no flicker, no hard edge)
                    var gates = SmoothSeries(Closing(cols.Level.Select(l => Smooth01((l - 0.02f) / 0.17f)).ToArray(), Math.Max(1, pw / 150)), Math.Max(1, pw / 120));
                    for (int c = 0; c < pw; ++c)
                        for (int b = 0; b < bc; ++b)
                            spec[c * bc + b] *= gates[c];
                    var act = spec.Where(v => v > 0.03f).ToArray();
                    var gTop = act.Length > 0 ? Columns.Percentile(act, 0.985f) : 1;
                    var gain = Math.Clamp(0.95f / Math.Max(0.05f, gTop), 1, 4) * (tiny ? 1.4f : 1);
                    for (int i = 0; i < spec.Length; ++i)
                    {
                        var s = Math.Min(1, spec[i] * gain);
                        spec[i] = s * Smooth01((s - 0.06f) / 0.16f);
                    }
                }
                //  Prominent spectral peaks per column (partials): drawn as thin lines at their interpolated band
                const int maxPeaks = 8;
                var pkPos = new float[pw * maxPeaks];
                var pkVal = new float[pw * maxPeaks];
                var pkCount = new int[pw];
                for (int c = 0; c < pw; ++c)
                {
                    //  (only while the sound lasts: no lines past the end of the energy)
                    if (cols.Level[c] < 0.2f)
                        continue;
                    var o = c * bc;
                    for (int b = 1; b < bc - 1 && pkCount[c] < maxPeaks; ++b)
                    {
                        var s = spec[o + b];
                        var sl = spec[o + b - 1];
                        var sr = spec[o + b + 1];
                        if (s < 0.15f || s < sl || s <= sr)
                            continue;
                        var far = 0.5f * (spec[o + Math.Max(0, b - 2)] + spec[o + Math.Min(bc - 1, b + 2)]);
                        if (s - far < 0.28f)
                            continue;
                        var den = sl - 2 * s + sr;
                        var off = den < -1e-6f ? Math.Clamp(0.5f * (sl - sr) / den, -0.5f, 0.5f) : 0;
                        var k = c * maxPeaks + pkCount[c]++;
                        pkPos[k] = b + off;
                        pkVal[k] = s * Smooth01((cols.Level[c] - 0.2f) / 0.2f);
                    }
                }
                //  Only partials that last (about 80 ms, at least 5% of the width): peaks linked to a peak in the next column
                //  (short gaps of a few columns are bridged), the position smoothed along the chain, faded in and out at its ends
                {
                    var spanSec = (f1 - f0) / Math.Max(1e-6, fps);
                    var minRun = Math.Max(Math.Max(3, (int)(pw * 0.05)), (int)(0.08 / spanSec * pw));
                    var prev = new int[pw * maxPeaks];
                    var next = new int[pw * maxPeaks];
                    Array.Fill(prev, -1);
                    Array.Fill(next, -1);
                    var maxGap = Math.Max(2, pw / 50);
                    for (int c = 1; c < pw; ++c)
                        for (int k = c * maxPeaks, ke = k + pkCount[c]; k < ke; ++k)
                        {
                            //  The nearest free peak in the previous column, else a few columns back (closer in pitch, about a semitone)
                            int best = -1, bestC = -1;
                            for (int g = 1; g <= maxGap && best < 0 && c - g >= 0; ++g)
                            {
                                var bd = g == 1 ? 0.7f : 0.5f;
                                for (int j = (c - g) * maxPeaks, je = j + pkCount[c - g]; j < je; ++j)
                                {
                                    var d = Math.Abs(pkPos[k] - pkPos[j]);
                                    if (d < bd && next[j] < 0)
                                    {
                                        bd = d;
                                        best = j;
                                        bestC = c - g;
                                    }
                                }
                            }
                            if (best < 0)
                                continue;
                            //  (a gap: filled with interpolated peaks, if the columns have room)
                            var from = best;
                            var ok = true;
                            for (int cc = bestC + 1; cc < c; ++cc)
                                ok &= pkCount[cc] < maxPeaks;
                            if (!ok)
                                continue;
                            for (int cc = bestC + 1; cc < c; ++cc)
                            {
                                var t = (float)(cc - bestC) / (c - bestC);
                                var nk = cc * maxPeaks + pkCount[cc]++;
                                pkPos[nk] = pkPos[best] + (pkPos[k] - pkPos[best]) * t;
                                pkVal[nk] = pkVal[best] + (pkVal[k] - pkVal[best]) * t;
                                prev[nk] = from;
                                next[nk] = -1;
                                next[from] = nk;
                                from = nk;
                            }
                            prev[k] = from;
                            next[from] = k;
                        }
                    //  Chains that last are extended backwards along their ridge while it stands out (a sweep's line starts where the sweep does):
                    //  the ridge must stay clearly above the bands two away, and move at most a quarter band per column (not on noise)
                    if (L.Noisy < 0.5)
                    {
                        var maxBack = Math.Max(4, pw / 5);
                        for (int c = pw - 1; c > 0; --c)
                            for (int k = c * maxPeaks, ke = k + pkCount[c]; k < ke; ++k)
                            {
                                if (prev[k] >= 0)
                                    continue;
                                var len = 0;
                                for (var j = k; j >= 0 && len < minRun; j = next[j])
                                    ++len;
                                if (len < minRun)
                                    continue;
                                var head = k;
                                var p = pkPos[k];
                                for (int cc = c - 1, steps = 0; cc >= 0 && steps < maxBack && pkCount[cc] < maxPeaks && cols.Level[cc] >= 0.15f; --cc, ++steps)
                                {
                                    //  (the ridge: the strongest band within about a semitone either way)
                                    var o = cc * bc;
                                    float bestV = 0, bestP = p;
                                    for (var bp = p - 0.25f; bp <= p + 0.25f; bp += 0.05f)
                                    {
                                        var b0 = Math.Clamp((int)bp, 0, bc - 1);
                                        var b1 = Math.Min(bc - 1, b0 + 1);
                                        var t = bp - (int)bp;
                                        var v = spec[o + b0] + (spec[o + b1] - spec[o + b0]) * t;
                                        if (v > bestV)
                                        {
                                            bestV = v;
                                            bestP = bp;
                                        }
                                    }
                                    var bi = (int)Math.Round(bestP);
                                    var far = 0.5f * (spec[o + Math.Max(0, bi - 2)] + spec[o + Math.Min(bc - 1, bi + 2)]);
                                    if (bestV < 0.15f || bestV - far < 0.2f)
                                        break;
                                    p = bestP;
                                    var nk = cc * maxPeaks + pkCount[cc]++;
                                    pkPos[nk] = p;
                                    pkVal[nk] = bestV * Smooth01((cols.Level[cc] - 0.15f) / 0.2f);
                                    prev[nk] = -1;
                                    next[nk] = head;
                                    prev[head] = nk;
                                    head = nk;
                                }
                            }
                    }
                    var run = new int[pw * maxPeaks];
                    var idx = new int[pw * maxPeaks];
                    for (int c = 0; c < pw; ++c)
                        for (int k = c * maxPeaks, ke = k + pkCount[c]; k < ke; ++k)
                        {
                            if (prev[k] >= 0)
                                continue;
                            //  A chain start: measure it, then store the length and the position on every member
                            var len = 0;
                            for (var j = k; j >= 0; j = next[j])
                                ++len;
                            var p = 0;
                            for (var j = k; j >= 0; j = next[j])
                            {
                                run[j] = len;
                                idx[j] = p++;
                            }
                        }
                    var pos = (float[])pkPos.Clone();
                    var fade = Math.Max(3, pw * 0.02);
                    for (int i = 0; i < pos.Length; ++i)
                    {
                        if (run[i] == 0)
                            continue;
                        float sum = pkPos[i], wsum = 1;
                        for (int s = 0, j = prev[i]; s < 6 && j >= 0; ++s, j = prev[j])
                        {
                            sum += pkPos[j];
                            ++wsum;
                        }
                        for (int s = 0, j = next[i]; s < 6 && j >= 0; ++s, j = next[j])
                        {
                            sum += pkPos[j];
                            ++wsum;
                        }
                        pos[i] = sum / wsum;
                    }
                    for (int c = 0; c < pw; ++c)
                    {
                        var o = c * maxPeaks;
                        var w = 0;
                        for (int k = o, ke = o + pkCount[c]; k < ke; ++k)
                            if (run[k] >= minRun)
                            {
                                pkPos[o + w] = pos[k];
                                pkVal[o + w] = pkVal[k] * Smooth01((float)(Math.Min(idx[k], run[k] - 1 - idx[k]) / fade));
                                ++w;
                            }
                        pkCount[c] = w;
                    }
                }
                //  (less bloom for short sounds: their shape stays sharp)
                var glowA = (f1 - f0) / Math.Max(1e-6, fps) < 2 ? 0.08f : 0.2f;
                //  Soft edges all around, a longer fade at the end
                Parallel.For((int)top, (int)bottom, y =>
                {
                    var band = (bottom - y) / sh * (bc - 1);
                    var b0 = Math.Clamp((int)band, 0, bc - 1);
                    var b1 = Math.Min(bc - 1, b0 + 1);
                    var bm = Math.Max(0, b0 - 1);
                    var b2 = Math.Min(bc - 1, b1 + 1);
                    var bt = (float)(band - b0);
                    //  A smooth (Catmull-Rom) curve across the bands: no blocky cells
                    var t2 = bt * bt;
                    var t3 = t2 * bt;
                    var wm = 0.5f * (-t3 + 2 * t2 - bt);
                    var w0 = 0.5f * (3 * t3 - 5 * t2 + 2);
                    var w1 = 0.5f * (-3 * t3 + 4 * t2 + bt);
                    var w2 = 0.5f * (t3 - t2);
                    var o = y * W;
                    var ky = Smooth01((float)Math.Min((y - top) / (H * 0.05), (bottom - y) / (H * 0.05)));
                    for (int c = 0; c < pw; ++c)
                    {
                        var oc = c * bc;
                        var s0 = spec[oc + b0];
                        var s1 = spec[oc + b1];
                        var v = Math.Clamp(wm * spec[oc + bm] + w0 * s0 + w1 * s1 + w2 * spec[oc + b2], 0, Math.Max(s0, s1));
                        var pc = pkCount[c];
                        if (pc > 0)
                        {
                            float line = 0, near = 0;
                            for (int k = c * maxPeaks, ke = k + pc; k < ke; ++k)
                            {
                                var db = (float)(band - pkPos[k]);
                                var d = db / 0.2f;
                                line = Math.Max(line, pkVal[k] * MathF.Exp(-d * d));
                                near = Math.Max(near, Math.Min(1, pkVal[k] * 1.4f) * MathF.Exp(-db * db / 0.35f));
                            }
                            //  (the band's own glow is dimmed right at a partial, feathered: one thin line, no dark collar; a strong partial (a pure tone) gets a crisp core, a weak one only a light touch)
                            v = Math.Max(v * (1 - 0.45f * near), line);
                        }
                        if (v <= 0.02f)
                            continue;
                        var e = Smooth01(Math.Min(c / (pw * 0.015f), (pw - 1 - c) / (pw * 0.08f)));
                        var vv = MathF.Pow(v, 2.6f) * e * ky;
                        var col = L.Ramp(vv);
                        I.Add(o + x0 + c, col, vv * 0.8f);
                        glow.Add(o + x0 + c, col, vv * glowA);
                    }
                });
                //  The frequency scale: tiny ticks at the left edge for 100 Hz, 1 kHz and 10 kHz (the longest for 1 kHz), not on small images
                foreach (var hz in tiny ? [] : new[] { 100.0, 1000.0, 10000.0 })
                {
                    var tb = Math.Log(hz / AudioAnalysis.BandLowHz) / Math.Log(AudioAnalysis.BandHighHz / AudioAnalysis.BandLowHz) * bc - 0.5;
                    var ty = bottom - tb / (bc - 1) * sh;
                    var tl = (hz == 1000.0 ? 9 : 5) * U;
                    M.Capsule(x0 - tl - 6 * U, ty, x0 - 6 * U, ty, 0.7 * U);
                }
                M.Paint(I, L.Highlight, 0.3f, true);
                //  The time scale: short ticks under the waveform (every 0.1 s for short sounds, every second or 5 seconds for longer ones, every 10th longer)
                {
                    var span = (f1 - f0) / Math.Max(1e-6, fps);
                    var tick = span < 1.5 ? 0.1 : span < 15 ? 1 : 5;
                    var ty = H * 0.935;
                    for (int i = 0; !tiny; ++i)
                    {
                        var x = x0 + i * tick / span * pw;
                        if (x > x1)
                            break;
                        M.Capsule(x, ty, x, ty + (i % 10 == 0 ? 8 : 4) * U, 0.7 * U);
                    }
                    M.Paint(I, L.Highlight, 0.3f, true);
                }
                //  The waveform below: its shape linear (relative to its peak), its overall height from the peak level in dB (quiet sounds are smaller but readable)
                var wy = H * (tiny ? 0.9 : 0.85);
                var used = A.EnvelopeUsed;
                if (used > 1 && A.Frames > 0 && !tiny)
                {
                    var e0 = f0 / A.Frames * used;
                    var e1 = f1 / A.Frames * used;
                    float peak = 1e-6f;
                    for (int i = 0; i < used; ++i)
                        peak = Math.Max(peak, Math.Max(-A.EnvelopeMin[i], A.EnvelopeMax[i]));
                    var wa = H * 0.06 * (0.3 + 0.7 * N01(20 * Math.Log10(peak), -36, 0)) / peak;
                    var wx = new double[pw];
                    var wt = new double[pw];
                    var wb = new double[pw];
                    var lastActive = -1;
                    for (int c = 0; c < pw; ++c)
                    {
                        var ea = e0 + (e1 - e0) * c / pw;
                        var eb = e0 + (e1 - e0) * (c + 1) / pw;
                        var ia = Math.Clamp((int)ea, 0, used - 1);
                        var ib = Math.Clamp((int)Math.Ceiling(eb), ia + 1, used);
                        float mn = 0, mx = 0;
                        if (ia < used && ea < used)
                            for (int i = ia; i < ib; ++i)
                            {
                                mn = Math.Min(mn, A.EnvelopeMin[i]);
                                mx = Math.Max(mx, A.EnvelopeMax[i]);
                            }
                        wx[c] = x0 + c + 0.5;
                        wt[c] = wy - wa * mx;
                        wb[c] = wy - wa * mn;
                        if (mx - mn >= peak * 0.006f)
                            lastActive = c;
                    }
                    //  Nothing after the sound has ended (50 dB below its peak), drawn once (no flicker on and off in the tail)
                    for (int c = 0; c < pw; ++c)
                        if (c > lastActive)
                            wt[c] = wb[c] = double.NaN;
                        else
                            M.Span(x0 + c, wt[c] - 0.3 * U, wb[c] + 0.3 * U);
                    M.Paint(I, (x, y) => L.Primary * (float)(0.25 + 0.75 * Math.Pow(Math.Clamp(Math.Abs(y - wy) / (H * 0.06), 0, 1), 2)), 0.25f, true);
                    M.Polyline(wx, wt, 0.55 * U);
                    M.Polyline(wx, wb, 0.55 * U);
                    M.Paint(I, Rgb.Lerp(L.Primary, L.Highlight, 0.3f), 0.6f, true);
                }
            }

            #endregion//Spectrogram
        }
    }
}
