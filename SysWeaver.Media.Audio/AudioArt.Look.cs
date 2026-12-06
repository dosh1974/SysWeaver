using System;

namespace SysWeaver.Media
{
    public static partial class AudioArt
    {
        static double N01(double x, double lo, double hi) => Math.Clamp((x - lo) / (hi - lo), 0, 1);

        /// <summary>
        /// What the sound is (a feature vector of 0 .. 1 values), and the style and palette that follow from it
        /// </summary>
        sealed class Look
        {
            public Look(AudioAnalysis a, Styles? style)
            {
                //  A seed from the content (same sound = same picture)
                ulong h = 14695981039346656037UL;
                foreach (var v in a.Descriptor)
                {
                    h ^= (ulong)BitConverter.SingleToInt32Bits(v);
                    h *= 1099511628211UL;
                }
                Seed = h;
                var rnd = new Rng(h);

                var d = a.Descriptor;
                float G(String n) => d[AudioAnalysis.DescriptorIndex(n)];
                Duration = a.Duration;
                Bpm = a.Bpm;
                Female = a.PFemale;
                Modern = a.PModern;
                Minor = a.KeyMinor ? 1 : 0;
                Rhythm = N01(a.PulseClarity, 0.25, 0.95) * N01(G("OnsetRate"), 0.5, 2.5);
                Energy = Math.Clamp(0.35 * N01(G("LoudMean"), -26, -9) + 0.25 * N01(G("FluxMean"), 0.06, 0.3) + 0.2 * N01(G("OnsetRate"), 1, 6) + 0.2 * N01(G("CentroidMean"), 7.8, 9.8), 0, 1);
                Noisy = N01(G("FlatMean"), 0.04, 0.35);
                Bright = N01(G("CentroidMean"), 7.8, 10);
                Percussive = Math.Clamp(0.5 * N01(G("FluxStd") / Math.Max(0.02, G("FluxMean")), 0.9, 2.2) + 0.5 * N01(G("Crest"), 9, 20), 0, 1);
                Smooth = Math.Clamp(1 - 0.6 * N01(G("FluxMean"), 0.05, 0.25) - 0.4 * N01(G("OnsetRate"), 1, 5), 0, 1);
                Tonal = Math.Clamp(0.6 * N01(G("SalienceHigh"), 1.8, 5) + 0.4 * (1 - Noisy), 0, 1);
                //  Impulsive, mostly silent material (shots, impacts, a series of hits): the voice model can't be trusted on it
                Impulsive = Math.Max(N01(G("SilentFrac"), 0.12, 0.3), N01(G("Crest"), 28, 40)) * (1 - N01(a.PulseClarity, 0.3, 0.5));
                var pVocal = a.PVocal * (1 - Impulsive);
                //  A sound effect: short, or up to about two minutes without a rhythm or a voice (shots, ambiences, engines ...)
                Sfx = Math.Max(1 - N01(Duration, 11, 22), (1 - N01(Duration, 75, 130)) * (1 - Math.Max(N01(Rhythm, 0.18, 0.4), N01(pVocal, 0.55, 0.75))));
                //  (never a voice on a sound effect)
                Vocal = pVocal * (1 - N01(Sfx, 0.25, 0.5));
                //  A variation of the style (seeded): every style has a few looks
                Variant = (int)(rnd.Next() * 1000);

                //  The style: the highest score (a little seed jitter so similar sounds don't all look alike)
                if (style is Styles s)
                    Style = s;
                else if (Sfx >= 0.5)
                    Style = Styles.Spectrogram;
                else
                {
                    var traditional = 1 - Modern;
                    //  (a modern song with a voice and some drive: energy or a pulse; calm modern ballads stay with Flow)
                    var mv = Modern * Vocal * N01(Math.Max(Energy - 0.3, Rhythm), 0.05, 0.15);
                    //  (a DJ mix or a live set, over 15 minutes: a beat style, not one long song shape)
                    var mix = N01(Duration, 600, 1200);
                    var neon = Rhythm * (0.5 + 0.5 * Modern) + 0.3 * Modern + 0.15 * Energy - 0.3 * Smooth - 0.25 * Vocal - 0.12 + 0.5 * mix;
                    var scores = new (Styles S, double V)[]
                    {
                        (Styles.NeonBars, neon),
                        (Styles.Aurora, 0.9 * Smooth + 0.35 * (1 - Rhythm) + 0.3 * (1 - Energy) - 0.2 * Percussive - 0.35 * Vocal * Modern - 0.3 * Vocal + 0.05 - 0.6 * mix),
                        (Styles.Ridges, 0.75 * traditional + 0.25 * (1 - Noisy) + 0.25 * (1 - Rhythm) - 0.15 - 0.5 * Math.Max(0, Rhythm - 0.5) - 0.6 * Vocal),
                        //  (energetic songs with a pulse; calm choral songs and ballads go to Flow or Aurora)
                        (Styles.Silhouette, 0.45 * Energy + 0.45 * Vocal + 0.2 * Modern + 0.02 - 0.3 * Rhythm - 0.45 * Smooth * (1 - Rhythm) + 0.05 * mv - 0.6 * mix),
                        //  (one clear trait: a strong beat under a voice)
                        (Styles.Halo, 1.1 * Rhythm * Vocal + 0.25 * Energy - 0.05 - 0.3 * Smooth + 0.1 * mv - 0.6 * mix),
                        (Styles.Flow, 0.5 * Smooth + 0.3 * Tonal + 0.35 * Vocal + 0.2 * (1 - Rhythm) - 0.1 * Energy - 0.28 - 0.15 * mv - 0.6 * mix),
                        (Styles.Pixels, neon + 0.8 * (Percussive - 0.62) + 0.4 * (Noisy - 0.2) + 0.07),
                        //  (never for sound effect like material)
                        (Styles.Constellation, 0.6 * Percussive + 0.9 * (1 - N01(G("OnsetRate"), 1, 3.5)) + 0.35 * traditional * (1 - Vocal) - 0.5 * Rhythm - 0.15 - 1.5 * Math.Max(Sfx, Impulsive)),
                    };
                    double best = double.MinValue;
                    foreach (var (st, v) in scores)
                    {
                        var x = v + rnd.Range(-0.06, 0.06);
                        if (x > best)
                        {
                            best = x;
                            Style = st;
                        }
                    }
                }

                //  Palette: one family, a curated hue wheel (no olive, yellow or amber: muddy in the dark) with fixed lightness and chroma.
                //  Music: the mood picks the hue (calm and minor cool, energetic and major warm), the key and seed move it a step;
                //  sound effects: the brightness of the sound (low sounds cool, bright sounds warm).
                double[] wheel = [15, 40, 165, 195, 230, 262, 295, 330];
                //  (music: cool at the ends, the middle of the ladder is teal and rose, so the blues and violets don't dominate)
                int[] ladder = Sfx >= 0.5 ? [5, 4, 3, 2, 7, 0, 1] : [4, 3, 5, 2, 7, 6, 0, 1];
                var mood = Sfx >= 0.5
                    ? Bright
                    : N01(0.55 * Energy + 0.25 * (1 - Minor) + 0.2 * Bright, 0.35, 0.8);
                var step = Sfx >= 0.5 ? 0 : ((a.KeyTonic * 7) % 12) % 3 - 1;
                var li = Math.Clamp((int)Math.Floor(Sfx >= 0.5 ? (0.75 * mood + 0.25 * rnd.Next()) * ladder.Length : 0.5 * mood * ladder.Length + rnd.Range(0, 0.5 * ladder.Length) + step * 0.5), 0, ladder.Length - 1);
                var wi = ladder[li];
                Hue = wheel[wi] + rnd.Range(-7, 7);
                //  The accent: a neighbour on the wheel (analogous) for traditional music, further away for modern music
                int[] harmonies = Modern > 0.55 ? [2, -2, 3, -3] : [1, -1];
                AccentHue = wheel[(wi + harmonies[(int)(rnd.Next() * harmonies.Length)] + wheel.Length) % wheel.Length] + rnd.Range(-7, 7);
                //  One family: the same near black background everywhere, a faint glow of the hue
                BgTop = Rgb.OkLch(0.085, 0.01, 255);
                BgBottom = Rgb.OkLch(0.115, 0.014, 255);
                BgGlow = Rgb.OkLch(0.16, 0.018, Hue);
                Primary = Rgb.OkLch(0.66, 0.125, Hue);
                Secondary = Rgb.OkLch(0.72, 0.105, AccentHue);
                Highlight = Rgb.OkLch(0.95, 0.03, Hue);
                //  The voice: the same light neutral thread everywhere
                Thread = Rgb.OkLch(0.94, 0.02, 230);
            }

            public readonly ulong Seed;
            public readonly Styles Style;
            public readonly double Duration, Bpm, Vocal, Female, Modern, Minor, Rhythm, Energy, Noisy, Bright, Percussive, Smooth, Tonal, Sfx, Impulsive;
            /// <summary>A seeded variation of the style (use modulo)</summary>
            public readonly int Variant;
            public readonly double Hue, AccentHue;
            public readonly Rgb BgTop, BgBottom, BgGlow, Primary, Secondary, Highlight, Thread;

            /// <summary>Between the primary (0) and the secondary (1) in OkLch: the hue turns the short way round, no grey or olive in between</summary>
            public Rgb Blend(double t)
            {
                t = Math.Clamp(t, 0, 1);
                var dh = ((AccentHue - Hue) % 360 + 540) % 360 - 180;
                //  (the long way round if the short one passes yellow and olive)
                var mid = ((Hue + dh * 0.5) % 360 + 360) % 360;
                if (mid is > 65 and < 145 || Math.Abs(dh) > 60 && (((Hue % 360 + 360) % 360) < 100) != (((AccentHue % 360 + 360) % 360) < 100) && mid is > 40 and < 160)
                    dh -= Math.Sign(dh) * 360;
                return Rgb.OkLch(0.66 + 0.06 * t, 0.125 - 0.02 * t, Hue + dh * t);
            }

            /// <summary>A color along the palette: 0 = primary, 0.5 = secondary, 1 = highlight</summary>
            public Rgb Ramp(float t)
            {
                t = Math.Clamp(t, 0, 1);
                return t < 0.6f ? Rgb.Lerp(Primary, Secondary, t / 0.6f) : Rgb.Lerp(Secondary, Highlight, (t - 0.6f) / 0.4f);
            }
        }

        /// <summary>The sound aggregated per pixel column of the plot area</summary>
        sealed class Columns
        {
            /// <summary>Aggregate frames [f0, f1) into count columns (the spectrum gets a tilt of tiltDbPerOctave, pink noise is flat with 3)</summary>
            public Columns(AudioAnalysis a, double f0, double f1, int count, double levelRange, double tiltDbPerOctave = 3)
            {
                Count = count;
                var n = a.Frames;
                var bc = AudioAnalysis.BandCount;
                Level = new float[count];
                Spec = new float[count * bc];
                SpecRel = new float[count * bc];
                Centroid = new float[count];
                Flux = new float[count];
                Pitch = new float[count];
                Voiced = new float[count];
                var db = new float[count];
                var bandsRaw = new float[count * bc];
                if (n == 0)
                    return;
                //  The salience a frame needs to count as voiced
                var sal = (float[])a.Salience.Clone();
                Array.Sort(sal);
                var salThr = Math.Max(1.6f, sal[(int)(sal.Length * 0.7)]);
                var span = (f1 - f0) / count;
                var pitches = new float[64];
                for (int c = 0; c < count; ++c)
                {
                    var fa = f0 + span * c;
                    var fb = fa + span;
                    if (span < 1.6)
                    {
                        //  Less than about a frame and a half: interpolate at the center (smooth, no blocks of frames)
                        var fc = Math.Clamp(fa + span * 0.5 - 0.5, 0, n - 1);
                        var i0 = (int)fc;
                        var i1 = Math.Min(n - 1, i0 + 1);
                        var t = (float)(fc - i0);
                        db[c] = a.Loudness[i0] + (a.Loudness[i1] - a.Loudness[i0]) * t;
                        for (int b = 0; b < bc; ++b)
                            bandsRaw[c * bc + b] = a.Bands[i0 * bc + b] + (a.Bands[i1 * bc + b] - a.Bands[i0 * bc + b]) * t;
                        Centroid[c] = a.Centroid[i0] + (a.Centroid[i1] - a.Centroid[i0]) * t;
                        Flux[c] = Math.Max(a.Flux[i0], a.Flux[i1]);
                        var ok = a.Salience[i0] >= salThr;
                        Pitch[c] = ok ? (float)Math.Log2(a.Pitch[i0]) : float.NaN;
                        Voiced[c] = ok ? 1 : 0;
                        continue;
                    }
                    var s = Math.Max(0, (int)Math.Floor(fa));
                    var e = Math.Min(n, Math.Max(s + 1, (int)Math.Floor(fb)));
                    if (s >= n)
                        s = n - 1;
                    double pw = 0, cen = 0;
                    float fx = 0;
                    int pc = 0;
                    for (int f = s; f < e; ++f)
                    {
                        pw += Math.Pow(10, a.Loudness[f] / 10);
                        cen += a.Centroid[f];
                        fx = Math.Max(fx, a.Flux[f]);
                        for (int b = 0; b < bc; ++b)
                            bandsRaw[c * bc + b] += (float)Math.Pow(10, a.Bands[f * bc + b]);
                        if (a.Salience[f] >= salThr && pc < pitches.Length)
                            pitches[pc++] = (float)Math.Log2(a.Pitch[f]);
                    }
                    var cnt = e - s;
                    db[c] = (float)(10 * Math.Log10(pw / cnt + 1e-14));
                    for (int b = 0; b < bc; ++b)
                        bandsRaw[c * bc + b] = (float)Math.Log10(bandsRaw[c * bc + b] / cnt + 1e-12);
                    Centroid[c] = (float)(cen / cnt);
                    Flux[c] = fx;
                    //  Voiced when enough of the frames are
                    var vr = (float)pc / cnt;
                    Voiced[c] = Math.Clamp(vr * 2.5f, 0, 1);
                    if (pc > 0 && vr >= 0.2f)
                    {
                        Array.Sort(pitches, 0, pc);
                        Pitch[c] = pitches[pc / 2];
                    }
                    else
                        Pitch[c] = float.NaN;
                }
                //  Normalize: the loudness to 0 .. 1 over levelRange dB below the loudest columns, the bands over 5.5 bels
                //  (compressed music gets more contrast: the range starts a little below the quiet parts)
                var top = Percentile(db, 0.985f);
                var quiet = Percentile(db, 0.05f);
                var lo = Math.Max(top - levelRange, Math.Min(quiet - 4, top - 9));
                //  (and fades out below -60 dBFS, or further down for a quiet recording, never below -100 dBFS: silence stays silent)
                var fadeHi = Math.Min(-60, top - 25);
                for (int c = 0; c < count; ++c)
                    Level[c] = (float)(Math.Clamp((db[c] - lo) / Math.Max(1, top - lo), 0, 1) * N01(db[c], fadeHi - 15, fadeHi) * N01(db[c], -110, -100));
                //  The bands get a pink tilt (+3 dB per octave) so the highs are seen
                var bc2 = AudioAnalysis.BandCount;
                var oct = Math.Log2(AudioAnalysis.BandHighHz / AudioAnalysis.BandLowHz) / bc2;
                //  (near digital silence counts as nothing: the same relative and absolute limits)
                var audible = new float[bandsRaw.Length];
                var rawTop = Percentile(bandsRaw, 0.99f);
                var audHi = Math.Min(-8.5, rawTop - 3);
                for (int i = 0; i < bandsRaw.Length; ++i)
                {
                    audible[i] = (float)(N01(bandsRaw[i], audHi - 1.5, audHi) * N01(bandsRaw[i], -12.5, -12));
                    bandsRaw[i] += (float)(0.1 * tiltDbPerOctave * oct * (i % bc2));
                }
                var bTop = Percentile(bandsRaw, 0.99f);
                for (int i = 0; i < bandsRaw.Length; ++i)
                    Spec[i] = (float)(Math.Clamp((bandsRaw[i] - (bTop - 5.0)) / 5.0, 0, 1) * audible[i]);
                //  Each band relative to its own range over time
                SpecRel = new float[Spec.Length];
                var col = new float[count];
                for (int b = 0; b < bc2; ++b)
                {
                    for (int c = 0; c < count; ++c)
                        col[c] = bandsRaw[c * bc2 + b];
                    var bl = Percentile(col, 0.1f);
                    var bh = Math.Max(bl + 0.8f, Percentile(col, 0.99f));
                    for (int c = 0; c < count; ++c)
                        SpecRel[c * bc2 + b] = (float)(Math.Clamp((col[c] - bl) / (bh - bl), 0, 1) * audible[c * bc2 + b]);
                }
                //  Flux to 0 .. 1
                var fTop = Math.Max(1e-4f, Percentile(Flux, 0.995f));
                for (int c = 0; c < count; ++c)
                    Flux[c] = Math.Min(1, Flux[c] / fTop);
            }

            public static float Percentile(float[] v, float p)
            {
                if (v.Length == 0)
                    return 0;
                var s = (float[])v.Clone();
                Array.Sort(s);
                return s[Math.Clamp((int)(p * (s.Length - 1)), 0, s.Length - 1)];
            }

            public readonly int Count;
            /// <summary>Loudness 0 .. 1</summary>
            public readonly float[] Level;
            /// <summary>Normalized band levels, Count * BandCount (0 .. 1)</summary>
            public readonly float[] Spec;
            /// <summary>Spectral centroid, log2(Hz)</summary>
            public readonly float[] Centroid;
            /// <summary>Onset strength 0 .. 1</summary>
            public readonly float[] Flux;
            /// <summary>Voice pitch as log2(Hz), NaN if not voiced</summary>
            public readonly float[] Pitch;
            /// <summary>How voiced a column is 0 .. 1</summary>
            public readonly float[] Voiced;

            /// <summary>Normalized band levels relative to the range of each band over time, Count * BandCount (0 .. 1)</summary>
            public float[] SpecRel;

            /// <summary>A band level with a fractional band index</summary>
            public float SpecAt(int c, double band) => At(Spec, c, band);

            /// <summary>A band level relative to the band's range, with a fractional band index</summary>
            public float SpecRelAt(int c, double band) => At(SpecRel, c, band);

            static float At(float[] s, int c, double band)
            {
                var bc = AudioAnalysis.BandCount;
                band = Math.Clamp(band, 0, bc - 1);
                var b0 = (int)band;
                var b1 = Math.Min(bc - 1, b0 + 1);
                var t = (float)(band - b0);
                var o = c * bc;
                return s[o + b0] + (s[o + b1] - s[o + b0]) * t;
            }

            /// <summary>The mean of a band range per column</summary>
            public float[] BandMean(int b0, int b1, bool relative = false)
            {
                var bc = AudioAnalysis.BandCount;
                var o = new float[Count];
                for (int c = 0; c < Count; ++c)
                {
                    float s = 0;
                    for (int b = b0; b < b1; ++b)
                        s += (relative ? SpecRel : Spec)[c * bc + b];
                    o[c] = s / Math.Max(1, b1 - b0);
                }
                return o;
            }
        }

        /// <summary>A moving average (centered) of a series</summary>
        static float[] SmoothSeries(float[] v, int radius)
        {
            var n = v.Length;
            if (radius <= 0 || n == 0)
                return (float[])v.Clone();
            var o = new float[n];
            double s = 0;
            int lo = 0, hi = -1;
            for (int i = 0; i < n; ++i)
            {
                var wl = Math.Max(0, i - radius);
                var wh = Math.Min(n - 1, i + radius);
                while (hi < wh)
                    s += v[++hi];
                while (lo < wl)
                    s -= v[lo++];
                o[i] = (float)(s / (hi - lo + 1));
            }
            return o;
        }
    }
}
