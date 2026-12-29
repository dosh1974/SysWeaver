using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SysWeaver.Media
{
    /// <summary>
    /// Creates Code 128 bar codes as svg paths (one closed rectangle sub path per bar, no quiet zone, no text).
    /// Only digits can be encoded (code set C, a trailing odd digit is encoded in code set A), optionally as GS1-128 (<see cref="GetGs1Path"/>).
    /// </summary>
    public sealed class SvgBarcodeCode128
    {
        /// <summary>
        /// An instance with a module width of 1 and a height of 32
        /// </summary>
        public static readonly SvgBarcodeCode128 Default = new();


        /// <summary>
        /// Create a bar code generator
        /// </summary>
        /// <param name="width">The width of a module (the most narrow bar), at least 0.001</param>
        /// <param name="height">The bar height, at least 4 modules</param>
        /// <param name="decimalCount">The maximum number of decimals in the path</param>
        public SvgBarcodeCode128(double width = 1, double height = 32, int decimalCount = 1)
        {
            Width = Math.Max(0.001, width);
            Height = Math.Max(Width * 4, height);
            Decimals = Math.Max(0, decimalCount);
            width = Width;
            var w = new double[] { 0, width, width * 2, width * 3, width * 4, width * 5 };
            BarWidths = w;
            //  The texts that are the same for every bar
            var t = new String[w.Length];
            for (int i = 0; i < t.Length; ++i)
                t[i] = S(w[i]);
            BarTexts = t;
            HeightText = "v" + S(Height);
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
        /// Get the path of a bar code (only digits are supported)
        /// </summary>
        /// <param name="data">The data to encode, only the digits 0-9</param>
        /// <param name="offsetX">The left position</param>
        /// <param name="offsetY">The top position</param>
        /// <returns>The svg path</returns>
        /// <exception cref="NotSupportedException">The data contains other chars than digits (not implemented)</exception>
        public String GetPath(String data, double offsetX = 0, double offsetY = 0)
        {
            if (data.IsNumeric(false))
                return UnsafeGetCompactNumericPath(data, offsetX, offsetY);
            if (!data.IsAsciiOnly())
                throw new NotSupportedException("Only ASCII data can be encoded ATM!");
            //  TODO: Implement all
            throw new NotSupportedException("Only digits can be encoded ATM!");
        }

        /// <summary>
        /// Get the path of a GS1-128 bar code: start C, FNC1, digit pairs in code set C, a trailing odd digit in code set A, checksum, stop.
        /// The data is the concatenation of the application identifiers and their values (ex: "0109501101530003" for AI 01 (GTIN));
        /// no FNC1 separators can be inserted, so a variable length field must be the last one.
        /// </summary>
        /// <param name="data">The data to encode, only the digits 0-9</param>
        /// <param name="offsetX">The left position</param>
        /// <param name="offsetY">The top position</param>
        /// <returns>The svg path</returns>
        /// <exception cref="ArgumentException">The data is empty or contains other chars than digits</exception>
        public String GetGs1Path(String data, double offsetX = 0, double offsetY = 0)
        {
            if (!data.IsNumeric(false))
                throw new ArgumentException("Only numeric data can be encoded", nameof(data));
            return UnsafeGetGs1Path(data, offsetX, offsetY);
        }

        /// <summary>
        /// Get the path of a compact numeric bar code (code set C, a trailing odd digit is encoded in code set A)
        /// </summary>
        /// <param name="data">The data to encode, only the digits 0-9</param>
        /// <param name="offsetX">The left position</param>
        /// <param name="offsetY">The top position</param>
        /// <returns>The svg path</returns>
        /// <exception cref="ArgumentException">The data is empty or contains other chars than digits</exception>
        public String GetNumericPath(String data, double offsetX = 0, double offsetY = 0)
        {
            if (!data.IsNumeric(false))
                throw new ArgumentException("Only numeric data can be encoded", nameof(data));
            return UnsafeGetCompactNumericPath(data, offsetX, offsetY);
        }

        /// <summary>
        /// Get the path of a compact numeric bar code without validating the data (other chars than digits gives an invalid bar code or an exception)
        /// </summary>
        /// <param name="data">The data to encode, only the digits 0-9</param>
        /// <param name="offsetX">The left position</param>
        /// <param name="offsetY">The top position</param>
        /// <returns>The svg path</returns>
        public String UnsafeGetCompactNumericPath(String data, double offsetX = 0, double offsetY = 0)
        {
            //  At most: start, a code per char, a switch to code set A, check sum, stop (and FNC1)
            var max = data.Length + 5;
            Span<int> codes = max <= StackCodes ? stackalloc int[StackCodes] : new int[max];
            codes[0] = 105;
            var count = AddNumeric(codes, 1, data);
            count = AddChecksumAndEnd(codes, count);
            return Render(codes.Slice(0, count), offsetX, offsetY);
        }

        /// <summary>
        /// Get the path of a GS1-128 bar code without validating the data (other chars than digits gives an invalid bar code or an exception), see <see cref="GetGs1Path"/>.
        /// Encoded as: start C, FNC1, digit pairs (code set C), a trailing odd digit in code set A, checksum, stop.
        /// </summary>
        /// <param name="data">The data to encode, only the digits 0-9 (application identifiers and their data)</param>
        /// <param name="offsetX">The left position</param>
        /// <param name="offsetY">The top position</param>
        /// <returns>The svg path</returns>
        public String UnsafeGetGs1Path(String data, double offsetX = 0, double offsetY = 0)
        {
            var max = data.Length + 5;
            Span<int> codes = max <= StackCodes ? stackalloc int[StackCodes] : new int[max];
            codes[0] = 105;
            //  FNC1 directly after the start marks the bar code as GS1-128
            codes[1] = 102;
            var count = AddNumeric(codes, 2, data);
            count = AddChecksumAndEnd(codes, count);
            return Render(codes.Slice(0, count), offsetX, offsetY);
        }

        /// <summary>
        /// Add digits when in code set C: digit pairs, a trailing odd digit in code set A (switch with 101)
        /// </summary>
        /// <returns>The new number of codes</returns>
        static int AddNumeric(Span<int> codes, int count, String data)
        {
            var l = data.Length;
            var s2 = l >> 1;
            int o = 0;
            for (int i = 0; i < s2; ++ i)
            {
                int ca = data[o] - '0';
                ++o;
                ca *= 10;
                ca += (data[o] - '0');
                ++o;
                codes[count] = ca;
                ++count;
            }
            if (o < l)
            {
                codes[count] = 101;
                ++count;
                while (o < l)
                {
                    int ca = data[o] - '0';
                    ++o;
                    ca += 16;
                    codes[count] = ca;
                    ++count;
                }
            }
            return count;
        }


        String Render(ReadOnlySpan<int> codes, double x, double y)
        {
            var cl = codes.Length;
            var allWidths = Widths;
            var sw = BarWidths;
            var st = BarTexts;
            var sbh = HeightText;
            var dec = Decimals;
            var sy = S(y);
            //  3 bars per code (4 for the stop), built in a pooled buffer
            var c = new SvgTextBuilder(cl * (3 * (16 + sy.Length + sbh.Length)) + 64);
            try
            {
                for (int i = 0; i < cl; ++i)
                {
                    var w = allWidths[codes[i]];
                    while (w > 0)
                    {
                        var bar = w & 0xf;
                        var width = sw[bar];
                        w >>= 4;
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
                        width = sw[w & 0xf];
                        w >>= 4;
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

        /// <returns>The new number of codes</returns>
        static int AddChecksumAndEnd(Span<int> codes, int count)
        {
            var cl = count;
            //  Check sum
            int cs = 0;
            for (int i = 0; i < cl; ++i)
            {
                var w = i <= 0 ? 1 : i;
                w *= codes[i];
                cs += w;
            }
            codes[count] = cs % 103;
            codes[count + 1] = 108;
            return count + 2;
        }



        /// <summary>
        /// The width of a module (the most narrow bar)
        /// </summary>
        public readonly double Width;
        /// <summary>
        /// The bar height
        /// </summary>
        public readonly double Height;

        static readonly int[] Widths =
        [
            0x222212,
            0x221222,
            0x122222,
            0x322121,
            0x223121,
            0x222131,
            0x312221,
            0x213221,
            0x212231,
            0x312122,
            0x213122,
            0x212132,
            0x232211,
            0x231221,
            0x132221,
            0x222311,
            0x221321,
            0x122321,
            0x112322,
            0x231122,
            0x132122,
            0x212312,
            0x211322,
            0x131213,
            0x222113,
            0x221123,
            0x122123,
            0x212213,
            0x211223,
            0x112223,
            0x321212,
            0x123212,
            0x121232,
            0x323111,
            0x321131,
            0x123131,
            0x313211,
            0x311231,
            0x113231,
            0x313112,
            0x311132,
            0x113132,
            0x331211,
            0x133211,
            0x131231,
            0x321311,
            0x123311,
            0x121331,
            0x121313,
            0x133112,
            0x131132,
            0x311312,
            0x113312,
            0x131312,
            0x321113,
            0x123113,
            0x121133,
            0x311213,
            0x113213,
            0x111233,
            0x111413,
            0x114122,
            0x111134,
            0x422111,
            0x224111,
            0x421121,
            0x124121,
            0x221141,
            0x122141,
            0x412211,
            0x214211,
            0x411221,
            0x114221,
            0x211241,
            0x112241,
            0x112142,
            0x411122,
            0x111314,
            0x211142,
            0x111431,
            0x242111,
            0x241121,
            0x142121,
            0x212411,
            0x211421,
            0x112421,
            0x212114,
            0x211124,
            0x112124,
            0x141212,
            0x121412,
            0x121214,
            0x341111,
            0x143111,
            0x141131,
            0x311411,
            0x113411,
            0x311114,
            0x113114,
            0x141311,
            0x131411,
            0x141113,
            0x131114,
            0x214112,
            0x412112,
            0x232112,
            0x111332,
            0x331112,
            0x2111332,
        ];


    }
}
