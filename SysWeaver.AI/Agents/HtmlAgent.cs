using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The template of an html agent (<see cref="HtmlAgent"/>): what the app adds to the agent (its instructions, tools, set up and the agents it
    /// can create). Register it with <c>AddAgentTemplate&lt;HtmlAgent&gt;(new HtmlAgentTemplate { ... })</c> on an AI service or a chat.
    /// </summary>
    public class HtmlAgentTemplate : TextAgentTemplate
    {
        /// <summary>
        /// The template id used when <see cref="AiAgentTemplate.Id"/> isn't set
        /// </summary>
        public new const String DefaultId = "html";

        /// <summary>
        /// The description used when <see cref="AiAgentTemplate.Description"/> isn't set
        /// </summary>
        public new const String DefaultDescription = "Writes html pages (documents, reports, landing pages, mails, widgets, prototypes) with their styles, scripts and svg images, checks them in a browser, looks at them and answers with the page urls. Query it with what the page shows and does, the style and the size it's viewed at (and the urls of pages to change).";

        /// <summary>
        /// Create a template with the default id and description, that can create an svg agent (<see cref="SvgAgent"/>, its images) and a text
        /// agent (<see cref="TextAgent"/>, its style sheets and scripts); set <see cref="AiAgentTemplate.SubAgents"/> to others (ex: with the
        /// app's templates of them), or to null for none
        /// </summary>
        public HtmlAgentTemplate()
        {
            Id = DefaultId;
            Description = DefaultDescription;
            SubAgents =
            [
                AiSubAgent.Of<SvgAgent>(new SvgAgentTemplate()),
                AiSubAgent.Of<TextAgent>(new TextAgentTemplate
                {
                    Description = "Writes style sheets (.css) and scripts (.js) of an html page, and any other text document. Query it with what to write, the file names and the urls of documents to change (the page's url when the classes and ids matter); it answers with the document urls.",
                }),
            ];
        }
    }

    /// <summary>
    /// An agent that writes html pages (a <see cref="TextAgent"/>): it builds them as documents of the file store (every change is checked by the
    /// validators of the service manager, ex: a browser service loads the page and reports its script errors), renders them (HtmlRender, HtmlLookAt
    /// with the html to png <see cref="IFormatConverter"/> of the service manager, in place of ConvertDocument), looks at the result with its own
    /// model and saves pages as files that have the files of the store they link to (HtmlSave). It can create the agents of its template
    /// (<see cref="AiAgentTemplate.SubAgents"/>: svg images, style sheets and scripts).
    /// </summary>
    public sealed class HtmlAgent : TextAgent
    {
        bool Draws;

        /// <inheritdoc />
        protected override TextAgentTemplate DefaultTemplate() => new HtmlAgentTemplate();

        /// <inheritdoc />
        protected override bool InitAgent(TextAgentTemplate template, AiAgentOptions options)
        {
            var session = Session;
            //  (it draws with its own tools)
            session.RemoveTool(AiServiceBase.ConvertDocumentToolName);
            var tools = HtmlAgentTools.Instance;
            session.AddTool(tools, HtmlAgentTools.Method_Save, "HtmlSave");
            Draws = HtmlAgentTools.CanRender(Service);
            if (Draws)
            {
                session.AddTool(tools, HtmlAgentTools.Method_Render, "HtmlRender");
                session.AddTool(tools, HtmlAgentTools.Method_LookAt, "HtmlLookAt");
            }
            return true;
        }

        /// <inheritdoc />
        protected override String BuildPrompt(TextAgentTemplate template)
        {
            var subs = template.SubAgents?.Count > 0;
            return String.Concat(
                "You write html pages.\n\n",
                "## How to write them\n\n",
                "- `<!DOCTYPE html>`, `<html lang>`, `<meta charset=\"utf-8\">`, a viewport meta tag and a `<title>`; semantic elements (header, nav, ",
                "main, section, article, footer, button, label) and alt texts.\n",
                "- Responsive: flex and grid layouts, relative sizes, no fixed widths that don't fit a phone; css custom properties for the colors and ",
                "sizes that repeat.\n",
                "- Styles and scripts in the page (`<style>`, `<script>`) when they are small; larger ones as .css and .js documents that the page links ",
                "by their urls. Plain javascript, no frameworks or files of other sites unless asked.\n",
                "- Readable code: an element, rule or statement a line, indented, never minified (edits, problems and changes go by line).\n",
                "- Images: svg images by their urls (`<img src=\"url\">`) or inline `<svg>`, other images by the urls you are given.\n\n",
                "## Tools\n\n",
                DocumentToolsPrompt,
                "- Every change of a page is checked by loading it in a browser (when the app has one): script errors are errors, files that can't be ",
                "loaded are warnings. The check has no site or session: api calls fail there (a warning says so), that isn't an error of the page.\n",
                Draws ? RenderPrompt : "",
                "- `HtmlSave(url, name)`: a page as an .html file that has the files of the store that it links to (styles, scripts, images): it opens ",
                "anywhere. Only when asked for a file.\n",
                subs ? "- You can create agents (`ListAgentTemplates`, `CreateAgent`, `QueryAgent`): an svg agent for images and icons, a text agent " +
                    "for large style sheets and scripts. Give each query everything it needs (sizes, colors, the classes and ids it must use) and use " +
                    "the urls they answer (`Wait` gives the answer in the same call).\n" : "",
                "\n",
                AnswerPrompt);
        }

        const String RenderPrompt =
            "- `HtmlRender(url, width, height)`: the page in a browser window of that size as a png file (its url); `zoom` for more pixels per css " +
            "pixel, `scrollX` / `scrollY` for another part of the page, `fullPage` for its whole height, `delay` (ms) for scripts and animations.\n" +
            "- `HtmlLookAt(url, width, height, question)` (the same options): has your own model look at the picture and answer the question (\"Is " +
            "the text readable on the hero image? What looks broken?\"). Look at every new page once (and at the width of a phone, 390, when it " +
            "matters) before you deliver it, and fix what it finds.\n";
    }

    /// <summary>
    /// The tools of the html agents (one instance: the AI service keeps a tool by its name), each call finds its agent by the chat of its tool context
    /// </summary>
    public sealed class HtmlAgentTools
    {
        HtmlAgentTools()
        {
        }

        /// <summary>
        /// The instance the tools are called on
        /// </summary>
        public static readonly HtmlAgentTools Instance = new();

        internal static readonly MethodInfo Method_Save = typeof(HtmlAgentTools).GetMethod(nameof(Save), BindingFlags.Public | BindingFlags.Instance);
        internal static readonly MethodInfo Method_Render = typeof(HtmlAgentTools).GetMethod(nameof(Render), BindingFlags.Public | BindingFlags.Instance);
        internal static readonly MethodInfo Method_LookAt = typeof(HtmlAgentTools).GetMethod(nameof(LookAt), BindingFlags.Public | BindingFlags.Instance);

        /// <summary>
        /// True if the service manager of an AI service can render html (an html to png <see cref="IFormatConverter"/>, ex: a browser service)
        /// </summary>
        internal static bool CanRender(AiServiceBase service)
            => service?.OwnerManager?.GetFormatConverter("html", "png") != null;

        /// <summary>
        /// The time rendering a page may take
        /// </summary>
        static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(90);

        /// <summary>
        /// Save a page as an html file that has the files of the file store that it links to (styles, scripts, images as data urls), so it opens
        /// anywhere
        /// </summary>
        /// <param name="args">The url of the page and the file name</param>
        /// <param name="request">The request</param>
        /// <returns>The saved file</returns>
        public async Task<HtmlSaveResult> Save(HtmlSaveArgs args, HttpServerRequest request)
        {
            var a = TextAgent.Of<HtmlAgent>(request);
            ArgumentNullException.ThrowIfNull(args);
            var (text, name, store) = await Read(a, args.Url, request).ConfigureAwait(false);
            var (html, n) = await AiFileInliner.Inline(store, text).ConfigureAwait(false);
            var data = Encoding.UTF8.GetBytes(html);
            var url = await a.Service.StoreAgentFile(request, FileName(String.IsNullOrWhiteSpace(args.Name) ? name : args.Name), "text/html", data).ConfigureAwait(false);
            return new HtmlSaveResult { Url = url, Bytes = data.Length, Included = n };
        }

        /// <summary>
        /// Render a page in a browser window to a png file
        /// </summary>
        /// <param name="args">The url of the page, the window size, zoom, scroll position, whole page and delay</param>
        /// <param name="request">The request</param>
        /// <returns>The url of the png file</returns>
        public async Task<String> Render(HtmlRenderArgs args, HttpServerRequest request)
        {
            var a = TextAgent.Of<HtmlAgent>(request);
            var (png, w, h) = await Draw(a, args, request).ConfigureAwait(false);
            return await a.Service.StoreAgentFile(request, "page_" + w + "x" + h + ".png", "image/png", png).ConfigureAwait(false);
        }

        /// <summary>
        /// Render a page and have the agent's own model look at the picture and answer a question about it
        /// </summary>
        /// <param name="args">The url of the page, how to render it and the question</param>
        /// <param name="request">The request</param>
        /// <returns>The model's answer</returns>
        [AiTool("👀")]
        public async Task<String> LookAt(HtmlLookAtArgs args, HttpServerRequest request)
        {
            var a = TextAgent.Of<HtmlAgent>(request);
            var (png, w, h) = await Draw(a, args, request).ConfigureAwait(false);
            var what = String.Format(CultureInfo.InvariantCulture, "an html page in a browser window of {0} × {1} css pixels{2}{3}", w, h,
                args.FullPage ? " (the whole page)" : (args.ScrollX != 0) || (args.ScrollY != 0) ? String.Format(CultureInfo.InvariantCulture, " scrolled to {0}, {1}", args.ScrollX, args.ScrollY) : "",
                args.Zoom > 0 && args.Zoom != 1 ? String.Format(CultureInfo.InvariantCulture, ", zoom {0}", args.Zoom) : "");
            return await AgentLook.Ask(a.Service, a.Session.Model, png, "image/png", what, args.Question, request).ConfigureAwait(false);
        }

        static async Task<(Byte[] Png, int Width, int Height)> Draw(HtmlAgent a, HtmlRenderArgs args, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            var sm = a.Service.OwnerManager ?? throw new InvalidOperationException("This app can't render html");
            var (text, _, store) = await Read(a, args.Url, request).ConfigureAwait(false);
            //  (the browser can't read the file store: its files are put into the page)
            var (html, _) = await AiFileInliner.Inline(store, text).ConfigureAwait(false);
            var w = Math.Clamp(args.Width <= 0 ? 1280 : args.Width, 200, 3840);
            var h = Math.Clamp(args.Height <= 0 ? 800 : args.Height, 200, 4096);
            var zoom = args.Zoom > 0 ? Math.Clamp(args.Zoom, 0.25, 3) : 1;
            var options = JsonSerializer.Serialize(new
            {
                Width = w,
                Height = h,
                Zoom = zoom,
                args.ScrollX,
                args.ScrollY,
                args.FullPage,
                MaxHeight = 8192,
                Delay = Math.Clamp(args.Delay, 0, 10000),
            });
            var png = await sm.Convert(Encoding.UTF8.GetBytes(html), "html", "png", options, RenderTimeout).ConfigureAwait(false)
                ?? throw new InvalidOperationException("This app can't render html");
            return (png.ToArray(), w, h);
        }

        /// <summary>
        /// The text of a page (a document of the file store, or a file), its file name and the file store
        /// </summary>
        static async Task<(String Text, String Name, AiFileStore Store)> Read(HtmlAgent a, String url, HttpServerRequest request, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(url))] String argument = null)
        {
            if (String.IsNullOrWhiteSpace(url))
                throw AiTool.MissingArgument(argument);
            url = url.Trim().Trim('"');
            var store = a.Session.GetFileStore(request?.Session);
            if ((store != null) && store.TryGetText(url, out var doc, out _))
                return (doc, Path.GetFileName(store.GetUrl(url) ?? url), store);
            var f = await AiImageTools.LoadImage(url, request).ConfigureAwait(false);
            if ((f?.Data == null) || (f.Data.Length > MaxBytes))
                throw new ArgumentException(f?.Data == null ? "The page can't be read" : "The page is too large");
            return (Encoding.UTF8.GetString(f.Data).TrimStart('\uFEFF'), f.Name, store);
        }

        /// <summary>
        /// The largest page file that is read
        /// </summary>
        const int MaxBytes = 8 << 20;

        static String FileName(String name)
        {
            var sb = new StringBuilder();
            foreach (var ch in Path.GetFileName(name ?? "") ?? "")
                sb.Append(Char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
            var n = sb.ToString().Trim('.', '_');
            if (n.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                n = n[..^5];
            else if (n.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                n = n[..^4];
            return (n.Length == 0 ? "page" : n) + ".html";
        }
    }

    /// <summary>
    /// A page to save as a file (HtmlSave)
    /// </summary>
    public sealed class HtmlSaveArgs
    {
        /// <summary>The url of the html document (or of an html file)</summary>
        public String Url;

        /// <summary>The file name, ex: "Report.html", null for the document's name</summary>
        [AiOptional]
        public String Name;
    }

    /// <summary>
    /// A saved page (HtmlSave)
    /// </summary>
    public sealed class HtmlSaveResult
    {
        /// <summary>The url of the file</summary>
        public String Url;

        /// <summary>The bytes of the file</summary>
        public int Bytes;

        /// <summary>The number of linked files of the store that it has</summary>
        public int Included;
    }

    /// <summary>
    /// A page to render (HtmlRender)
    /// </summary>
    public class HtmlRenderArgs
    {
        /// <summary>The url of the html document (or of an html file)</summary>
        public String Url;

        /// <summary>The width of the browser window in css pixels [200, 3840], 0 for 1280</summary>
        [AiOptional]
        public int Width;

        /// <summary>The height of the browser window in css pixels [200, 4096], 0 for 800</summary>
        [AiOptional]
        public int Height;

        /// <summary>The zoom: pixels per css pixel [0.25, 3], 0 for 1 (2 renders like a high dpi screen)</summary>
        [AiOptional]
        public double Zoom;

        /// <summary>The horizontal scroll position in css pixels</summary>
        [AiOptional]
        public int ScrollX;

        /// <summary>The vertical scroll position in css pixels</summary>
        [AiOptional]
        public int ScrollY;

        /// <summary>True for the whole page (the height grows to the page's height, the scroll position is ignored)</summary>
        [AiOptional]
        public bool FullPage;

        /// <summary>The time in ms to wait after the page has loaded (scripts, animations) [0, 10000]</summary>
        [AiOptional]
        public int Delay;
    }

    /// <summary>
    /// A page to look at (HtmlLookAt)
    /// </summary>
    public sealed class HtmlLookAtArgs : HtmlRenderArgs
    {
        /// <summary>The question about the picture, ex: "Is the text readable on the hero image? What looks broken?"</summary>
        public String Question;
    }
}
