using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SysWeaver.Media
{
    /// <summary>
    /// Creates Code 39 bar codes as svg paths (one closed rectangle sub path per bar, with start / stop chars, no check digit, no quiet zone, no text).
    /// Supported chars: 0-9, A-Z (upper case), '-', '.', ' ', '$', '/', '+' and '%'.
    /// </summary>
    public sealed class SvgBarcodeCode39
    {


        /// <summary>
        /// Create a bar code generator
        /// </summary>
        /// <param name="width">The width of a narrow bar / space, at least 0.001</param>
        /// <param name="height">The bar height, at least 4 narrow widths</param>
        /// <param name="decimalCount">The maximum number of decimals in the path</param>
        /// <param name="barRatio">The width ratio of a wide bar / space to a narrow, clamped to [2, 3]</param>
        public SvgBarcodeCode39(double width = 1, double height = 32, int decimalCount = 1, double barRatio = 2)
        {
            Width = Math.Max(0.001, width);
            Height = Math.Max(Width * 4, height);
            Decimals = Math.Max(0, decimalCount);
            barRatio = Math.Max(2.0, Math.Min(3.0, barRatio));
            width = Width;
            var w = new double[] { 0, width, width * barRatio };
            BarWidths = w;
            //  The texts that are the same for every bar
            BarTexts = [S(w[0]), S(w[1]), S(w[2])];
            HeightText = "v" + S(Height);

/*            List<String> lines = new List<string>();
            foreach (var x in Widths)
                lines.Add("0x" + x.ToString("x") + ",");
            System.IO.File.WriteAllLines(@"D:\Temp\CodeWidths39.txt", lines);
*/

        }

        readonly double[] BarWidths;

        /// <summary>
        /// The formatted <see cref="BarWidths"/>
        /// </summary>
        readonly String[] BarTexts;

        /// <summary>
        /// "v" and the formatted height
        /// </summary>
        readonly String HeightText;

        /// <summary>
        /// The maximum number of decimals
        /// </summary>
        readonly int Decimals;

        String S(double v)
            => DecimalFormat.ToString(v, Decimals);

        /// <summary>
        /// The codes of data with at most this many chars are kept on the stack
        /// </summary>
        const int StackCodes = 128;

        /// <summary>
        /// Get the path of a bar code
        /// </summary>
        /// <param name="data">The data to encode</param>
        /// <param name="offsetX">The left position</param>
        /// <param name="offsetY">The top position</param>
        /// <returns>The svg path</returns>
        /// <exception cref="ArgumentException">The data contains a char that can't be encoded</exception>
        public String GetPath(String data, double offsetX = 0, double offsetY = 0)
        {
            var l = data.Length;
            //  Start, a code per char, stop (no check sum)
            Span<Byte> codes = (l + 2) <= StackCodes ? stackalloc Byte[StackCodes] : new Byte[l + 2];
            codes[0] = 0;
            var m = CharCodes;
            for (int i = 0; i < l; ++i)
            {
                var ch = data[i];
                Byte code;
                if ((ch >= m.Length) || ((code = m[ch]) == 0))
                    throw new ArgumentException("Char '" + data[i] + "' is not valid for Code39!", nameof(data));
                codes[i + 1] = code;
            }
            codes[l + 1] = 0;
            return Render(codes.Slice(0, l + 2), offsetX, offsetY);
        }

     

        String Render(ReadOnlySpan<Byte> codes, double x, double y)
        {
            var cl = codes.Length;
            var allWidths = Widths;
            var sw = BarWidths;
            var st = BarTexts;
            var sbh = HeightText;
            var dec = Decimals;
            var sy = S(y);
            //  5 bars per code, built in a pooled buffer
            var c = new SvgTextBuilder(cl * (5 * (16 + sy.Length + sbh.Length)) + 64);
            try
            {
                for (int i = 0; i < cl; ++i)
                {
                    var w = allWidths[codes[i]];
                    while (w > 0)
                    {
                        var bar = w & 0x3;
                        var width = sw[bar];
                        w >>= 2;
                        var sbw = st[bar];
                        c.Append('M');
                        c.Append(x, dec);
                        c.Append(' ');
                        c.Append(sy);
                        c.Append('h');
                        c.Append(sbw);
                        c.Append(sbh);
                        c.Append("h-");
                        c.Append(sbw);
                        c.Append('z');
                        x += width;
                        width = sw[w & 0x3];
                        w >>= 2;
                        x += width;
                    }
                }
                return c.ToString();
            }
            finally
            {
                c.Dispose();
            }
        }



        /// <summary>
        /// The width of a narrow bar / space
        /// </summary>
        public readonly double Width;
        /// <summary>
        /// The bar height
        /// </summary>
        public readonly double Height;


        static readonly IReadOnlyDictionary<Char, int[]> CodeMap = new Dictionary<Char, int[]>
        {
            { '0', [1] },
            { '1', [2] },
            { '2', [3] },
            { '3', [4] },
            { '4', [5] },
            { '5', [6] },
            { '6', [7] },
            { '7', [8] },
            { '8', [9] },
            { '9', [10] },
            { 'A', [11] },
            { 'B', [12] },
            { 'C', [13] },
            { 'D', [14] },
            { 'E', [15] },
            { 'F', [16] },
            { 'G', [17] },
            { 'H', [18] },
            { 'I', [19] },
            { 'J', [20] },
            { 'K', [21] },
            { 'L', [22] },
            { 'M', [23] },
            { 'N', [24] },
            { 'O', [25] },
            { 'P', [26] },
            { 'Q', [27] },
            { 'R', [28] },
            { 'S', [29] },
            { 'T', [30] },
            { 'U', [31] },
            { 'V', [32] },
            { 'W', [33] },
            { 'X', [34] },
            { 'Y', [35] },
            { 'Z', [36] },
            { '-', [37] },
            { '.', [38] },
            { ' ', [39] },
            { '$', [40] },
            { '/', [41] },
            { '+', [42] },
            { '%', [43] },
        }.Freeze();

        /// <summary>
        /// The code of each char (index: the char, below 128), 0 for chars that can't be encoded
        /// </summary>
        static readonly Byte[] CharCodes = GetCharCodes();

        static Byte[] GetCharCodes()
        {
            var c = new Byte[128];
            foreach (var x in CodeMap)
                c[x.Key] = (Byte)x.Value[0];
            return c;
        }

        static readonly int[] Widths =
        [
            0x56659,
            0x56695,
            0x65596,
            0x655a5,
            0x555a6,
            0x65695,
            0x55696,
            0x556a5,
            0x66595,
            0x56596,
            0x565a5,
            0x65956,
            0x65965,
            0x55966,
            0x65a55,
            0x55a56,
            0x55a65,
            0x66955,
            0x56956,
            0x56965,
            0x56a55,
            0x69556,
            0x69565,
            0x59566,
            0x69655,
            0x59656,
            0x59665,
            0x6a555,
            0x5a556,
            0x5a565,
            0x5a655,
            0x6555a,
            0x65569,
            0x5556a,
            0x65659,
            0x5565a,
            0x55669,
            0x66559,
            0x5655a,
            0x56569,
            0x55999,
            0x59599,
            0x59959,
            0x59995,
        ];

        /// <summary>
        /// An instance with a narrow width of 1, a height of 32 and a wide / narrow ratio of 2
        /// </summary>
        public static readonly SvgBarcodeCode39 Default = new();

    }
}
