using System;
using System.Collections.Generic;
using SysWeaver.Compression;
using SysWeaver.Minifier.SvgPacking;

namespace SysWeaver.Minifier
{
    /// <summary>
    /// SvgPack: many svg files in one compact binary file (.svgBin), about 5 times smaller than the minified svg text compressed with Brotli.
    /// The structure, the attributes and the path data are stored in separate streams, path coordinates as deltas on a grid (see <see cref="SvgPackParams"/>),
    /// shared borders as copies of earlier points, and the whole is Brotli compressed.
    /// The restored files render like the originals within the tolerances, the text is not the same.
    /// Build a bundle with <see cref="SvgPackBundle"/>, read it with <see cref="Unpack(ReadOnlySpan{byte})"/>
    /// or in a browser with svg/svgpack.js (served by <see cref="SvgPackService"/>).
    /// </summary>
    public static class SvgPack
    {
        /// <summary>
        /// The file extension of packed bundles
        /// </summary>
        public const String FileExtension = ".svgBin";

        /// <summary>
        /// Pack files into a bundle
        /// </summary>
        /// <param name="files">The files: the name in the bundle and the svg text</param>
        /// <param name="p">The options, null for the defaults</param>
        /// <returns>The packed data (Brotli compressed)</returns>
        public static Byte[] Pack(IEnumerable<KeyValuePair<String, String>> files, SvgPackParams p = null)
        {
            var b = new SvgPackBundle(p);
            foreach (var f in files)
                b.Add(f.Key, f.Value);
            return b.GetPacked();
        }

        /// <summary>
        /// Read the files of a packed bundle (a .svgBin file)
        /// </summary>
        /// <param name="packed">The packed data (Brotli compressed)</param>
        /// <returns>The name and the svg text of every file, in the order they were added</returns>
        /// <exception cref="System.IO.InvalidDataException">The data is damaged</exception>
        /// <exception cref="NotSupportedException">The data was made with options that this decoder doesn't read</exception>
        public static IReadOnlyList<KeyValuePair<String, String>> Unpack(ReadOnlySpan<Byte> packed) => UnpackBinary(Decompress(packed));

        /// <summary>
        /// Read the files of a bundle that isn't compressed (see <see cref="SvgPackBundle.GetBinary"/>)
        /// </summary>
        /// <param name="binary">The binary data</param>
        /// <returns>The name and the svg text of every file, in the order they were added</returns>
        /// <exception cref="System.IO.InvalidDataException">The data is damaged</exception>
        /// <exception cref="NotSupportedException">The data was made with options that this decoder doesn't read</exception>
        public static IReadOnlyList<KeyValuePair<String, String>> UnpackBinary(Byte[] binary)
        {
            ArgumentNullException.ThrowIfNull(binary);
            try
            {
                return BlobFormat.Read(binary);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                throw new System.IO.InvalidDataException("Damaged SvgPack data", ex);
            }
            catch (IndexOutOfRangeException ex)
            {
                throw new System.IO.InvalidDataException("Damaged SvgPack data", ex);
            }
            catch (OverflowException ex)
            {
                throw new System.IO.InvalidDataException("Damaged SvgPack data", ex);
            }
        }

        /// <summary>
        /// Brotli compress binary data (quality 11, 2^24 byte window)
        /// </summary>
        /// <param name="binary">The binary data</param>
        /// <returns>The compressed data</returns>
        public static Byte[] Compress(ReadOnlySpan<Byte> binary) => CompManager.GetFromHttp("br").GetCompressed(binary, CompEncoderLevels.Best, true).ToArray();

        /// <summary>
        /// Brotli decompress packed data
        /// </summary>
        /// <param name="packed">The packed data</param>
        /// <returns>The binary data</returns>
        public static Byte[] Decompress(ReadOnlySpan<Byte> packed) => CompManager.GetFromHttp("br").GetDecompressedArray(packed);
    }
}
