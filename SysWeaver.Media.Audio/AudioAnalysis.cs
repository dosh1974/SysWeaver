using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using NAudio.Wave;

namespace SysWeaver.Media
{
    /// <summary>
    /// An analysis of a sound: per frame timelines (loudness, log frequency bands, spectral shape, onsets, the pitch of the dominant centered
    /// voice) and a summary (descriptor vector, tempo, key, and the probabilities of <see cref="AudioModels"/>: vocals, female voice, modern production).
    /// Only the samples are used, never any meta data or the file name.
    /// </summary>
    public sealed class AudioAnalysis
    {
        #region Constants

        /// <summary>The number of log spaced frequency bands</summary>
        public const int BandCount = 36;
        /// <summary>The lower edge of the first band in Hz</summary>
        public const double BandLowHz = 45;
        /// <summary>The upper edge of the last band in Hz</summary>
        public const double BandHighHz = 16000;
        /// <summary>The number of mel frequency cepstrum like coefficients (from the log bands)</summary>
        public const int CepCount = 13;
        /// <summary>The number of buckets of the min / max waveform envelope</summary>
        public const int EnvelopeCount = 4096;

        const double PitchLowHz = 90;
        const double PitchHighHz = 1000;
        const double PitchMinHarmonicHz = 150;
        const int PitchStepsPerOctave = 36;
        const int PitchHarmonics = 12;
        const double PitchMaxHarmonicHz = 5000;
        /// <summary>At most this many frames are analysed, a longer sound uses a larger hop</summary>
        const int MaxFrames = 48000;

        /// <summary>The center frequency of a band in Hz</summary>
        public static double BandHz(double band) => BandLowHz * Math.Pow(BandHighHz / BandLowHz, (band + 0.5) / BandCount);

        #endregion//Constants

        #region Results

        /// <summary>The duration in seconds</summary>
        public double Duration;
        /// <summary>The sample rate of the sound</summary>
        public int SampleRate;
        /// <summary>The number of channels of the sound</summary>
        public int Channels;
        /// <summary>The number of analysed frames</summary>
        public int Frames;
        /// <summary>Frames per second</summary>
        public double FrameRate;

        /// <summary>Per frame: the loudness in dBFS (rms of the mono mix)</summary>
        public float[] Loudness;
        /// <summary>Per frame: the peak level of all channels (0 .. 1)</summary>
        public float[] Peak;
        /// <summary>Per frame and band (Frames * BandCount): the log10 power of the mono mix</summary>
        public float[] Bands;
        /// <summary>Per frame: the spectral centroid as log2(Hz)</summary>
        public float[] Centroid;
        /// <summary>Per frame: the spectral flatness (0 = tonal .. 1 = noise)</summary>
        public float[] Flatness;
        /// <summary>Per frame: the onset strength (positive change of the log bands)</summary>
        public float[] Flux;
        /// <summary>Per frame: the onset strength of the low bands (kick, bass)</summary>
        public float[] FluxLow;
        /// <summary>Per frame: the onset strength of the high bands (hi-hats, cymbals)</summary>
        public float[] FluxHigh;
        /// <summary>Per frame: how centered (mono) the voice band (300 .. 3400 Hz) is, 0 .. 1</summary>
        public float[] CenterVoice;
        /// <summary>Per frame: the pitch of the dominant centered harmonic sound in Hz</summary>
        public float[] Pitch;
        /// <summary>Per frame: the pitch salience (1 = no harmonic structure, higher = stronger)</summary>
        public float[] Salience;
        /// <summary>Per frame: the cepstrum (Frames * CepCount)</summary>
        public float[] Cep;
        /// <summary>The min / max of the mono samples, EnvelopeCount buckets spread evenly over the sound (EnvelopeUsed are set)</summary>
        public float[] EnvelopeMin, EnvelopeMax;
        /// <summary>The number of used envelope buckets</summary>
        public int EnvelopeUsed;
        /// <summary>The energy per pitch class (C, C#, D ...), normalized to sum 1</summary>
        public float[] Chroma;

        /// <summary>Tempo in beats per minute (0 = none found)</summary>
        public double Bpm;
        /// <summary>How clear the beat is (0 = none .. 1 = a perfect pulse)</summary>
        public double PulseClarity;
        /// <summary>The time of the first beat in seconds</summary>
        public double BeatPhase;
        /// <summary>The tonic pitch class of the best matching key (0 = C)</summary>
        public int KeyTonic;
        /// <summary>True if the best matching key is minor</summary>
        public bool KeyMinor;
        /// <summary>The frame where the sound starts (above the silence floor)</summary>
        public int FirstFrame;
        /// <summary>The frame after the last non silent frame</summary>
        public int EndFrame;
        /// <summary>The onset frames (peaks of the onset strength), sorted by time</summary>
        public int[] Onsets;

        /// <summary>The summary of the sound (see <see cref="DescriptorNames"/>)</summary>
        public float[] Descriptor;

        /// <summary>The probability that the sound has vocals</summary>
        public double PVocal;
        /// <summary>The probability that the voice is female (high), if there are vocals</summary>
        public double PFemale;
        /// <summary>The probability of a modern (electronic, produced) sound rather than a traditional / acoustic one</summary>
        public double PModern;

        /// <summary>The names of the values in <see cref="Descriptor"/></summary>
        public static readonly String[] DescriptorNames = BuildNames();

        static String[] BuildNames()
        {
            String[] n =
            [
                "LogDuration", "LoudMean", "LoudStd", "SilentFrac", "Crest",
                "CentroidMean", "CentroidStd", "FlatMean", "FlatStd", "FluxMean", "FluxStd", "OnsetRate",
                "Tempo", "PulseClarity", "LowPulse", "HighPulse",
                "LowEnergy", "MidEnergy", "HighEnergy", "Width", "CenterVoice", "CenterVoiceDiff", "VoiceMod", "VoiceModStd",
                "SalienceMean", "SalienceHigh", "PitchMedian", "PitchSpread", "PitchJitter", "PitchContinuity", "PitchLow", "PitchMid", "PitchHigh",
                "KeyClarity", "MajorMinor", "LogAttack", "LogDecay", "LoudSlope",
            ];
            var all = new String[n.Length + CepCount * 2];
            n.CopyTo(all, 0);
            for (int i = 0; i < CepCount; ++i)
            {
                all[n.Length + i] = "CepMean" + i;
                all[n.Length + CepCount + i] = "CepStd" + i;
            }
            return all;
        }

        /// <summary>The index of a descriptor by name</summary>
        public static int DescriptorIndex(String name) => Array.IndexOf(DescriptorNames, name);

        /// <summary>A descriptor value by name</summary>
        public float Get(String name) => Descriptor[DescriptorIndex(name)];

        #endregion//Results

        #region Analysis

        /// <summary>
        /// Analyse an audio file (decoded by NAudio)
        /// </summary>
        /// <param name="filename">The audio file</param>
        /// <returns>The analysis</returns>
        public static AudioAnalysis FromFile(String filename)
        {
            using var r = new AudioFileReader(filename);
            var ch = Math.Max(1, r.WaveFormat.Channels);
            var est = r.Length / (4L * ch);
            return Analyze(b => r.Read(b), r.WaveFormat.SampleRate, ch, est);
        }

        /// <summary>
        /// Analyse a sound
        /// </summary>
        /// <param name="read">Reads interleaved float samples, returns the number read (0 = the end)</param>
        /// <param name="sampleRate">The sample rate</param>
        /// <param name="channels">The number of channels</param>
        /// <param name="estimatedFrames">The estimated number of sample frames (per channel), 0 if unknown</param>
        /// <returns>The analysis</returns>
        public static AudioAnalysis Analyze(Func<Span<float>, int> read, int sampleRate, int channels, long estimatedFrames)
        {
            var a = new AudioAnalysis
            {
                SampleRate = sampleRate,
                Channels = channels,
            };
            new Streamer(a, sampleRate, channels, estimatedFrames).Run(read);
            a.Summarize();
            AudioModels.Apply(a);
            return a;
        }

        /// <summary>A growable float array</summary>
        sealed class Floats
        {
            public float[] Data = new float[1024];
            public int Count;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(float v)
            {
                if (Count == Data.Length)
                    Array.Resize(ref Data, Data.Length * 2);
                Data[Count++] = v;
            }

            public float[] ToArray() => Data.AsSpan(0, Count).ToArray();
        }

        /// <summary>Decodes the sound block by block and analyses a frame each hop</summary>
        sealed class Streamer
        {
            public Streamer(AudioAnalysis a, int sampleRate, int channels, long estimatedFrames)
            {
                A = a;
                Channels = channels;
                SampleRate = sampleRate;
                var n = sampleRate <= 24000 ? 1024 : sampleRate <= 50000 ? 2048 : 4096;
                N = n;
                //  Short sounds get a finer time resolution, long sounds a hop that keeps the frame count down
                var hop = estimatedFrames > 0 && estimatedFrames < sampleRate * 40L ? n / 8 : n / 4;
                if (estimatedFrames > 0)
                    hop = (int)Math.Max(hop, (estimatedFrames + MaxFrames - 1) / MaxFrames);
                Hop = hop;
                Fft = new AudioFft(n);
                var win = new double[n];
                double ws = 0;
                for (int i = 0; i < n; ++i)
                {
                    win[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / n);
                    ws += win[i];
                }
                //  A full scale sine gives a magnitude of ~1
                var norm = 2.0 / ws;
                for (int i = 0; i < n; ++i)
                    win[i] *= norm;
                Window = win;
                RingM = new float[n];
                RingS = new float[n];
                var half = n >> 1;
                Re = new double[n];
                Im = new double[n];
                MagM = new double[half];
                MagS = new double[half];
                Amp = new double[half];
                White = new double[half];
                Pre = new double[half + 1];
                var df = (double)sampleRate / n;
                Df = df;
                //  Band ranges in bins
                BandStart = new int[BandCount];
                BandEnd = new int[BandCount];
                BandCenterBin = new double[BandCount];
                var ratio = BandHighHz / BandLowHz;
                for (int b = 0; b < BandCount; ++b)
                {
                    var lo = BandLowHz * Math.Pow(ratio, (double)b / BandCount);
                    var hi = BandLowHz * Math.Pow(ratio, (double)(b + 1) / BandCount);
                    BandStart[b] = (int)Math.Ceiling(lo / df);
                    BandEnd[b] = Math.Min(half - 1, (int)Math.Floor(hi / df));
                    BandCenterBin[b] = Math.Min(half - 2, Math.Sqrt(lo * hi) / df);
                }
                VoiceLo = (int)(300 / df);
                VoiceHi = Math.Min(half - 1, (int)(3400 / df));
                AirLo = Math.Min(half - 1, (int)(5000 / df));
                AirHi = Math.Min(half - 1, (int)(12000 / df));
                var pc = (int)Math.Floor(PitchStepsPerOctave * Math.Log2(PitchHighHz / PitchLowHz)) + 1;
                PitchCands = pc;
                PitchScore = new double[pc];
                ChromaLo = Math.Max(1, (int)(80 / df));
                ChromaHi = Math.Min(half - 1, (int)(4000 / df));
                ChromaClass = new int[half];
                for (int k = 0; k < half; ++k)
                {
                    var f = Math.Max(1, k * df);
                    var c = (int)Math.Round(12.0 * Math.Log2(f / 261.6256));
                    ChromaClass[k] = ((c % 12) + 12) % 12;
                }
                EnvMin = new float[EnvelopeCount];
                EnvMax = new float[EnvelopeCount];
                EnvBucket = estimatedFrames > 0 ? Math.Max(1, (estimatedFrames + EnvelopeCount - 1) / EnvelopeCount) : 64;
            }

            readonly AudioAnalysis A;
            readonly int Channels, SampleRate, N, Hop;
            readonly AudioFft Fft;
            readonly double[] Window, Re, Im, MagM, MagS, Amp, White, Pre, PitchScore, BandCenterBin;
            readonly float[] RingM, RingS;
            readonly int[] BandStart, BandEnd, ChromaClass;
            readonly double Df;
            readonly int VoiceLo, VoiceHi, AirLo, AirHi, PitchCands, ChromaLo, ChromaHi;
            int RingPos;
            long Total;
            int SinceFrame;
            double HopSumSq;
            float HopPeak;

            readonly Floats Loud = new(), PeakL = new(), BandsL = new(), Center = new(), PitchL = new(), Sal = new();
            readonly double[] ChromaSum = new double[12];
            double MidPow, SidePow;

            readonly float[] EnvMin, EnvMax;
            long EnvBucket;
            int EnvIndex;
            long EnvFill;
            float CurMin = float.MaxValue, CurMax = float.MinValue;

            public void Run(Func<Span<float>, int> read)
            {
                var ch = Channels;
                var block = ArrayPool<float>.Shared.Rent(ch * 8192);
                try
                {
                    var span = block.AsSpan(0, ch * 8192);
                    for (; ; )
                    {
                        var got = read(span);
                        if (got <= 0)
                            break;
                        var fr = got / ch;
                        for (int i = 0, o = 0; i < fr; ++i, o += ch)
                        {
                            float l = span[o], r = ch > 1 ? span[o + 1] : l;
                            if (ch > 2)
                            {
                                //  Fold the other channels into the center
                                float c = 0;
                                for (int j = 2; j < ch; ++j)
                                    c += span[o + j];
                                c /= (ch - 2);
                                l = 0.75f * l + 0.25f * c;
                                r = 0.75f * r + 0.25f * c;
                            }
                            Push(l, r);
                        }
                    }
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(block);
                }
                //  Flush a partial last hop (if any sound was read at all)
                if (SinceFrame > 0 && Total > 0)
                {
                    for (int i = SinceFrame; i < Hop; ++i)
                        PushRing(0, 0);
                    Frame();
                }
                FlushEnvelope();
                var a = A;
                a.Duration = (double)Total / SampleRate;
                a.FrameRate = (double)SampleRate / Hop;
                a.Frames = Loud.Count;
                a.Loudness = Loud.ToArray();
                a.Peak = PeakL.ToArray();
                a.Bands = BandsL.ToArray();
                a.CenterVoice = Center.ToArray();
                a.Pitch = PitchL.ToArray();
                a.Salience = Sal.ToArray();
                var cs = 0.0;
                foreach (var c in ChromaSum)
                    cs += c;
                a.Chroma = new float[12];
                for (int i = 0; i < 12; ++i)
                    a.Chroma[i] = cs > 0 ? (float)(ChromaSum[i] / cs) : 1f / 12;
                a.EnvelopeMin = EnvMin;
                a.EnvelopeMax = EnvMax;
                a.EnvelopeUsed = EnvIndex;
                a.WidthValue = (float)(SidePow / (MidPow + SidePow + 1e-20));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void PushRing(float l, float r)
            {
                var m = 0.5f * (l + r);
                RingM[RingPos] = m;
                RingS[RingPos] = 0.5f * (l - r);
                RingPos = (RingPos + 1) & (N - 1);
                HopSumSq += m * m;
                ++SinceFrame;
            }

            void Push(float l, float r)
            {
                ++Total;
                var p = Math.Max(Math.Abs(l), Math.Abs(r));
                if (p > HopPeak)
                    HopPeak = p;
                var m = 0.5f * (l + r);
                if (m < CurMin)
                    CurMin = m;
                if (m > CurMax)
                    CurMax = m;
                if (++EnvFill >= EnvBucket)
                    FlushEnvelope();
                PushRing(l, r);
                if (SinceFrame >= Hop)
                    Frame();
            }

            void FlushEnvelope()
            {
                if (EnvFill <= 0)
                    return;
                if (EnvIndex >= EnvelopeCount)
                {
                    //  Full (the length was unknown or wrong): merge pairs, double the bucket size
                    var h = EnvelopeCount >> 1;
                    for (int i = 0; i < h; ++i)
                    {
                        EnvMin[i] = Math.Min(EnvMin[i * 2], EnvMin[i * 2 + 1]);
                        EnvMax[i] = Math.Max(EnvMax[i * 2], EnvMax[i * 2 + 1]);
                    }
                    EnvIndex = h;
                    EnvBucket *= 2;
                }
                EnvMin[EnvIndex] = CurMin;
                EnvMax[EnvIndex] = CurMax;
                ++EnvIndex;
                EnvFill = 0;
                CurMin = float.MaxValue;
                CurMax = float.MinValue;
            }

            void Frame()
            {
                var n = N;
                var half = n >> 1;
                var win = Window;
                var re = Re;
                var im = Im;
                var pos = RingPos;
                for (int i = 0; i < n; ++i)
                {
                    var j = (pos + i) & (n - 1);
                    re[i] = RingM[j] * win[i];
                    im[i] = RingS[j] * win[i];
                }
                var magM = MagM;
                var magS = MagS;
                Fft.TwoReal(re, im, magM, magS);

                var rms = Math.Sqrt(HopSumSq / Math.Max(1, SinceFrame));
                Loud.Add((float)(20.0 * Math.Log10(rms + 1e-7)));
                PeakL.Add(HopPeak);
                HopSumSq = 0;
                HopPeak = 0;
                SinceFrame = 0;

                //  Bands (power of the mid signal)
                for (int b = 0; b < BandCount; ++b)
                {
                    int s = BandStart[b], e = BandEnd[b];
                    double p;
                    if (e >= s)
                    {
                        p = 0;
                        for (int k = s; k <= e; ++k)
                            p += magM[k] * magM[k];
                        p /= (e - s + 1);
                    }
                    else
                    {
                        //  Narrower than a bin: interpolate
                        var x = BandCenterBin[b];
                        var k = (int)x;
                        var f = x - k;
                        var m = magM[k] * (1 - f) + magM[k + 1] * f;
                        p = m * m;
                    }
                    BandsL.Add((float)Math.Log10(p + 1e-12));
                }

                //  Stereo: how centered the voice band is
                double vm = 0, vs = 0;
                for (int k = VoiceLo; k <= VoiceHi; ++k)
                {
                    vm += magM[k] * magM[k];
                    vs += magS[k] * magS[k];
                }
                Center.Add((float)(vm / (vm + vs + 1e-20)));
                double tm = vm, ts = vs;
                for (int k = 1; k < VoiceLo; ++k)
                {
                    tm += magM[k] * magM[k];
                    ts += magS[k] * magS[k];
                }
                for (int k = VoiceHi + 1; k < half; ++k)
                {
                    tm += magM[k] * magM[k];
                    ts += magS[k] * magS[k];
                }
                MidPow += tm;
                SidePow += ts;

                //  Chroma (mid signal)
                for (int k = ChromaLo; k <= ChromaHi; ++k)
                    ChromaSum[ChromaClass[k]] += magM[k] * magM[k];

                //  Pitch of the centered harmonic part (the voice when there is one): subharmonic summation on the whitened (peaks above
                //  the local mean), compressed magnitude of mid minus side, using the harmonics in the voice range only (not the bass)
                var amp = Amp;
                var df = Df;
                var maxBin = Math.Min(half - 2, (int)(PitchMaxHarmonicHz / df));
                var minHarmBin = PitchMinHarmonicHz / df;
                var lowBin = (int)Math.Ceiling(minHarmBin);
                var pre = Pre;
                pre[0] = 0;
                for (int k = 0; k < half; ++k)
                {
                    var v = magM[k] - 1.5 * magS[k];
                    v = v > 0 ? Math.Sqrt(v) : 0;
                    amp[k] = v;
                    pre[k + 1] = pre[k] + v;
                }
                double ampSum = 0;
                for (int k = 0; k < half; ++k)
                {
                    var r = Math.Max(2, (int)(k * 0.12));
                    var a0 = Math.Max(0, k - r);
                    var a1 = Math.Min(half, k + r + 1);
                    var env = (pre[a1] - pre[a0]) / (a1 - a0);
                    var v = Math.Max(0, Raw(k) - env);
                    White[k] = v;
                    if (k >= lowBin && k <= maxBin)
                        ampSum += v;
                }
                double Raw(int k) => amp[k];
                amp = White;
                var ampMean = ampSum / Math.Max(1, maxBin - lowBin + 1);
                var scores = PitchScore;
                int best = 0;
                double bestScore = 0;
                for (int c = 0; c < PitchCands; ++c)
                {
                    var f0 = PitchLowHz * Math.Pow(2.0, (double)c / PitchStepsPerOctave);
                    double s = 0, w = 1, ws = 0;
                    for (int h = 1; h <= PitchHarmonics; ++h, w *= 0.86)
                    {
                        var x = h * f0 / df;
                        if (x >= maxBin)
                            break;
                        if (x < minHarmBin)
                            continue;
                        var k = (int)x;
                        var f = x - k;
                        s += w * (amp[k] * (1 - f) + amp[k + 1] * f);
                        ws += w;
                    }
                    s = ws > 0 ? s / ws : 0;
                    scores[c] = s;
                    if (s > bestScore)
                    {
                        bestScore = s;
                        best = c;
                    }
                }
                double fc = best;
                if (best > 0 && best < PitchCands - 1)
                {
                    var y0 = scores[best - 1];
                    var y1 = scores[best];
                    var y2 = scores[best + 1];
                    var d = y0 - 2 * y1 + y2;
                    if (d < 0)
                        fc += Math.Clamp(0.5 * (y0 - y2) / d, -0.5, 0.5);
                }
                PitchL.Add((float)(PitchLowHz * Math.Pow(2.0, fc / PitchStepsPerOctave)));
                Sal.Add(ampMean > 1e-9 ? (float)(bestScore / ampMean) : 0f);
            }
        }

        /// <summary>The share of the side (L - R) power, set while streaming</summary>
        float WidthValue;

        #endregion//Analysis

        #region Summary

        static double Mean(ReadOnlySpan<float> v)
        {
            if (v.Length == 0)
                return 0;
            double s = 0;
            foreach (var x in v)
                s += x;
            return s / v.Length;
        }

        static double Std(ReadOnlySpan<float> v, double mean)
        {
            if (v.Length < 2)
                return 0;
            double s = 0;
            foreach (var x in v)
            {
                var d = x - mean;
                s += d * d;
            }
            return Math.Sqrt(s / v.Length);
        }

        /// <summary>A moving average (centered, window in frames)</summary>
        static float[] Smooth(ReadOnlySpan<float> v, int window)
        {
            var n = v.Length;
            var o = new float[n];
            if (n == 0)
                return o;
            var h = Math.Max(0, window / 2);
            double s = 0;
            int lo = 0, hi = -1;
            for (int i = 0; i < n; ++i)
            {
                var wantLo = Math.Max(0, i - h);
                var wantHi = Math.Min(n - 1, i + h);
                while (hi < wantHi)
                    s += v[++hi];
                while (lo < wantLo)
                    s -= v[lo++];
                o[i] = (float)(s / (hi - lo + 1));
            }
            return o;
        }

        /// <summary>The normalized autocorrelation of a mean removed signal, for lags 0 .. maxLag</summary>
        static double[] AutoCorr(ReadOnlySpan<float> v, int maxLag)
        {
            var n = v.Length;
            var m = Mean(v);
            var r = new double[maxLag + 1];
            for (int l = 0; l <= maxLag && l < n; ++l)
            {
                double s = 0;
                for (int i = 0; i + l < n; ++i)
                    s += (v[i] - m) * (v[i + l] - m);
                r[l] = s;
            }
            var z = r[0];
            if (z <= 0)
                return new double[maxLag + 1];
            for (int l = 0; l <= maxLag; ++l)
                r[l] /= z;
            return r;
        }

        static double Lerp(double[] r, double x)
        {
            if (x < 0 || x >= r.Length - 1)
                return 0;
            var i = (int)x;
            var f = x - i;
            return r[i] * (1 - f) + r[i + 1] * f;
        }

        // Krumhansl-Kessler key profiles
        static readonly double[] MajorProfile = [6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88];
        static readonly double[] MinorProfile = [6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17];

        static double Correlate(float[] chroma, double[] profile, int tonic)
        {
            double ma = 0, mb = 0;
            for (int i = 0; i < 12; ++i)
            {
                ma += chroma[i];
                mb += profile[i];
            }
            ma /= 12;
            mb /= 12;
            double sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < 12; ++i)
            {
                var a = chroma[(i + tonic) % 12] - ma;
                var b = profile[i] - mb;
                sab += a * b;
                saa += a * a;
                sbb += b * b;
            }
            return sab / Math.Sqrt(saa * sbb + 1e-20);
        }

        void Summarize()
        {
            var n = Frames;
            var fr = FrameRate;
            var d = new float[DescriptorNames.Length];
            Descriptor = d;
            Centroid = new float[n];
            Flatness = new float[n];
            Flux = new float[n];
            FluxLow = new float[n];
            FluxHigh = new float[n];
            Cep = new float[n * CepCount];
            Onsets = [];
            if (n < 4)
            {
                FirstFrame = 0;
                EndFrame = n;
                return;
            }
            var bands = Bands;
            var loud = Loudness;

            //  Silence
            float maxLoud = -200;
            foreach (var l in loud)
                if (l > maxLoud)
                    maxLoud = l;
            var silentBelow = Math.Max(maxLoud - 50, -75);
            var active = new bool[n];
            int activeCount = 0;
            FirstFrame = -1;
            EndFrame = 0;
            for (int t = 0; t < n; ++t)
            {
                if (loud[t] <= silentBelow)
                    continue;
                active[t] = true;
                ++activeCount;
                if (FirstFrame < 0)
                    FirstFrame = t;
                EndFrame = t + 1;
            }
            if (FirstFrame < 0)
            {
                FirstFrame = 0;
                EndFrame = n;
                activeCount = n;
                for (int t = 0; t < n; ++t)
                    active[t] = true;
            }

            //  Band derived per frame values
            var lowBand = 0;
            while (lowBand < BandCount && BandHz(lowBand) < 150)
                ++lowBand;
            var highBand = 0;
            while (highBand < BandCount && BandHz(highBand) < 5000)
                ++highBand;
            var midEnd = 0;
            while (midEnd < BandCount && BandHz(midEnd) < 2000)
                ++midEnd;
            var flatLo = 0;
            while (flatLo < BandCount && BandHz(flatLo) < 100)
                ++flatLo;
            var flatHi = flatLo;
            while (flatHi < BandCount && BandHz(flatHi) < 10000)
                ++flatHi;
            var voiceLo = 0;
            while (voiceLo < BandCount && BandHz(voiceLo) < 300)
                ++voiceLo;
            var voiceHi = voiceLo;
            while (voiceHi < BandCount && BandHz(voiceHi) < 3400)
                ++voiceHi;
            var bandW = new double[BandCount];
            for (int b = 0; b < BandCount; ++b)
                bandW[b] = BandHz(b) / 1000.0;
            var logHz = new double[BandCount];
            for (int b = 0; b < BandCount; ++b)
                logHz[b] = Math.Log2(BandHz(b));
            //  DCT-II basis for the cepstrum
            var dct = new double[CepCount * BandCount];
            for (int c = 0; c < CepCount; ++c)
                for (int b = 0; b < BandCount; ++b)
                    dct[c * BandCount + b] = Math.Cos(Math.PI * c * (b + 0.5) / BandCount) * (c == 0 ? Math.Sqrt(1.0 / BandCount) : Math.Sqrt(2.0 / BandCount));
            double eLow = 0, eMid = 0, eHigh = 0, eAll = 0;
            var voiceE = new float[n];
            //  Bands below the floor don't count as change (noise in silence)
            var floor = (float)((silentBelow - 20) / 10.0);
            for (int t = 0; t < n; ++t)
            {
                var o = t * BandCount;
                double ps = 0, pc = 0, lsum = 0, vsum = 0;
                double fx = 0, fl = 0, fh = 0;
                for (int b = 0; b < BandCount; ++b)
                {
                    var lb = bands[o + b];
                    //  The band power (the mean bin power times the width of the band, proportional to its frequency)
                    var p = Math.Pow(10, lb) * bandW[b];
                    ps += p;
                    pc += p * logHz[b];
                    if (b >= flatLo && b < flatHi)
                        lsum += Math.Log(Math.Pow(10, lb) + 1e-12);
                    if (b >= voiceLo && b < voiceHi)
                        vsum += p;
                    if (active[t])
                    {
                        eAll += p;
                        if (b < lowBand)
                            eLow += p;
                        else if (b < midEnd)
                            eMid += p;
                        if (b >= highBand)
                            eHigh += p;
                    }
                    if (t > 0)
                    {
                        var prev = Math.Max(bands[o - BandCount + b], floor);
                        var cur = Math.Max(lb, floor);
                        var df = cur - prev;
                        if (df > 0)
                        {
                            fx += df;
                            if (b < lowBand)
                                fl += df;
                            if (b >= highBand)
                                fh += df;
                        }
                    }
                }
                Centroid[t] = (float)(ps > 0 ? pc / ps : 10);
                double fsum = 0;
                for (int b = flatLo; b < flatHi; ++b)
                    fsum += Math.Pow(10, bands[o + b]);
                var fn = flatHi - flatLo;
                var am = fsum / Math.Max(1, fn);
                var gm = Math.Exp(lsum / Math.Max(1, fn));
                Flatness[t] = (float)(am > 0 ? Math.Min(1, gm / am) : 1);
                Flux[t] = (float)(fx / BandCount);
                FluxLow[t] = (float)(fl / Math.Max(1, lowBand));
                FluxHigh[t] = (float)(fh / Math.Max(1, BandCount - highBand));
                voiceE[t] = (float)Math.Log10(vsum + 1e-12);
                for (int c = 0; c < CepCount; ++c)
                {
                    double s = 0;
                    var co = c * BandCount;
                    for (int b = 0; b < BandCount; ++b)
                        s += dct[co + b] * bands[o + b];
                    Cep[t * CepCount + c] = (float)s;
                }
            }

            //  Values of the active frames
            var act = new float[activeCount];
            void Pick(float[] src)
            {
                int j = 0;
                for (int t = 0; t < n; ++t)
                    if (active[t])
                        act[j++] = src[t];
            }

            int i = 0;
            d[i++] = (float)Math.Log10(Math.Max(0.05, Duration));
            Pick(loud);
            var lm = Mean(act);
            d[i++] = (float)lm;
            d[i++] = (float)Std(act, lm);
            d[i++] = (float)(1.0 - (double)activeCount / n);
            float maxPeak = 0;
            foreach (var p in Peak)
                if (p > maxPeak)
                    maxPeak = p;
            d[i++] = (float)(20.0 * Math.Log10(maxPeak + 1e-7) - lm);
            Pick(Centroid);
            var cm = Mean(act);
            d[i++] = (float)cm;
            d[i++] = (float)Std(act, cm);
            Pick(Flatness);
            var fm = Mean(act);
            d[i++] = (float)fm;
            d[i++] = (float)Std(act, fm);
            Pick(Flux);
            var xm = Mean(act);
            d[i++] = (float)xm;
            d[i++] = (float)Std(act, xm);

            //  Onsets: peaks of the onset strength above a local threshold
            var onset = Smooth(Flux, 3);
            var localMean = Smooth(onset, (int)Math.Max(3, fr * 0.5));
            var gMean = Mean(onset);
            var gStd = Std(onset, gMean);
            var minGap = Math.Max(1, (int)(fr * 0.05));
            var ons = new System.Collections.Generic.List<int>();
            int last = -minGap;
            for (int t = 1; t < n - 1; ++t)
            {
                var v = onset[t];
                if (!active[t] || v < onset[t - 1] || v < onset[t + 1])
                    continue;
                if (v < localMean[t] + 0.5 * gStd || v < gMean * 0.5)
                    continue;
                if (t - last < minGap)
                    continue;
                ons.Add(t);
                last = t;
            }
            Onsets = ons.ToArray();
            var activeSec = Math.Max(0.1, activeCount / fr);
            d[i++] = (float)(ons.Count / activeSec);

            //  Tempo: autocorrelation of the onset strength (40 .. 220 bpm), weighted towards 120 bpm, with a comb over the multiples
            var oe = new float[n];
            for (int t = 0; t < n; ++t)
                oe[t] = Math.Max(0, onset[t] - localMean[t]);
            var minLag = (int)Math.Floor(fr * 60.0 / 220.0);
            var maxLag = (int)Math.Ceiling(fr * 60.0 / 40.0);
            var acLen = Math.Min(n - 1, maxLag * 3 + 2);
            double bpm = 0, clarity = 0, lowPulse = 0, highPulse = 0;
            if (minLag >= 1 && acLen > maxLag)
            {
                var r = AutoCorr(oe, acLen);
                double bestScore = 0;
                int bestLag = 0;
                for (int l = Math.Max(1, minLag); l <= maxLag; ++l)
                {
                    if (r[l] < r[l - 1] || r[l] < r[l + 1])
                        continue;
                    var b = 60.0 * fr / l;
                    var oct = Math.Log2(b / 120.0);
                    var w = Math.Exp(-0.5 * oct * oct / (0.9 * 0.9));
                    var s = w * (r[l] + 0.5 * Lerp(r, 2.0 * l) + 0.33 * Lerp(r, 3.0 * l));
                    if (s > bestScore)
                    {
                        bestScore = s;
                        bestLag = l;
                    }
                }
                if (bestLag > 0)
                {
                    double lag = bestLag;
                    var y0 = r[bestLag - 1];
                    var y1 = r[bestLag];
                    var y2 = r[bestLag + 1];
                    var dd = y0 - 2 * y1 + y2;
                    if (dd < 0)
                        lag += Math.Clamp(0.5 * (y0 - y2) / dd, -0.5, 0.5);
                    bpm = 60.0 * fr / lag;
                    clarity = Math.Clamp(r[bestLag], 0, 1);
                    var rl = AutoCorr(FluxLow, Math.Min(n - 1, bestLag + 2));
                    lowPulse = Math.Clamp(Lerp(rl, lag), 0, 1);
                    var rh = AutoCorr(FluxHigh, Math.Min(n - 1, bestLag + 2));
                    highPulse = Math.Clamp(Lerp(rh, lag), 0, 1);
                    //  Phase: the offset where the onsets line up best with the beat grid
                    var steps = Math.Max(1, (int)lag);
                    double bestPh = 0, bestSum = -1;
                    for (int ph = 0; ph < steps; ++ph)
                    {
                        double s = 0;
                        for (double x = ph; x < n; x += lag)
                            s += oe[(int)x];
                        if (s > bestSum)
                        {
                            bestSum = s;
                            bestPh = ph;
                        }
                    }
                    BeatPhase = bestPh / fr;
                }
            }
            Bpm = bpm;
            PulseClarity = clarity;
            d[i++] = (float)(bpm / 100.0);
            d[i++] = (float)clarity;
            d[i++] = (float)lowPulse;
            d[i++] = (float)highPulse;

            eAll = Math.Max(eAll, 1e-20);
            d[i++] = (float)(eLow / eAll);
            d[i++] = (float)(eMid / eAll);
            d[i++] = (float)(eHigh / eAll);
            d[i++] = WidthValue;
            Pick(CenterVoice);
            var cvm = Mean(act);
            d[i++] = (float)cvm;
            d[i++] = (float)(cvm - (1.0 - WidthValue));

            //  Voice band modulation (syllables, 3 .. 10 Hz): fast minus slow smoothing of the voice band energy
            var fast = Smooth(voiceE, (int)Math.Max(1, fr * 0.05));
            var slow = Smooth(voiceE, (int)Math.Max(3, fr * 0.3));
            var mod = new float[n];
            for (int t = 0; t < n; ++t)
                mod[t] = fast[t] - slow[t];
            Pick(mod);
            var mm = Mean(act);
            var ms = Std(act, mm);
            Pick(voiceE);
            var vem = Mean(act);
            d[i++] = (float)(ms / (Std(act, vem) + 1e-6));
            //  How the modulation varies over the sound (verses vs instrumental parts)
            var modAbs = new float[n];
            for (int t = 0; t < n; ++t)
                modAbs[t] = Math.Abs(mod[t]);
            var modEnv = Smooth(modAbs, (int)Math.Max(3, fr * 2));
            Pick(modEnv);
            var mem = Mean(act);
            d[i++] = (float)(Std(act, mem) / (mem + 1e-6));

            //  Pitch: over the most salient third of the active frames
            Pick(Salience);
            var salMean = Mean(act);
            d[i++] = (float)salMean;
            var sorted = (float[])act.Clone();
            Array.Sort(sorted);
            var salThr = sorted.Length > 0 ? sorted[(int)(sorted.Length * 0.67)] : 0;
            d[i++] = sorted.Length > 0 ? sorted[(int)(sorted.Length * 0.9)] : 0;
            var pitches = new System.Collections.Generic.List<float>();
            double jitter = 0, cont = 0;
            int jn = 0, pairs = 0;
            float prevP = 0;
            bool prevOk = false;
            for (int t = 0; t < n; ++t)
            {
                var ok = active[t] && Salience[t] >= salThr && Salience[t] > 1.2f;
                if (ok)
                {
                    var lp = (float)Math.Log2(Pitch[t]);
                    pitches.Add(lp);
                    if (prevOk)
                    {
                        ++pairs;
                        var cents = Math.Abs(lp - prevP) * 1200;
                        if (cents < 100)
                        {
                            jitter += cents;
                            ++jn;
                            ++cont;
                        }
                    }
                    prevP = lp;
                }
                prevOk = ok;
            }
            if (pitches.Count > 0)
            {
                pitches.Sort();
                var pc = pitches.Count;
                d[i++] = pitches[pc / 2];
                d[i++] = pitches[(int)(pc * 0.9)] - pitches[(int)(pc * 0.1)];
                d[i++] = (float)(jn > 0 ? jitter / jn : 0);
                d[i++] = (float)(pairs > 0 ? cont / pairs : 0);
                int lo = 0, mi = 0, hi = 0;
                var l180 = Math.Log2(180);
                var l330 = Math.Log2(330);
                foreach (var p in pitches)
                {
                    if (p < l180)
                        ++lo;
                    else if (p < l330)
                        ++mi;
                    else
                        ++hi;
                }
                d[i++] = (float)lo / pc;
                d[i++] = (float)mi / pc;
                d[i++] = (float)hi / pc;
            }
            else
            {
                d[i++] = (float)Math.Log2(200);
                d[i++] = 0;
                d[i++] = 0;
                d[i++] = 0;
                d[i++] = 0;
                d[i++] = 0;
                d[i++] = 0;
            }

            //  Key
            double bestMaj = -2, bestMin = -2;
            int majT = 0, minT = 0;
            for (int k = 0; k < 12; ++k)
            {
                var cma = Correlate(Chroma, MajorProfile, k);
                if (cma > bestMaj)
                {
                    bestMaj = cma;
                    majT = k;
                }
                var cmi = Correlate(Chroma, MinorProfile, k);
                if (cmi > bestMin)
                {
                    bestMin = cmi;
                    minT = k;
                }
            }
            KeyMinor = bestMin > bestMaj;
            KeyTonic = KeyMinor ? minT : majT;
            d[i++] = (float)Math.Max(bestMaj, bestMin);
            d[i++] = (float)(bestMaj - bestMin);

            //  Attack and decay of the loudest part
            var sl = Smooth(loud, (int)Math.Max(1, fr * 0.05));
            int pk = 0;
            for (int t = 1; t < n; ++t)
                if (sl[t] > sl[pk])
                    pk = t;
            var st = pk;
            while (st > 0 && sl[st - 1] > sl[pk] - 30)
                --st;
            var en = pk;
            while (en < n - 1 && sl[en] > sl[pk] - 20)
                ++en;
            d[i++] = (float)Math.Log10((pk - st) / fr + 0.005);
            d[i++] = (float)Math.Log10((en - pk) / fr + 0.005);
            //  The loudness trend (rising / falling) over the active part, in dB per (active) duration
            {
                double sx = 0, sy = 0, sxx = 0, sxy = 0;
                int c = 0;
                for (int t = FirstFrame; t < EndFrame; ++t)
                {
                    var x = (double)(t - FirstFrame) / Math.Max(1, EndFrame - FirstFrame);
                    sx += x;
                    sy += sl[t];
                    sxx += x * x;
                    sxy += x * sl[t];
                    ++c;
                }
                var den = c * sxx - sx * sx;
                d[i++] = (float)(den > 1e-9 ? (c * sxy - sx * sy) / den / 10.0 : 0);
            }

            //  Cepstrum mean and std
            var cepCol = new float[activeCount];
            for (int c = 0; c < CepCount; ++c)
            {
                int j = 0;
                for (int t = 0; t < n; ++t)
                    if (active[t])
                        cepCol[j++] = Cep[t * CepCount + c];
                var m = Mean(cepCol);
                d[i + c] = (float)m;
                d[i + CepCount + c] = (float)Std(cepCol, m);
            }
            i += CepCount * 2;
            for (int k = 0; k < d.Length; ++k)
                if (!float.IsFinite(d[k]))
                    d[k] = 0;
        }

        #endregion//Summary
    }
}
