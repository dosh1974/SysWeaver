using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace SysWeaver.Media
{
    public static partial class AudioArt
    {
        /// <summary>A linear RGB color</summary>
        readonly struct Rgb
        {
            public Rgb(float r, float g, float b)
            {
                R = r;
                G = g;
                B = b;
            }

            public readonly float R, G, B;

            public static Rgb operator *(Rgb c, float s) => new(c.R * s, c.G * s, c.B * s);
            public static Rgb operator +(Rgb a, Rgb b) => new(a.R + b.R, a.G + b.G, a.B + b.B);

            public static Rgb Lerp(Rgb a, Rgb b, float t) => new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);

            public float Luma => 0.2126f * R + 0.7152f * G + 0.0722f * B;

            /// <summary>A color from OkLCh (lightness 0 .. 1, chroma ~0 .. 0.35, hue in degrees), as linear sRGB (clipped to the gamut)</summary>
            public static Rgb OkLch(double l, double c, double hueDeg)
            {
                var h = hueDeg * Math.PI / 180.0;
                var a = c * Math.Cos(h);
                var b = c * Math.Sin(h);
                //  Reduce the chroma until it's inside the gamut (keeps the hue and lightness)
                for (int i = 0; i < 12; ++i)
                {
                    var x = FromOkLab(l, a, b);
                    if (x.R >= -0.002f && x.G >= -0.002f && x.B >= -0.002f && x.R <= 1.002f && x.G <= 1.002f && x.B <= 1.002f)
                        return new Rgb(Math.Clamp(x.R, 0, 1), Math.Clamp(x.G, 0, 1), Math.Clamp(x.B, 0, 1));
                    a *= 0.85;
                    b *= 0.85;
                }
                var y = FromOkLab(l, a, b);
                return new Rgb(Math.Clamp(y.R, 0, 1), Math.Clamp(y.G, 0, 1), Math.Clamp(y.B, 0, 1));
            }

            static Rgb FromOkLab(double L, double a, double b)
            {
                var l_ = L + 0.3963377774 * a + 0.2158037573 * b;
                var m_ = L - 0.1055613458 * a - 0.0638541728 * b;
                var s_ = L - 0.0894841775 * a - 1.2914855480 * b;
                var l = l_ * l_ * l_;
                var m = m_ * m_ * m_;
                var s = s_ * s_ * s_;
                return new Rgb(
                    (float)(4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s),
                    (float)(-1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s),
                    (float)(-0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s));
            }
        }

        /// <summary>A linear RGB image with values above 1 allowed (light)</summary>
        sealed class Img
        {
            public Img(int w, int h)
            {
                W = w;
                H = h;
                R = new float[w * h];
                G = new float[w * h];
                B = new float[w * h];
            }

            public readonly int W, H;
            public readonly float[] R, G, B;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(int i, Rgb c, float a)
            {
                R[i] += c.R * a;
                G[i] += c.G * a;
                B[i] += c.B * a;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Over(int i, Rgb c, float a)
            {
                R[i] += (c.R - R[i]) * a;
                G[i] += (c.G - G[i]) * a;
                B[i] += (c.B - B[i]) * a;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Set(int i, Rgb c)
            {
                R[i] = c.R;
                G[i] = c.G;
                B[i] = c.B;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Rgb Get(int i) => new(R[i], G[i], B[i]);

            /// <summary>Add another image (of the same size) scaled</summary>
            public void AddImage(Img o, float s)
            {
                var n = R.Length;
                for (int i = 0; i < n; ++i)
                {
                    R[i] += o.R[i] * s;
                    G[i] += o.G[i] * s;
                    B[i] += o.B[i] * s;
                }
            }

            /// <summary>An approximate gaussian blur (three box passes each way)</summary>
            public void Blur(double sigma)
            {
                if (sigma < 0.5)
                    return;
                //  Box widths for 3 passes approximating the sigma
                var wIdeal = Math.Sqrt(12.0 * sigma * sigma / 3 + 1);
                var wl = (int)Math.Floor(wIdeal);
                if (wl % 2 == 0)
                    --wl;
                var wu = wl + 2;
                var mIdeal = (12 * sigma * sigma - 3 * wl * wl - 4 * 3 * wl - 3 * 3) / (-4 * wl - 4);
                var m = (int)Math.Round(mIdeal);
                for (int p = 0; p < 3; ++p)
                {
                    var r = ((p < m ? wl : wu) - 1) / 2;
                    foreach (var ch in new[] { R, G, B })
                    {
                        BoxH(ch, r);
                        BoxV(ch, r);
                    }
                }
            }

            void BoxH(float[] ch, int r)
            {
                var w = W;
                Parallel.For(0, H, y =>
                {
                    var row = ArrayPool<float>.Shared.Rent(w);
                    var o = y * w;
                    Array.Copy(ch, o, row, 0, w);
                    var inv = 1f / (2 * r + 1);
                    float s = 0;
                    for (int x = -r - 1; x < r; ++x)
                        s += row[Math.Clamp(x, 0, w - 1)];
                    for (int x = 0; x < w; ++x)
                    {
                        s += row[Math.Min(x + r, w - 1)] - row[Math.Max(x - r - 1, 0)];
                        ch[o + x] = s * inv;
                    }
                    ArrayPool<float>.Shared.Return(row);
                });
            }

            void BoxV(float[] ch, int r)
            {
                var w = W;
                var h = H;
                Parallel.For(0, w, x =>
                {
                    var col = ArrayPool<float>.Shared.Rent(h);
                    for (int y = 0; y < h; ++y)
                        col[y] = ch[y * w + x];
                    var inv = 1f / (2 * r + 1);
                    float s = 0;
                    for (int y = -r - 1; y < r; ++y)
                        s += col[Math.Clamp(y, 0, h - 1)];
                    for (int y = 0; y < h; ++y)
                    {
                        s += col[Math.Min(y + r, h - 1)] - col[Math.Max(y - r - 1, 0)];
                        ch[y * w + x] = s * inv;
                    }
                    ArrayPool<float>.Shared.Return(col);
                });
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static float Shoulder(float x)
            {
                //  Linear up to 0.75, then a soft roll off towards 1
                const float k = 0.75f;
                return x <= k ? x : k + (1 - k) * (1 - MathF.Exp(-(x - k) / (1 - k)));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static float ToSrgb(float x) => x <= 0.0031308f ? 12.92f * x : 1.055f * MathF.Pow(x, 1 / 2.4f) - 0.055f;

            /// <summary>
            /// Tone map (light above 1 spills into the other channels and rolls off, hot cores turn white), scale down by an integer factor
            /// and convert to 8 bit sRGB with a little dither
            /// </summary>
            public byte[] ToRgb(int ss, int outW, int outH, ulong seed)
            {
                var w = W;
                var n = R.Length;
                for (int i = 0; i < n; ++i)
                {
                    //  (NaN and negative values are black)
                    var r = R[i] > 0 ? R[i] : 0;
                    var g = G[i] > 0 ? G[i] : 0;
                    var b = B[i] > 0 ? B[i] : 0;
                    var mx = Math.Max(r, Math.Max(g, b));
                    if (mx > 1)
                    {
                        var spill = (mx - 1) * 0.35f;
                        r += spill;
                        g += spill;
                        b += spill;
                    }
                    R[i] = Shoulder(r);
                    G[i] = Shoulder(g);
                    B[i] = Shoulder(b);
                }
                var o = new byte[outW * outH * 3];
                var inv = 1f / (ss * ss);
                Parallel.For(0, outH, y =>
                {
                    var rnd = new Rng(seed ^ (ulong)(y * 7919 + 17));
                    for (int x = 0; x < outW; ++x)
                    {
                        float r = 0, g = 0, b = 0;
                        for (int sy = 0; sy < ss; ++sy)
                        {
                            var row = (y * ss + sy) * w + x * ss;
                            for (int sx = 0; sx < ss; ++sx)
                            {
                                r += R[row + sx];
                                g += G[row + sx];
                                b += B[row + sx];
                            }
                        }
                        var d = (float)(rnd.Next() + rnd.Next() - 1.0);
                        var p = (y * outW + x) * 3;
                        o[p] = (byte)Math.Clamp((int)(ToSrgb(r * inv) * 255 + 0.5f + d), 0, 255);
                        o[p + 1] = (byte)Math.Clamp((int)(ToSrgb(g * inv) * 255 + 0.5f + d), 0, 255);
                        o[p + 2] = (byte)Math.Clamp((int)(ToSrgb(b * inv) * 255 + 0.5f + d), 0, 255);
                    }
                });
                return o;
            }
        }

        /// <summary>A coverage mask (0 .. 1 per pixel), shapes are combined with max so overlapping parts don't add up</summary>
        sealed class Mask
        {
            public Mask(int w, int h)
            {
                W = w;
                H = h;
                V = new float[w * h];
            }

            public readonly int W, H;
            public readonly float[] V;
            int X0, Y0, X1, Y1;
            bool Any;

            public void Clear()
            {
                if (!Any)
                    return;
                for (int y = Y0; y < Y1; ++y)
                    Array.Clear(V, y * W + X0, X1 - X0);
                Any = false;
            }

            void Touch(int x0, int y0, int x1, int y1)
            {
                if (!Any)
                {
                    X0 = x0;
                    Y0 = y0;
                    X1 = x1;
                    Y1 = y1;
                    Any = true;
                    return;
                }
                X0 = Math.Min(X0, x0);
                Y0 = Math.Min(Y0, y0);
                X1 = Math.Max(X1, x1);
                Y1 = Math.Max(Y1, y1);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void Put(int i, float c)
            {
                if (c > V[i])
                    V[i] = c;
            }

            /// <summary>A line segment with round caps</summary>
            public void Capsule(double ax, double ay, double bx, double by, double radius, float strength = 1)
            {
                var r = radius + 1;
                var x0 = Math.Max(0, (int)Math.Floor(Math.Min(ax, bx) - r));
                var x1 = Math.Min(W, (int)Math.Ceiling(Math.Max(ax, bx) + r) + 1);
                var y0 = Math.Max(0, (int)Math.Floor(Math.Min(ay, by) - r));
                var y1 = Math.Min(H, (int)Math.Ceiling(Math.Max(ay, by) + r) + 1);
                if (x0 >= x1 || y0 >= y1)
                    return;
                Touch(x0, y0, x1, y1);
                var dx = bx - ax;
                var dy = by - ay;
                var ll = dx * dx + dy * dy;
                var invL = ll > 1e-12 ? 1.0 / ll : 0;
                //  Thin lines keep their brightness by fading instead of shrinking
                var rr = Math.Max(radius, 0.6);
                var fade = (float)Math.Min(1, radius / 0.6) * strength;
                for (int y = y0; y < y1; ++y)
                {
                    var py = y + 0.5 - ay;
                    var o = y * W;
                    for (int x = x0; x < x1; ++x)
                    {
                        var px = x + 0.5 - ax;
                        var t = Math.Clamp((px * dx + py * dy) * invL, 0, 1);
                        var ex = px - t * dx;
                        var ey = py - t * dy;
                        var d = Math.Sqrt(ex * ex + ey * ey);
                        var c = (float)Math.Clamp(rr + 0.5 - d, 0, 1) * fade;
                        if (c > 0)
                            Put(o + x, c);
                    }
                }
            }

            /// <summary>A polyline (NaN y values break it)</summary>
            public void Polyline(ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, double radius, float strength = 1)
            {
                for (int i = 1; i < xs.Length; ++i)
                {
                    if (double.IsNaN(ys[i - 1]) || double.IsNaN(ys[i]))
                        continue;
                    Capsule(xs[i - 1], ys[i - 1], xs[i], ys[i], radius, strength);
                }
            }

            /// <summary>A vertical span in a pixel column (fractional ends are anti aliased)</summary>
            public void Span(int x, double top, double bottom, float strength = 1)
            {
                if (x < 0 || x >= W || bottom <= top)
                    return;
                var y0 = Math.Max(0, (int)Math.Floor(top));
                var y1 = Math.Min(H, (int)Math.Ceiling(bottom));
                if (y0 >= y1)
                    return;
                Touch(x, y0, x + 1, y1);
                for (int y = y0; y < y1; ++y)
                {
                    var c = (float)(Math.Min(y + 1, bottom) - Math.Max(y, top)) * strength;
                    if (c > 0)
                        Put(y * W + x, c);
                }
            }

            /// <summary>A rectangle with rounded corners (anti aliased)</summary>
            public void RoundRect(double x0, double y0, double x1, double y1, double radius, float strength = 1)
            {
                if (x1 <= x0 || y1 <= y0)
                    return;
                radius = Math.Min(radius, Math.Min(x1 - x0, y1 - y0) * 0.5);
                var ix0 = Math.Max(0, (int)Math.Floor(x0));
                var ix1 = Math.Min(W, (int)Math.Ceiling(x1));
                var iy0 = Math.Max(0, (int)Math.Floor(y0));
                var iy1 = Math.Min(H, (int)Math.Ceiling(y1));
                if (ix0 >= ix1 || iy0 >= iy1)
                    return;
                Touch(ix0, iy0, ix1, iy1);
                var cx = (x0 + x1) * 0.5;
                var cy = (y0 + y1) * 0.5;
                var hx = (x1 - x0) * 0.5 - radius;
                var hy = (y1 - y0) * 0.5 - radius;
                for (int y = iy0; y < iy1; ++y)
                {
                    var qy = Math.Abs(y + 0.5 - cy) - hy;
                    for (int x = ix0; x < ix1; ++x)
                    {
                        var qx = Math.Abs(x + 0.5 - cx) - hx;
                        var ox = Math.Max(qx, 0);
                        var oy = Math.Max(qy, 0);
                        var d = Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - radius;
                        var c = (float)Math.Clamp(0.5 - d, 0, 1) * strength;
                        if (c > 0)
                            Put(y * W + x, c);
                    }
                }
            }

            /// <summary>Paint the mask onto an image (over or additive) with a color per pixel, then clear the mask</summary>
            public void Paint(Img img, Func<int, int, Rgb> color, float alpha, bool additive)
            {
                if (!Any)
                    return;
                var w = W;
                for (int y = Y0; y < Y1; ++y)
                {
                    var o = y * w;
                    for (int x = X0; x < X1; ++x)
                    {
                        var i = o + x;
                        var c = V[i];
                        if (c <= 0)
                            continue;
                        var col = color(x, y);
                        if (additive)
                            img.Add(i, col, c * alpha);
                        else
                            img.Over(i, col, c * alpha);
                    }
                }
                Clear();
            }

            /// <summary>Paint the mask over an image with a color and an alpha per pixel, then clear the mask</summary>
            public void Paint(Img img, Func<int, int, Rgb> color, Func<int, int, float> alpha)
            {
                if (!Any)
                    return;
                for (int y = Y0; y < Y1; ++y)
                {
                    var o = y * W;
                    for (int x = X0; x < X1; ++x)
                    {
                        var i = o + x;
                        var c = V[i];
                        if (c > 0)
                            img.Over(i, color(x, y), c * alpha(x, y));
                    }
                }
                Clear();
            }

            /// <summary>Paint the mask onto an image with one color</summary>
            public void Paint(Img img, Rgb color, float alpha, bool additive) => Paint(img, (_, _) => color, alpha, additive);
        }

        /// <summary>A small deterministic random generator (xorshift)</summary>
        sealed class Rng
        {
            public Rng(ulong seed)
            {
                S = seed * 0x9E3779B97F4A7C15UL + 0x632BE59BD9B4E019UL;
                if (S == 0)
                    S = 1;
            }

            ulong S;

            /// <summary>0 .. 1</summary>
            public double Next()
            {
                var x = S;
                x ^= x << 13;
                x ^= x >> 7;
                x ^= x << 17;
                S = x;
                return (x >> 11) * (1.0 / (1UL << 53));
            }

            public double Range(double lo, double hi) => lo + (hi - lo) * Next();
        }

        /// <summary>Smooth value noise</summary>
        static class Noise
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static float Hash(int x, int y, uint seed)
            {
                var h = (uint)x * 0x8da6b343u ^ (uint)y * 0xd8163841u ^ seed * 0xcb1ab31fu;
                h ^= h >> 13;
                h *= 0x5bd1e995u;
                h ^= h >> 15;
                return (h & 0xffffff) / (float)0xffffff;
            }

            public static float Value(float x, float y, uint seed)
            {
                var ix = (int)MathF.Floor(x);
                var iy = (int)MathF.Floor(y);
                var fx = x - ix;
                var fy = y - iy;
                fx = fx * fx * (3 - 2 * fx);
                fy = fy * fy * (3 - 2 * fy);
                var a = Hash(ix, iy, seed);
                var b = Hash(ix + 1, iy, seed);
                var c = Hash(ix, iy + 1, seed);
                var d = Hash(ix + 1, iy + 1, seed);
                return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
            }

            public static float Fbm(float x, float y, uint seed, int octaves = 4)
            {
                float s = 0, amp = 0.5f, norm = 0;
                for (int i = 0; i < octaves; ++i)
                {
                    s += Value(x, y, seed + (uint)i * 101) * amp;
                    norm += amp;
                    x = x * 2.03f + 17.1f;
                    y = y * 2.03f + 5.7f;
                    amp *= 0.5f;
                }
                return s / norm;
            }
        }
    }
}
