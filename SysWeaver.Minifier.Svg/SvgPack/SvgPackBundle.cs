using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using SysWeaver.Minifier.SvgPacking;

namespace SysWeaver.Minifier
{
    /// <summary>
    /// Builds an SvgPack bundle: many svg files in one compact binary file (see <see cref="SvgPack"/>).
    /// Add the files, then get the packed data. Not thread safe.
    /// </summary>
    /// <example>
    /// <code>
    /// var bundle = new SvgPackBundle();
    /// bundle.AddFile("icons/home.svg", "home.svg");
    /// bundle.Add("logo.svg", logoText);
    /// File.WriteAllBytes("icons.svgBin", bundle.GetPacked());
    /// </code>
    /// </example>
    public sealed class SvgPackBundle
    {
        /// <summary>
        /// Create an empty bundle
        /// </summary>
        /// <param name="p">The options, null for the defaults</param>
        public SvgPackBundle(SvgPackParams p = null)
        {
            p ??= new SvgPackParams();
            p.Validate();
            Params = p;
        }

        /// <summary>
        /// The options of the bundle
        /// </summary>
        public readonly SvgPackParams Params;

        readonly List<String> FileNames = new();
        readonly List<String> Texts = new();
        readonly HashSet<String> NameSet = new(StringComparer.Ordinal);

        /// <summary>
        /// The packed data of the files added so far (null if files were added since)
        /// </summary>
        Byte[] Binary;

        /// <summary>
        /// The number of files in the bundle
        /// </summary>
        public int Count => FileNames.Count;

        /// <summary>
        /// The names of the files, in the order they were added (the order of <see cref="SvgPack.Unpack(ReadOnlySpan{byte})"/>)
        /// </summary>
        public IReadOnlyList<String> Names => FileNames;

        /// <summary>
        /// True if a file with this name was added
        /// </summary>
        /// <param name="name">The name of a file</param>
        public bool Contains(String name) => NameSet.Contains(name);

        /// <summary>
        /// Add a file
        /// </summary>
        /// <param name="name">The name of the file in the bundle, ex: "icons/home.svg" (unique, any text without zero chars)</param>
        /// <param name="svgText">The svg text</param>
        /// <exception cref="ArgumentException">The name is empty, already used or contains a zero char, or the text contains control chars that xml doesn't allow</exception>
        public void Add(String name, String svgText)
        {
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(svgText);
            if (name.Length == 0)
                throw new ArgumentException("The name is empty", nameof(name));
            if (name.Contains('\0'))
                throw new ArgumentException("The name contains a zero char", nameof(name));
            foreach (var c in svgText)
            {
                //  Not allowed in xml, the format uses some of them as markers
                if ((c < 0x20) && (c != '\t') && (c != '\n') && (c != '\r'))
                    throw new ArgumentException("The svg text of \"" + name + "\" contains the control char " + (int)c, nameof(svgText));
            }
            if (!NameSet.Add(name))
                throw new ArgumentException("A file named \"" + name + "\" was already added", nameof(name));
            FileNames.Add(name);
            Texts.Add(svgText);
            Binary = null;
        }

        /// <summary>
        /// Add a file from disc
        /// </summary>
        /// <param name="fileName">The svg file to read</param>
        /// <param name="name">The name of the file in the bundle, null for the file name without the folder</param>
        public void AddFile(String fileName, String name = null) => Add(name ?? Path.GetFileName(fileName), File.ReadAllText(fileName));

        /// <summary>
        /// The binary data of the bundle without the Brotli compression (the format that the JavaScript decoder reads after the browser decompressed it)
        /// </summary>
        /// <returns>The binary data</returns>
        /// <exception cref="FormatException">The svg text of a file isn't well formed</exception>
        public Byte[] GetBinary()
        {
            var b = Binary;
            if (b != null)
                return b;
            b = Encode();
            Binary = b;
            return b;
        }

        /// <summary>
        /// The packed bundle: the Brotli compressed binary data (the content of a .svgBin file, serve it with "Content-Encoding: br")
        /// </summary>
        /// <returns>The packed data</returns>
        /// <exception cref="FormatException">The svg text of a file isn't well formed</exception>
        public Byte[] GetPacked() => SvgPack.Compress(GetBinary());

        Byte[] Encode()
        {
            var p = Params;
            var texts = Texts.ToArray();
            if (p.Minify)
            {
                var mp = new SvgMinifierParams { BitmapValidation = false };
                Parallel.For(0, texts.Length, i =>
                {
                    String t = null;
                    try
                    {
                        t = SvgMinifier.Optimize(texts[i], null, mp);
                    }
                    catch
                    {
                        //  Packed as is
                    }
                    if (t != null)
                        texts[i] = t;
                });
            }
            var settings = new EncoderSettings
            {
                Precision = p.Lossless ? 0 : p.Precision,
                MaxDecimals = p.Lossless ? -1 : p.MaxDecimals,
                Paths = new PathParams
                {
                    SimplifyTol = p.Lossless ? 0 : p.SimplifyTolerance,
                    FlattenTol = p.Lossless ? 0 : p.FlattenTolerance,
                    CtrlShift = p.ControlPointShift,
                },
            };
            if (settings.Precision <= 0)
            {
                settings.Paths.SimplifyTol = 0;
                settings.Paths.FlattenTol = 0;
            }
            var enc = new Encoder(settings);
            var names = FileNames;
            String Fail(int i, Exception ex) => "The svg text of \"" + names[i] + "\" isn't well formed: " + ex.Message;
            if (settings.Paths.SimplifyTol > 0)
            {
                for (int i = 0; i < texts.Length; ++i)
                {
                    try
                    {
                        enc.Collect(texts[i]);
                    }
                    catch (FormatException ex)
                    {
                        throw new FormatException(Fail(i, ex), ex);
                    }
                }
            }
            for (int i = 0; i < texts.Length; ++i)
            {
                try
                {
                    enc.AddFile(names[i], texts[i]);
                }
                catch (FormatException ex)
                {
                    throw new FormatException(Fail(i, ex), ex);
                }
            }
            return BlobFormat.Write(enc);
        }
    }
}
