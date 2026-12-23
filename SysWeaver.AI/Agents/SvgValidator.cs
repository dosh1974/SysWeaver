using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace SysWeaver.AI
{
    /// <summary>
    /// Checks what is special to svg images (the <see cref="XmlTextFormat"/> reports xml that isn't well formed): the root must be an svg element
    /// (an error); a missing xmlns, viewBox or size, scripts, foreign objects and links to other files are warnings (the image may not show, or not
    /// the same everywhere). Registered by the <see cref="AiFileStoreService"/>.
    /// </summary>
    public sealed class SvgValidator : IValidator
    {
        SvgValidator()
        {
        }

        /// <summary>
        /// The instance
        /// </summary>
        public static readonly SvgValidator Instance = new();

        /// <inheritdoc />
        public String Name => "Svg";

        /// <inheritdoc />
        public IReadOnlyList<String> Extensions { get; } = ["svg"];

        const String SvgNs = "http://www.w3.org/2000/svg";

        static readonly XmlReaderSettings ReadSettings = new()
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
        };

        /// <summary>
        /// A css url() that isn't a #id of the document or a data: url
        /// </summary>
        static readonly Regex ExternalUrl = new(@"url\(\s*['""]?(?!\s*['""#]|\s*data:)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <inheritdoc />
        public ValueTask<IReadOnlyList<ValidationProblem>> Validate(String text, String extension, CancellationToken cancel)
        {
            XElement root;
            try
            {
                using var reader = XmlReader.Create(new StringReader(text), ReadSettings);
                root = XDocument.Load(reader, LoadOptions.SetLineInfo).Root;
            }
            catch (XmlException)
            {
                //  (reported by the xml validator)
                return ValueTask.FromResult<IReadOnlyList<ValidationProblem>>([]);
            }
            var res = new List<ValidationProblem>();
            if ((root == null) || (root.Name.LocalName != "svg"))
            {
                res.Add(ValidationProblem.Error(Name, "The root element must be <svg>", LineOf(root), ColumnOf(root)));
                return ValueTask.FromResult<IReadOnlyList<ValidationProblem>>(res);
            }
            if (root.Name.NamespaceName != SvgNs)
                res.Add(ValidationProblem.Warning(Name, "The <svg> root has no xmlns=\"" + SvgNs + "\": the file doesn't show as an image", LineOf(root), ColumnOf(root)));
            if ((root.Attribute("viewBox") == null) && ((root.Attribute("width") == null) || (root.Attribute("height") == null)))
                res.Add(ValidationProblem.Warning(Name, "The <svg> root has no viewBox (and no width and height): it may be drawn at the wrong size", LineOf(root), ColumnOf(root)));
            int count = 0;
            foreach (var x in root.DescendantsAndSelf())
            {
                if (((++count) & 1023) == 0)
                    cancel.ThrowIfCancellationRequested();
                var n = x.Name.LocalName;
                if ((n == "script") || (n == "foreignObject"))
                    res.Add(ValidationProblem.Warning(Name, "<" + n + "> doesn't work when the svg is shown as an image", LineOf(x), ColumnOf(x)));
                foreach (var a in x.Attributes())
                {
                    var an = a.Name.LocalName;
                    if (an.StartsWith("on", StringComparison.OrdinalIgnoreCase) && (an.Length > 2))
                    {
                        res.Add(ValidationProblem.Warning(Name, "The event attribute " + an + " doesn't work when the svg is shown as an image", LineOf(x), ColumnOf(x)));
                        continue;
                    }
                    var v = a.Value.Trim();
                    if ((an == "href") || (an == "src"))
                    {
                        if (!v.StartsWith('#') && !v.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                            res.Add(ValidationProblem.Warning(Name, "A link to another file (" + an + "=\"" + Short(v) + "\") isn't loaded when the svg is shown as an image", LineOf(x), ColumnOf(x)));
                        continue;
                    }
                    if (ExternalUrl.IsMatch(v))
                        res.Add(ValidationProblem.Warning(Name, "A url() of another file (" + an + ") isn't loaded when the svg is shown as an image", LineOf(x), ColumnOf(x)));
                }
                if ((n == "style") && (ExternalUrl.IsMatch(x.Value) || x.Value.Contains("@import", StringComparison.OrdinalIgnoreCase)))
                    res.Add(ValidationProblem.Warning(Name, "The style sheet loads other files (url() or @import), they aren't loaded when the svg is shown as an image", LineOf(x), ColumnOf(x)));
                if (res.Count >= 50)
                    break;
            }
            return ValueTask.FromResult<IReadOnlyList<ValidationProblem>>(res);
        }

        static String Short(String s) => s.Length <= 60 ? s : s.Substring(0, 57) + "...";

        static int LineOf(XObject x) => x is IXmlLineInfo l && l.HasLineInfo() ? l.LineNumber : 0;

        static int ColumnOf(XObject x) => x is IXmlLineInfo l && l.HasLineInfo() ? l.LinePosition : 0;
    }
}
