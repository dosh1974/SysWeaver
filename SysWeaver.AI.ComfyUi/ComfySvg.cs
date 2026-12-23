using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SysWeaver.AI
{
    /// <summary>
    /// Checks and cleans the svg files that a workflow made
    /// </summary>
    static class ComfySvg
    {
        static readonly XmlReaderSettings ReadSettings = new()
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
        };

        /// <summary>
        /// A css url() that isn't a #id of the document or a data: url
        /// </summary>
        static readonly Regex ExternalUrl = new(@"url\(\s*['""]?(?!\s*['""#]|\s*data:)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// True if some data is an svg image: a text where the first element is "svg" (after an optional byte order mark, xml declaration, doctype and comments)
        /// </summary>
        /// <param name="data">The data (or the start of it)</param>
        /// <returns>True for an svg image</returns>
        public static bool IsSvg(ReadOnlySpan<byte> data)
        {
            if (data.StartsWith((ReadOnlySpan<byte>)[0xef, 0xbb, 0xbf]))
                data = data.Slice(3);
            for (; ; )
            {
                data = data.TrimStart(" \t\r\n"u8);
                ReadOnlySpan<byte> end;
                if (data.StartsWith("<!--"u8))
                    end = "-->"u8;
                else if (data.StartsWith("<?"u8))
                    end = "?>"u8;
                else if (data.StartsWith("<!"u8))
                    end = ">"u8;
                else
                    return data.StartsWith("<svg"u8) && (data.Length > 4) && (" \t\r\n>/"u8.IndexOf(data[4]) >= 0);
                var i = data.IndexOf(end);
                if (i < 0)
                    return false;
                data = data.Slice(i + end.Length);
            }
        }

        /// <summary>
        /// Check that an svg file is valid and remove what doesn't belong to the picture: the metadata (ComfyUI embeds the complete workflow in it),
        /// scripts, foreign objects, event attributes and links to other files (the markup is written by a model that read a picture of unknown origin,
        /// and the file is shown in browsers).
        /// </summary>
        /// <param name="data">The svg file (utf8)</param>
        /// <returns>The cleaned svg file (utf8, no byte order mark)</returns>
        /// <exception cref="Exception">The file isn't well formed or has no content</exception>
        public static byte[] Clean(byte[] data)
        {
            XElement root;
            try
            {
                using var reader = XmlReader.Create(new MemoryStream(data, false), ReadSettings);
                root = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
            }
            catch (XmlException ex)
            {
                throw new Exception("The model wrote an invalid svg (" + ex.Message + "). Try another Temperature or Seed, or a simpler picture!", ex);
            }
            if (root.Name.LocalName != "svg")
                throw new Exception("The model didn't write an svg (the root element is <" + root.Name.LocalName + ">)!");
            foreach (var x in root.Descendants().Where(x => x.Name.LocalName is "metadata" or "script" or "foreignObject").ToList())
            {
                //  The indentation before the element goes with it
                if ((x.PreviousNode is XText t) && String.IsNullOrWhiteSpace(t.Value))
                    t.Remove();
                x.Remove();
            }
            foreach (var x in root.DescendantsAndSelf().ToList())
            {
                foreach (var a in x.Attributes().Where(IsUnsafe).ToList())
                    a.Remove();
                if ((x.Name.LocalName == "style") && (ExternalUrl.IsMatch(x.Value) || x.Value.Contains("@import", StringComparison.OrdinalIgnoreCase)))
                    x.Remove();
            }
            if (!root.Elements().Any())
                throw new Exception("The model wrote an empty svg. Try another Temperature or Seed!");
            return new UTF8Encoding(false).GetBytes(root.ToString(SaveOptions.DisableFormatting));
        }

        static bool IsUnsafe(XAttribute a)
        {
            if (a.IsNamespaceDeclaration)
                return false;
            var n = a.Name.LocalName;
            if ((n.Length > 2) && n.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                return true;
            var v = a.Value.Trim();
            if ((n == "href") || (n == "src"))
                return !v.StartsWith('#') && !v.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);
            return ExternalUrl.IsMatch(v);
        }
    }
}
