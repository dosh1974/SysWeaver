using System;
using System.IO;
using System.Text;

namespace SysWeaver.Minifier.SvgPacking
{
    /// <summary>
    /// How coordinates are quantized: decimal (step 10^-E, or K * 10^-E) or binary fixed point (step 2^-E)
    /// </summary>
    struct Quant
    {
        /// <summary>
        /// The binary step of the file's precision in quantization steps (below 1 if the source decimals are kept): tolerances are in binary steps
        /// </summary>
        public double TolScale;

        public bool Binary;
        public int E;
        /// <summary>
        /// Decimal steps of K * 10^-E (0 for steps of 10^-E), only read (written by other encoders of the format)
        /// </summary>
        public int K;

        /// <summary>
        /// True if the step comes from the file's target step (control points may use a coarser grid)
        /// </summary>
        public bool Targeted => Binary || (K > 0);

        /// <summary>
        /// The decimals of the exact source values
        /// </summary>
        public int Es;

        /// <summary>
        /// Choose the quantization of values with es decimals: lossless decimal if the binary step isn't finer, else binary
        /// </summary>
        public static Quant Choose(int es, QuantSpec spec)
        {
            if (spec.Mode == QuantMode.Lossless)
                return new Quant { E = es, Es = es, TolScale = 1 };
            if (spec.Mode == QuantMode.Decimals)
                return new Quant { E = Math.Min(es, spec.Value), Es = es, TolScale = 1 };
            //  Binary step 2^-f, unless the source decimals are coarser
            var f = spec.Value;
            var bin = Math.Pow(2, -f);
            if (Math.Pow(10, -es) >= bin)
                return new Quant { E = es, Es = es, TolScale = bin / Math.Pow(10, -es) };
            return new Quant { Binary = true, E = f, Es = es, TolScale = 1 };
        }

        public void Write(OutStream hdr)
        {
            if (Binary)
            {
                hdr.VarU(2);
                hdr.VarS(E);
            }
            else if (K > 0)
            {
                hdr.VarU(3);
                hdr.VarU((ulong)E);
                hdr.VarU((ulong)K);
            }
            else
            {
                hdr.VarU(1);
                hdr.VarU((ulong)E);
            }
        }

        public static Quant Read(int kind, InStream hdr)
        {
            Quant q;
            switch (kind)
            {
                case 1:
                    q = new Quant { E = hdr.Int() };
                    break;
                case 2:
                    q = new Quant { Binary = true, E = (int)hdr.VarS() };
                    if ((q.E < -62) || (q.E > 62))
                        throw new InvalidDataException("Bad binary quantization");
                    return q;
                case 3:
                    q = new Quant { E = hdr.Int(), K = hdr.Int() };
                    break;
                default:
                    throw new InvalidDataException("Bad quantization kind " + kind);
            }
            if (q.E > 18)
                throw new InvalidDataException("Bad decimal quantization");
            return q;
        }

        /// <summary>
        /// Quantize a value with Es decimals
        /// </summary>
        public long Q(long x)
        {
            if (!Binary)
                return Numbers.RoundDiv(x, Numbers.Pow10[Es - E] * Math.Max(K, 1));
            Int128 num = x;
            Int128 den = Numbers.Pow10[Es];
            if (E >= 0)
                num <<= E;
            else
                den <<= -E;
            return (long)RoundDiv(num, den);
        }

        /// <summary>
        /// The value of a quantized number
        /// </summary>
        public double ToDouble(long q) => Binary ? Math.ScaleB(q, -E) : q * Math.Max(K, 1) / Math.Pow(10, E);

        static Int128 RoundDiv(Int128 v, Int128 d)
        {
            var h = d >> 1;
            return v >= 0 ? (v + h) / d : -((-v + h) / d);
        }

        /// <summary>
        /// Write a quantized value
        /// </summary>
        public void Format(StringBuilder sb, long v)
        {
            if (!Binary)
            {
                Numbers.Format(sb, v * Math.Max(K, 1), E);
                return;
            }
            if (E <= 0)
            {
                Numbers.Format(sb, v << -E, 0);
                return;
            }
            //  k / 2^E has E decimals
            var d = Math.Min(18, E);
            Int128 m = (Int128)v * Numbers.Pow10[d];
            m = RoundDiv(m, (Int128)1 << E);
            Numbers.Format(sb, (long)m, d);
        }
    }

    enum QuantMode
    {
        Lossless,
        Decimals,
        Binary,
    }

    /// <summary>
    /// The quantization of a file's coordinates
    /// </summary>
    struct QuantSpec
    {
        public QuantMode Mode;
        /// <summary>
        /// The most decimals, or the fractional bits
        /// </summary>
        public int Value;
    }

    /// <summary>
    /// The lossy encoding settings of paths
    /// </summary>
    sealed class PathParams
    {
        /// <summary>
        /// Curves whose control points are this close to the chord (in quantization steps, scaled by the most the curve can bend) become lines, 0 for none
        /// </summary>
        public double FlattenTol;

        /// <summary>
        /// The tolerance of the line simplification in quantization steps (0 for none)
        /// </summary>
        public double SimplifyTol;

        /// <summary>
        /// Control points are stored with a step of 2^CtrlShift quantization steps
        /// </summary>
        public int CtrlShift;
    }
}
