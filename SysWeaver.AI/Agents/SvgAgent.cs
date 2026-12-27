using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The template of an svg agent (<see cref="SvgAgent"/>): what the app adds to the agent (a minifier, a rasterizer, its own instructions and tools).
    /// Register it with <c>AddAgentTemplate&lt;SvgAgent&gt;(new SvgAgentTemplate { ... })</c> on an AI service or a chat.
    /// </summary>
    public class SvgAgentTemplate : TextAgentTemplate
    {
        /// <summary>
        /// The template id used when <see cref="AiAgentTemplate.Id"/> isn't set
        /// </summary>
        public new const String DefaultId = "svg";

        /// <summary>
        /// The description used when <see cref="AiAgentTemplate.Description"/> isn't set
        /// </summary>
        public new const String DefaultDescription = "Writes svg images (icons, symbols, badges, frames, backgrounds, ornaments, simple illustrations), checks them and saves them as .svg files. Query it with what to draw, the size in pixels and the style (and the urls of svg files to change, or of a picture to redraw as an svg if the app has a model for it); it answers with the file urls.";

        /// <summary>
        /// Create a template with the default id and description (it edits documents: the svg images are built with the document tools)
        /// </summary>
        public SvgAgentTemplate()
        {
            Id = DefaultId;
            Description = DefaultDescription;
        }

        /// <summary>
        /// Makes an svg text smaller (the same image), applied to every saved file; null to save the text as written.
        /// An exception keeps the text as written (the message is reported to the agent).
        /// </summary>
        public Func<String, String> Minify;

        /// <summary>
        /// The largest svg text the agent may save, in characters
        /// </summary>
        public int MaxSvgChars = 1 << 20;
    }

    /// <summary>
    /// An agent that writes svg images (a <see cref="TextAgent"/>): it builds them as documents of the file store (CreateDocument, UpdateDocument:
    /// each change is checked by the rules of its images), renders them (SvgRender, SvgLookAt with the svg to png <see cref="IFormatConverter"/> of
    /// the service manager, ex: a SvgFormatConverter in the service manifest; in place of ConvertDocument), whole or a region zoomed in, looks at the
    /// result with its own model and saves the finished images as .svg files (minified when the app can). With an <see cref="IAiImageToSvgService"/>
    /// in the service manager it can also start from a picture (SvgFromImage). Not tied to an app: the template adds the
    /// app's minifier, instructions and tools.
    /// </summary>
    public sealed class SvgAgent : TextAgent
    {
        /// <summary>
        /// The template of the agent
        /// </summary>
        public SvgAgentTemplate SvgTemplate => (SvgAgentTemplate)TextTemplate;

        bool Draws;
        bool FromImages;

        /// <inheritdoc />
        protected override TextAgentTemplate DefaultTemplate() => new SvgAgentTemplate();

        /// <inheritdoc />
        protected override bool InitAgent(TextAgentTemplate template, AiAgentOptions options)
        {
            var session = Session;
            //  (every svg document the agent makes is checked with the rules of the agent's images)
            var max = SvgTemplate.MaxSvgChars;
            session.AddDocumentType("*.svg", new AiDocumentType
            {
                Validator = new FuncValidator("Svg image", text => SvgAgentTools.Problems(text, max), "svg"),
            });
            //  (it draws with its own tools)
            session.RemoveTool(AiServiceBase.ConvertDocumentToolName);
            var tools = SvgAgentTools.Instance;
            session.AddTool(tools, SvgAgentTools.Method_Save, "SvgSave");
            Draws = SvgAgentTools.Converter(Service) != null;
            if (Draws)
            {
                session.AddTool(tools, SvgAgentTools.Method_Render, "SvgRender");
                session.AddTool(tools, SvgAgentTools.Method_LookAt, "SvgLookAt");
            }
            FromImages = SvgAgentTools.ImageToSvg(Service) != null;
            if (FromImages)
                session.AddTool(tools, SvgAgentTools.Method_FromImage, "SvgFromImage");
            return true;
        }

        /// <inheritdoc />
        protected override String BuildPrompt(TextAgentTemplate template)
            => PromptText.Value.Replace("{{Render}}", String.Concat(FromImages ? FromImagePrompt : "", Draws ? RenderPrompt : ""), StringComparison.Ordinal);

        /// <summary>
        /// The agent's prompt: Prompts/SvgAgent.md
        /// </summary>
        static readonly Lazy<String> PromptText = new(() =>
        {
            using var s = typeof(SvgAgent).Assembly.GetManifestResourceStream("SysWeaver.AI.Prompts.SvgAgent.md") ?? throw new InvalidOperationException("The prompt of the svg agent is missing");
            using var r = new StreamReader(s, Encoding.UTF8);
            return r.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
        });

        /// <summary>
        /// The tool that needs an image to svg service
        /// </summary>
        const String FromImagePrompt =
            "- `SvgFromImage(image, name, temperature, seed)`: a model redraws a picture (the url of a png, jpg or webp) as a new svg document (its url). Use it " +
            "when the query gives a picture to turn into an svg, to trace or to start from, not for something you can draw from a description. " +
            "`temperature` 0 to 0.3 for logos, icons, diagrams, charts and text, 0.5 to 0.8 for photos and painted or rendered art. It takes seconds for a flat " +
            "picture, 5 minutes or more for a detailed one: call it once, and again (a temperature above 0, a new seed) only when the result is wrong. " +
            "Parts can be missing or wrong and transparent parts come out white: check it, then fix it with `UpdateDocument` (remove the background " +
            "shape when it should be transparent, set the width and height asked for and keep the viewBox) and save it with `SvgSave`. " +
            "Keep its style: the rules below are for images you draw yourself.\n";

        /// <summary>
        /// The tools that need a converter from svg to png
        /// </summary>
        const String RenderPrompt =
            "- `SvgRender(url, width, height)`: draws a document or svg file to a png file (its url). With a region (x, y, regionWidth, " +
            "regionHeight in the svg's own units, its viewBox) only that part is drawn, zoomed in to the size: check a detail, an edge or a join.\n" +
            "- `SvgLookAt(url, width, height, question)` (a region too): draws it and has your own model look at the picture and answer the " +
            "question (\"Does the gem read as a ruby at 64 pixels? What looks wrong?\"). Look at every new image once before you deliver it, and " +
            "fix what it finds; a second look only after a big change.\n";
    }

    /// <summary>
    /// The tools of the svg agents (one instance: the AI service keeps a tool by its name), each call finds its agent by the chat of its tool context
    /// </summary>
    public sealed class SvgAgentTools
    {
        SvgAgentTools()
        {
        }

        /// <summary>
        /// The instance the tools are called on
        /// </summary>
        public static readonly SvgAgentTools Instance = new();

        internal static readonly MethodInfo Method_Save = typeof(SvgAgentTools).GetMethod(nameof(Save), BindingFlags.Public | BindingFlags.Instance);
        internal static readonly MethodInfo Method_Render = typeof(SvgAgentTools).GetMethod(nameof(Render), BindingFlags.Public | BindingFlags.Instance);
        internal static readonly MethodInfo Method_LookAt = typeof(SvgAgentTools).GetMethod(nameof(LookAt), BindingFlags.Public | BindingFlags.Instance);
        internal static readonly MethodInfo Method_FromImage = typeof(SvgAgentTools).GetMethod(nameof(FromImage), BindingFlags.Public | BindingFlags.Instance);

        static SvgAgent Of(HttpServerRequest request, out AiToolContext tc)
        {
            tc = request?.Properties != null && request.Properties.TryGetValue(AiServiceBase.RequestAiToolContext, out var c) ? c as AiToolContext : null;
            return TextAgent.Of<SvgAgent>(request);
        }

        /// <summary>
        /// Save a finished svg image (a document, or an svg file) as a file. Checks that it's well formed xml with an svg root, finds its size
        /// (width and height, else the viewBox), makes it smaller when the app can, and draws it to check it when the app can render svg.
        /// </summary>
        /// <param name="args">The url of the image and the file name</param>
        /// <param name="request">The request</param>
        /// <returns>The saved file: url, size and bytes, and any problems found</returns>
        public async Task<SvgSaveResult> Save(SvgSaveArgs args, HttpServerRequest request)
        {
            var c = Of(request, out _);
            ArgumentNullException.ThrowIfNull(args);
            var (text, docName) = await ReadText(args.Url, c, request).ConfigureAwait(false);
            text = text.Trim();
            if (text.Length > c.SvgTemplate.MaxSvgChars)
                throw new ArgumentException("The svg is " + text.Length + " characters, at most " + c.SvgTemplate.MaxSvgChars + " are allowed");
            var (w, h) = Check(text);
            var res = new SvgSaveResult { Width = w, Height = h, WrittenBytes = Encoding.UTF8.GetByteCount(text) };
            var problems = new List<String>();
            if (c.SvgTemplate.Minify != null)
            {
                try
                {
                    var m = c.SvgTemplate.Minify(text);
                    if (!String.IsNullOrEmpty(m) && m.Length < text.Length)
                        text = m;
                }
                catch (Exception ex)
                {
                    problems.Add("Not minified: " + ex.Message);
                }
            }
            var converter = Converter(c.Service);
            if (converter != null && w > 0 && h > 0)
            {
                try
                {
                    var (rw, rh) = Fit(w, h, 512);
                    await Rasterize(converter, text, rw, rh).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    problems.Add("Can't be drawn: " + ex.Message);
                }
            }
            res.Bytes = Encoding.UTF8.GetByteCount(text);
            res.Url = await c.Service.StoreAgentFile(request, FileName(String.IsNullOrWhiteSpace(args.Name) ? docName : args.Name), "image/svg+xml", Encoding.UTF8.GetBytes(text)).ConfigureAwait(false);
            res.Problems = problems.Count > 0 ? problems.ToArray() : null;
            return res;
        }

        /// <summary>
        /// Redraw a picture (png, jpg or webp) as an svg with a model, as a new svg document to check, change and save. Takes seconds for a flat
        /// picture, 5 minutes or more for a detailed one (where parts can be missing).
        /// </summary>
        /// <param name="args">The url of the picture, the name of the document and the settings</param>
        /// <param name="request">The request</param>
        /// <returns>The url, lines and problems of the svg document</returns>
        [AiTool("✒️")]
        public async Task<AiDocumentResult> FromImage(SvgFromImageArgs args, HttpServerRequest request)
        {
            var c = Of(request, out _);
            ArgumentNullException.ThrowIfNull(args);
            var service = ImageToSvg(c.Service) ?? throw new InvalidOperationException("This app can't redraw images as svg");
            if (String.IsNullOrWhiteSpace(args.Image))
                throw AiTool.MissingArgument(nameof(args.Image));
            var f = await AiImageTools.LoadImage(args.Image.Trim().Trim('"'), request).ConfigureAwait(false);
            if (AiImageTools.GetImageMime(f?.Data) == null)
                throw new ArgumentException("The file isn't a png, jpg or webp image");
            var svg = await service.ImageToSvg(new ImageToSvgPrompt
            {
                SourceImage = f,
                Temperature = args.Temperature,
                Seed = args.Seed,
                ServerIndex = args.ServerIndex,
            }).ConfigureAwait(false);
            var name = String.IsNullOrWhiteSpace(args.Name) ? Path.GetFileNameWithoutExtension((f.Name ?? "").Split('?', '#')[0]) : args.Name;
            return await c.Service.AddToolDocument(request, FileName(name), Encoding.UTF8.GetString(svg.Data).TrimStart('\uFEFF')).ConfigureAwait(false);
        }

        /// <summary>
        /// Draw an svg image (or a region of it) to a png file
        /// </summary>
        /// <param name="args">The url of the svg, the size to draw it at and the region</param>
        /// <param name="request">The request</param>
        /// <returns>The url of the png file</returns>
        public async Task<String> Render(SvgRenderArgs args, HttpServerRequest request)
        {
            var c = Of(request, out _);
            var (png, w, h, zoom) = await Draw(args, c, request).ConfigureAwait(false);
            return await c.Service.StoreAgentFile(request, "svg_" + w + "x" + h + (zoom ? "_zoom" : "") + ".png", "image/png", png).ConfigureAwait(false);
        }

        /// <summary>
        /// Draw an svg image and have the agent's own model look at the picture and answer a question about it
        /// </summary>
        /// <param name="args">The url of the svg, the size to draw it at, the region and the question</param>
        /// <param name="request">The request</param>
        /// <returns>The model's answer</returns>
        [AiTool("👀")]
        public async Task<String> LookAt(SvgLookAtArgs args, HttpServerRequest request)
        {
            var c = Of(request, out _);
            var (png, w, h, zoom) = await Draw(args, c, request).ConfigureAwait(false);
            var what = zoom
                ? String.Format(CultureInfo.InvariantCulture, "a region of an svg image (x {0}, y {1}, {2} × {3} in its own units) drawn at {4} × {5} pixels", args.X, args.Y, args.RegionWidth, args.RegionHeight, w, h)
                : "an svg image drawn at " + w + " × " + h + " pixels";
            return await AgentLook.Ask(c.Service, c.Session.Model, png, "image/png", what, args.Question, request).ConfigureAwait(false);
        }

        static async Task<(Byte[] Png, int Width, int Height, bool Zoom)> Draw(SvgRenderArgs args, SvgAgent c, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            var converter = Converter(c.Service) ?? throw new InvalidOperationException("This app can't draw svg images");
            var (text, _) = await ReadText(args.Url, c, request).ConfigureAwait(false);
            text = text.Trim();
            var (sw, sh) = Check(text);
            var zoom = (args.RegionWidth > 0) && (args.RegionHeight > 0);
            if (zoom)
            {
                text = Region(text, args.X, args.Y, args.RegionWidth, args.RegionHeight);
                (sw, sh) = (args.RegionWidth, args.RegionHeight);
            }
            int w = args.Width, h = args.Height;
            if (w <= 0 && h <= 0)
                (w, h) = sw > 0 && sh > 0 ? Fit(sw, sh, 1024) : (256, 256);
            else if (w <= 0)
                w = sh > 0 ? Math.Max(1, (int)Math.Round(h * sw / sh)) : h;
            else if (h <= 0)
                h = sw > 0 ? Math.Max(1, (int)Math.Round(w * sh / sw)) : w;
            w = Math.Clamp(w, 1, 2048);
            h = Math.Clamp(h, 1, 2048);
            if (zoom)
                text = Sized(text, w, h);
            var png = await Rasterize(converter, text, w, h).ConfigureAwait(false);
            return (png, w, h, zoom);
        }

        /// <summary>
        /// The svg to png converter of the service manager of an AI service, null if there is none
        /// </summary>
        internal static IFormatConverter Converter(AiServiceBase service)
            => service?.OwnerManager?.GetFormatConverter("svg", "png");

        /// <summary>
        /// The image to svg service of the service manager of an AI service, null if there is none (or none with a model)
        /// </summary>
        internal static IAiImageToSvgService ImageToSvg(AiServiceBase service)
            => service?.OwnerManager?.GetAll<IAiImageToSvgService>().FirstOrDefault(x => x.HasImageToSvg);

        /// <summary>
        /// Draw an svg text to a png on a checker (transparency shows) with a format converter, on a thread pool thread with a time limit
        /// </summary>
        static async Task<Byte[]> Rasterize(IFormatConverter converter, String text, int w, int h)
        {
            using var cts = new CancellationTokenSource(RasterizeTimeout);
            var token = cts.Token;
            var options = new ImageConvertOptions { Width = w, Height = h, Checker = true };
            var png = await Task.Run(async () => await converter.Convert(Encoding.UTF8.GetBytes(text), "svg", "png", options, token).ConfigureAwait(false), token).WaitAsync(token).ConfigureAwait(false);
            return png.ToArray();
        }

        /// <summary>
        /// The time drawing an svg may take
        /// </summary>
        static readonly TimeSpan RasterizeTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// An svg text that shows only a region of the image (its viewBox is the region, the aspect ratio is kept)
        /// </summary>
        /// <param name="text">The svg text</param>
        /// <param name="x">The left of the region in the svg's own units</param>
        /// <param name="y">The top of the region in the svg's own units</param>
        /// <param name="w">The width of the region</param>
        /// <param name="h">The height of the region</param>
        /// <returns>The svg text</returns>
        static String Region(String text, double x, double y, double w, double h)
        {
            var d = Load(text);
            var root = d.Root;
            //  (without a viewBox the own units are the pixels of its width and height: the region is in those)
            root.SetAttributeValue("viewBox", String.Join(' ', new[] { x, y, w, h }.Select(v => v.ToString("0.###", CultureInfo.InvariantCulture))));
            root.SetAttributeValue("preserveAspectRatio", "xMidYMid meet");
            return d.ToString(SaveOptions.DisableFormatting);
        }

        /// <summary>
        /// An svg text with its width and height set to a size in pixels
        /// </summary>
        static String Sized(String text, int w, int h)
        {
            var d = Load(text);
            d.Root.SetAttributeValue("width", w.ToString(CultureInfo.InvariantCulture));
            d.Root.SetAttributeValue("height", h.ToString(CultureInfo.InvariantCulture));
            return d.ToString(SaveOptions.DisableFormatting);
        }

        static XDocument Load(String text)
        {
            using var reader = XmlReader.Create(new StringReader(text), ReadSettings);
            return XDocument.Load(reader);
        }

        /// <summary>
        /// The text of an svg document (of the file store) or file, and its file name
        /// </summary>
        static async Task<(String Text, String Name)> ReadText(String url, SvgAgent c, HttpServerRequest request, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(url))] String argument = null)
        {
            if (String.IsNullOrWhiteSpace(url))
                throw AiTool.MissingArgument(argument);
            url = url.Trim().Trim('"');
            var store = c.Session.GetFileStore(request?.Session);
            if ((store != null) && store.TryGetText(url, out var doc, out _))
                return (doc, Path.GetFileName(store.GetUrl(url) ?? url));
            var f = await AiImageTools.LoadImage(url, request).ConfigureAwait(false);
            if (f.Data.Length > c.SvgTemplate.MaxSvgChars * 4L)
                throw new ArgumentException("The file is too large for an svg image");
            return (Encoding.UTF8.GetString(f.Data).TrimStart('\uFEFF'), f.Name);
        }

        /// <summary>
        /// The problems of an svg text by the rules of the agent's images (a document type's check)
        /// </summary>
        internal static IEnumerable<ValidationProblem> Problems(String text, int maxChars)
        {
            if (text.Length > maxChars)
                return [FuncValidator.Error("The svg is " + text.Length + " characters, at most " + maxChars + " are allowed")];
            try
            {
                Check(text.Trim());
                return [];
            }
            catch (ArgumentException ex)
            {
                return [FuncValidator.Error(ex.Message)];
            }
        }

        static (int, int) Fit(double w, double h, int max)
        {
            var s = Math.Min(1.0, max / Math.Max(w, h));
            return (Math.Max(1, (int)Math.Round(w * s)), Math.Max(1, (int)Math.Round(h * s)));
        }

        /// <summary>
        /// A css url() that isn't a #id of the document or a data: url
        /// </summary>
        static readonly System.Text.RegularExpressions.Regex ExternalUrl = new(@"url\(\s*['""]?(?!\s*['""#]|\s*data:)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        static readonly XmlReaderSettings ReadSettings = new()
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
        };

        /// <summary>
        /// Check that a text is an svg image and get its size in pixels (width and height, else the viewBox; 0 if it has neither)
        /// </summary>
        static (double, double) Check(String text)
        {
            XElement root;
            try
            {
                using var reader = XmlReader.Create(new StringReader(text), ReadSettings);
                root = XDocument.Load(reader).Root;
            }
            catch (XmlException ex)
            {
                throw new ArgumentException("The svg isn't well formed xml: " + ex.Message);
            }
            if (root == null || root.Name.LocalName != "svg")
                throw new ArgumentException("The root element must be <svg>");
            if (root.Descendants().Any(x => x.Name.LocalName is "script" or "foreignObject"))
                throw new ArgumentException("No <script> or <foreignObject> elements");
            //  (a renderer reads linked files: only links inside the document and embedded data)
            foreach (var a in root.DescendantsAndSelf().SelectMany(x => x.Attributes()))
            {
                var n = a.Name.LocalName;
                if (n != "href" && n != "src")
                    continue;
                var v = a.Value.Trim();
                if (!v.StartsWith('#') && !v.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("No links to other files (" + n + "=\"" + v + "\"): only #ids of the document and data: urls");
            }
            var texts = root.DescendantsAndSelf().SelectMany(x => x.Attributes()).Select(x => x.Value)
                .Concat(root.DescendantsAndSelf().Where(x => x.Name.LocalName == "style").Select(x => x.Value));
            if (texts.Any(x => ExternalUrl.IsMatch(x) || x.Contains("@import", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("No url() or @import of other files: only url(#id) and data: urls");
            double w = Length((String)root.Attribute("width")), h = Length((String)root.Attribute("height"));
            var vb = ((String)root.Attribute("viewBox"))?.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            double vw = 0, vh = 0;
            if (vb?.Length == 4)
            {
                Double.TryParse(vb[2], NumberStyles.Float, CultureInfo.InvariantCulture, out vw);
                Double.TryParse(vb[3], NumberStyles.Float, CultureInfo.InvariantCulture, out vh);
            }
            if (w <= 0 && h <= 0)
                return (vw, vh);
            if (w <= 0)
                w = vh > 0 ? h * vw / vh : h;
            if (h <= 0)
                h = vw > 0 ? w * vh / vw : w;
            return (w, h);
        }

        /// <summary>
        /// A length of the svg root in pixels (px, pt, pc, in, cm, mm; 0 for a percentage or nothing)
        /// </summary>
        static double Length(String s)
        {
            if (String.IsNullOrWhiteSpace(s))
                return 0;
            s = s.Trim();
            if (s.EndsWith('%'))
                return 0;
            double scale = 1;
            if (s.Length > 2 && Char.IsLetter(s[^1]) && Char.IsLetter(s[^2]))
            {
                scale = s[^2..].ToLowerInvariant() switch
                {
                    "px" => 1,
                    "pt" => 96.0 / 72,
                    "pc" => 16,
                    "in" => 96,
                    "cm" => 96 / 2.54,
                    "mm" => 96 / 25.4,
                    _ => 0,
                };
                s = s[..^2];
            }
            return Double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v * scale : 0;
        }

        static String FileName(String name)
        {
            var sb = new StringBuilder();
            foreach (var ch in Path.GetFileName(name ?? "") ?? "")
                sb.Append(Char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
            var n = sb.ToString().Trim('.', '_');
            if (n.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                n = n[..^4];
            return (n.Length == 0 ? "image" : n) + ".svg";
        }
    }

    /// <summary>
    /// A finished svg image to save (SvgSave)
    /// </summary>
    public sealed class SvgSaveArgs
    {
        /// <summary>The url of the svg document (or of an svg file)</summary>
        public String Url;

        /// <summary>The file name, ex: "RubyGem.svg", null for the document's name</summary>
        [AiOptional]
        public String Name;
    }

    /// <summary>
    /// A saved svg file (SvgSave)
    /// </summary>
    public sealed class SvgSaveResult
    {
        /// <summary>The url of the file</summary>
        public String Url;

        /// <summary>The width of the image in pixels (its width attribute, else its viewBox)</summary>
        public double Width;

        /// <summary>The height of the image in pixels (its height attribute, else its viewBox)</summary>
        public double Height;

        /// <summary>The bytes of the svg as written</summary>
        public int WrittenBytes;

        /// <summary>The bytes of the saved file (minified when the app can)</summary>
        public int Bytes;

        /// <summary>Problems found (the file is saved anyway), null if none</summary>
        public String[] Problems;
    }

    /// <summary>
    /// A picture to redraw as an svg (SvgFromImage)
    /// </summary>
    public sealed class SvgFromImageArgs
    {
        /// <summary>The url of the picture (png, jpg or webp): best sharp, with the subject filling the frame and a long side of 1024 to 2048 pixels</summary>
        public String Image;

        /// <summary>The name of the svg document, ex: "Logo.svg", null for the picture's name</summary>
        [AiOptional]
        public String Name;

        /// <summary>0 to 0.3 for logos, icons, diagrams, charts and text (exact), 0.5 to 0.8 for photos and painted or rendered art; -1 for the model's default</summary>
        [AiOptional]
        public double Temperature = -1;

        /// <summary>The seed, 0 for a random one; only makes a difference with a Temperature above 0</summary>
        [AiOptional]
        public long Seed;

        /// <summary>The server that redraws it (1 is the first), only when a certain one is asked for. 0 (the default), or a server that isn't online: the best one is selected</summary>
        [AiOptional]
        public int ServerIndex;
    }

    /// <summary>
    /// An svg image to draw (SvgRender)
    /// </summary>
    public class SvgRenderArgs
    {
        /// <summary>The url of the svg document (or of an svg file)</summary>
        public String Url;

        /// <summary>The width to draw it at in pixels, 0 for its own (from the height when only that is given)</summary>
        [AiOptional]
        public int Width;

        /// <summary>The height to draw it at in pixels, 0 for its own (from the width when only that is given)</summary>
        [AiOptional]
        public int Height;

        /// <summary>A region to draw zoomed in: its left in the svg's own units (the viewBox)</summary>
        [AiOptional]
        public double X;

        /// <summary>A region to draw zoomed in: its top in the svg's own units</summary>
        [AiOptional]
        public double Y;

        /// <summary>A region to draw zoomed in: its width in the svg's own units, 0 to draw the whole image</summary>
        [AiOptional]
        public double RegionWidth;

        /// <summary>A region to draw zoomed in: its height in the svg's own units, 0 to draw the whole image</summary>
        [AiOptional]
        public double RegionHeight;
    }

    /// <summary>
    /// An svg image to look at (SvgLookAt)
    /// </summary>
    public sealed class SvgLookAtArgs : SvgRenderArgs
    {
        /// <summary>The question about the picture, ex: "Does the gem read as a ruby at this size? What looks wrong?"</summary>
        public String Question;
    }
}
