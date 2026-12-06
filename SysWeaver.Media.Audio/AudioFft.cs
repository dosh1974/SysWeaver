using System;

namespace SysWeaver.Media
{
    /// <summary>
    /// A radix-2 complex FFT of a fixed size, used to transform two real signals at once (packed as the real and imaginary part)
    /// </summary>
    sealed class AudioFft
    {
        /// <summary>
        /// Create an FFT
        /// </summary>
        /// <param name="size">The size, a power of two (at least 4)</param>
        public AudioFft(int size)
        {
            if ((size < 4) || ((size & (size - 1)) != 0))
                throw new ArgumentException("The size must be a power of two", nameof(size));
            Size = size;
            var half = size >> 1;
            var cos = new double[half];
            var sin = new double[half];
            for (int i = 0; i < half; ++i)
            {
                var a = -2.0 * Math.PI * i / size;
                cos[i] = Math.Cos(a);
                sin[i] = Math.Sin(a);
            }
            Cos = cos;
            Sin = sin;
            var bits = 0;
            while ((1 << bits) < size)
                ++bits;
            var rev = new int[size];
            for (int i = 0; i < size; ++i)
            {
                int r = 0;
                for (int b = 0; b < bits; ++b)
                    r |= ((i >> b) & 1) << (bits - 1 - b);
                rev[i] = r;
            }
            Reverse = rev;
        }

        /// <summary>
        /// The size of the transform
        /// </summary>
        public readonly int Size;
        readonly double[] Cos;
        readonly double[] Sin;
        readonly int[] Reverse;

        /// <summary>
        /// In place forward transform
        /// </summary>
        /// <param name="re">The real parts (Size values)</param>
        /// <param name="im">The imaginary parts (Size values)</param>
        public void Forward(Span<double> re, Span<double> im)
        {
            var n = Size;
            var rev = Reverse;
            for (int i = 0; i < n; ++i)
            {
                var j = rev[i];
                if (j <= i)
                    continue;
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
            var cos = Cos;
            var sin = Sin;
            for (int len = 2; len <= n; len <<= 1)
            {
                var halfLen = len >> 1;
                var step = n / len;
                for (int s = 0; s < n; s += len)
                {
                    for (int k = 0, t = 0; k < halfLen; ++k, t += step)
                    {
                        var wr = cos[t];
                        var wi = sin[t];
                        var a = s + k;
                        var b = a + halfLen;
                        var xr = re[b] * wr - im[b] * wi;
                        var xi = re[b] * wi + im[b] * wr;
                        re[b] = re[a] - xr;
                        im[b] = im[a] - xi;
                        re[a] += xr;
                        im[a] += xi;
                    }
                }
            }
        }

        /// <summary>
        /// Transform two real signals at once and return the magnitudes of both (bins 0 .. Size / 2 - 1)
        /// </summary>
        /// <param name="a">The first signal (Size values), destroyed (used as the real part)</param>
        /// <param name="b">The second signal (Size values), destroyed (used as the imaginary part)</param>
        /// <param name="magA">Receives the magnitudes of the first signal (Size / 2 values)</param>
        /// <param name="magB">Receives the magnitudes of the second signal (Size / 2 values)</param>
        public void TwoReal(Span<double> a, Span<double> b, Span<double> magA, Span<double> magB)
        {
            Forward(a, b);
            var n = Size;
            var half = n >> 1;
            magA[0] = Math.Abs(a[0]);
            magB[0] = Math.Abs(b[0]);
            for (int k = 1; k < half; ++k)
            {
                var j = n - k;
                //  A = (X[k] + conj(X[n-k])) / 2, B = (X[k] - conj(X[n-k])) / 2i
                var ar = 0.5 * (a[k] + a[j]);
                var ai = 0.5 * (b[k] - b[j]);
                var br = 0.5 * (b[k] + b[j]);
                var bi = -0.5 * (a[k] - a[j]);
                magA[k] = Math.Sqrt(ar * ar + ai * ai);
                magB[k] = Math.Sqrt(br * br + bi * bi);
            }
        }
    }
}
