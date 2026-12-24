using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using SysWeaver.AI;
using SysWeaver.Net;
using SysWeaver.WebBrowser;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The template of a chart agent (<see cref="ChartAgent"/>), made by <see cref="ChartAgentExt.ChartAgentTemplate"/> (it needs the chart
    /// service). Register it with <c>AddAgentTemplate&lt;ChartAgent&gt;(charts.ChartAgentTemplate())</c> on an AI service or a chat.
    /// </summary>
    public class ChartAgentTemplate : TextAgentTemplate
    {
        /// <summary>
        /// The template id used when <see cref="AiAgentTemplate.Id"/> isn't set
        /// </summary>
        public new const String DefaultId = "chart";

        /// <summary>
        /// The description used when <see cref="AiAgentTemplate.Description"/> isn't set
        /// </summary>
        public new const String DefaultDescription = "Designs charts (bar, line, area, pie, doughnut, radar, scatter, bubble, mixed) as Chart.js documents that look good: a chosen palette, quiet axes, titles, value labels where they help. Query it with the data (or the url of a file with it), what the chart should show and where it's shown; it answers the url of each .chart.json document and a link to the chart page. Show a chart with DisplayChartDocument(url).";

        /// <summary>
        /// Create a template with the default id and description
        /// </summary>
        public ChartAgentTemplate()
        {
            Id = DefaultId;
            Description = DefaultDescription;
        }

        /// <summary>
        /// The chart service (draws the charts, makes the chart page links)
        /// </summary>
        public ChartJsService Charts;

        /// <summary>
        /// The largest chart document, in characters
        /// </summary>
        public int MaxChars = 1 << 20;
    }

    /// <summary>
    /// The chart agent of a chart service
    /// </summary>
    public static class ChartAgentExt
    {
        /// <summary>
        /// A template of the chart agent (<see cref="ChartAgent"/>) with a chart service; register it on an AI service or a chat:
        /// <c>ai.AddAgentTemplate&lt;ChartAgent&gt;(charts.ChartAgentTemplate())</c>
        /// </summary>
        /// <param name="charts">The chart service</param>
        /// <returns>The template (change its id, models, instructions ... as needed)</returns>
        public static ChartAgentTemplate ChartAgentTemplate(this ChartJsService charts)
            => new ChartAgentTemplate { Charts = charts ?? throw new ArgumentNullException(nameof(charts)) };
    }

    /// <summary>
    /// An agent that designs charts (a <see cref="TextAgent"/>): Chart.js configurations as documents of the file store (*.chart.json: every change
    /// is checked as a chart), drawn by the chart page of the app. With a browser service (<see cref="IBrowserService"/>) it draws them on the
    /// server (ChartRender, ChartLookAt: the chart page's own png / svg export) and looks at them with its own model.
    /// </summary>
    public sealed class ChartAgent : TextAgent
    {
        /// <summary>
        /// The template of the agent
        /// </summary>
        public ChartAgentTemplate ChartTemplate => (ChartAgentTemplate)TextTemplate;

        bool Draws;

        /// <inheritdoc />
        protected override TextAgentTemplate DefaultTemplate() => new ChartAgentTemplate();

        /// <inheritdoc />
        protected override bool InitAgent(TextAgentTemplate template, AiAgentOptions options)
        {
            var t = ChartTemplate;
            var charts = t.Charts ?? throw new InvalidOperationException("The chart agent needs the chart service (ChartJsService.ChartAgentTemplate())");
            var session = Session;
            var max = t.MaxChars;
            session.AddDocumentType("*.chart.json", new AiDocumentType
            {
                Validator = new FuncValidator("Chart", text => ChartDocument.Problems(text, max), "json"),
            });
            //  (it draws with its own tools)
            session.RemoveTool(AiServiceBase.ConvertDocumentToolName);
            var tools = ChartAgentTools.Instance;
            session.AddTool(tools, ChartAgentTools.Method_Link, "ChartLink");
            Draws = charts.Browser != null;
            if (Draws)
            {
                session.AddTool(tools, ChartAgentTools.Method_Render, "ChartRender");
                session.AddTool(tools, ChartAgentTools.Method_LookAt, "ChartLookAt");
            }
            return true;
        }

        /// <inheritdoc />
        protected override String BuildPrompt(TextAgentTemplate template)
            => Prompt.Value
                .Replace("{{Render}}", Draws ? RenderPrompt : NoRenderPrompt, StringComparison.Ordinal)
                .Replace("{{Tools}}", DocumentToolsPrompt + ToolsPrompt + (Draws ? RenderToolsPrompt : ""), StringComparison.Ordinal);

        /// <summary>
        /// The system prompt (Prompts/ChartAgent.md)
        /// </summary>
        static readonly Lazy<String> Prompt = new(() =>
        {
            using var s = typeof(ChartAgent).Assembly.GetManifestResourceStream("SysWeaver.MicroService.Prompts.ChartAgent.md")
                ?? throw new InvalidOperationException("The chart agent's prompt is missing");
            using var r = new StreamReader(s, Encoding.UTF8);
            return r.ReadToEnd();
        });

        const String RenderPrompt =
            "- Look at every new chart once with `ChartLookAt` before you deliver it (ask what looks wrong: crowded labels, colors that are " +
            "hard to tell apart, a legend that hides data, text that doesn't fit) and fix what it finds; look again only after a big change. " +
            "The server draws it with the default (light) theme: the user may see it on a dark one, so keep the colors readable on both.\n";

        const String NoRenderPrompt =
            "- The app can't draw charts on the server: you can't see them. Follow the design rules exactly, and keep labels short so nothing " +
            "overlaps.\n";

        const String ToolsPrompt =
            "- `ChartLink(url)`: the link of the chart page that shows a chart document (for the answer).\n";

        const String RenderToolsPrompt =
            "- `ChartRender(url, width, height, format)`: the chart drawn by the chart page as a png (or svg) file (its url), 960 × 540 by default; " +
            "`transparent` for no background.\n" +
            "- `ChartLookAt(url, width, height, question)`: has your own model look at the drawn chart and answer the question (\"Is it easy to " +
            "read? What looks wrong or cheap?\"). Look at the size it is shown at (a card: 480 × 300, a page: 960 × 540, a phone: 390 × 400).\n";
    }

    /// <summary>
    /// The tools of the chart agents (one instance: the AI service keeps a tool by its name), each call finds its agent by the chat of its tool context
    /// </summary>
    public sealed class ChartAgentTools
    {
        ChartAgentTools()
        {
        }

        /// <summary>
        /// The instance the tools are called on
        /// </summary>
        public static readonly ChartAgentTools Instance = new();

        internal static readonly MethodInfo Method_Link = typeof(ChartAgentTools).GetMethod(nameof(Link), BindingFlags.Public | BindingFlags.Instance);
        internal static readonly MethodInfo Method_Render = typeof(ChartAgentTools).GetMethod(nameof(Render), BindingFlags.Public | BindingFlags.Instance);
        internal static readonly MethodInfo Method_LookAt = typeof(ChartAgentTools).GetMethod(nameof(LookAt), BindingFlags.Public | BindingFlags.Instance);

        /// <summary>
        /// The link of the chart page that shows a chart document (valid as long as the document is: the chat's file store)
        /// </summary>
        /// <param name="url">The url of the chart document</param>
        /// <param name="request">The request</param>
        /// <returns>The link</returns>
        public String Link(String url, HttpServerRequest request)
        {
            var a = TextAgent.Of<ChartAgent>(request);
            var store = a.Session.GetFileStore(request?.Session);
            var u = store?.GetUrl(url?.Trim().Trim('"') ?? "") ?? throw new ArgumentException("There is no document " + url.ToQuoted() + " in the file store");
            return ChartJsService.ChartPageUrl(u);
        }

        /// <summary>
        /// Draw a chart document with the chart page to a png or svg file
        /// </summary>
        /// <param name="args">The url of the document, the size, the format and the background</param>
        /// <param name="request">The request</param>
        /// <returns>The url of the image file</returns>
        public async Task<String> Render(ChartRenderArgs args, HttpServerRequest request)
        {
            var a = TextAgent.Of<ChartAgent>(request);
            ArgumentNullException.ThrowIfNull(args);
            var svg = String.Equals(args.Format?.Trim(), "svg", StringComparison.OrdinalIgnoreCase);
            var (data, w, h) = await Draw(a, args, svg, request).ConfigureAwait(false);
            return await a.Service.StoreAgentFile(request, "chart_" + w + "x" + h + (svg ? ".svg" : ".png"), svg ? "image/svg+xml" : "image/png", data).ConfigureAwait(false);
        }

        /// <summary>
        /// Draw a chart document and have the agent's own model look at the picture and answer a question about it
        /// </summary>
        /// <param name="args">The url of the document, the size and the question</param>
        /// <param name="request">The request</param>
        /// <returns>The model's answer</returns>
        [AiTool("👀")]
        public async Task<String> LookAt(ChartLookAtArgs args, HttpServerRequest request)
        {
            var a = TextAgent.Of<ChartAgent>(request);
            ArgumentNullException.ThrowIfNull(args);
            var (png, w, h) = await Draw(a, args, false, request).ConfigureAwait(false);
            var what = String.Format(CultureInfo.InvariantCulture, "a chart drawn at {0} × {1} pixels by a Chart.js page (light theme{2})", w, h, args.Transparent ? ", no background" : "");
            return await AgentLook.Ask(a.Service, a.Session.Model, png, "image/png", what, args.Question, request).ConfigureAwait(false);
        }

        /// <summary>
        /// The time drawing a chart may take
        /// </summary>
        static readonly TimeSpan DrawTimeout = TimeSpan.FromSeconds(60);

        static async Task<(Byte[] Data, int Width, int Height)> Draw(ChartAgent a, ChartRenderArgs args, bool svg, HttpServerRequest request)
        {
            var charts = a.ChartTemplate.Charts;
            var text = await Read(a, args.Url, request).ConfigureAwait(false);
            var errors = ChartDocument.Problems(text, a.ChartTemplate.MaxChars).Where(x => x.Severity == ValidationSeverity.Error).ToList();
            if (errors.Count > 0)
                throw new ArgumentException("The chart can't be drawn: " + String.Join("; ", errors.Select(x => x.Message)));
            var w = Math.Clamp(args.Width <= 0 ? 960 : args.Width, 120, 4096);
            var h = Math.Clamp(args.Height <= 0 ? 540 : args.Height, 120, 4096);
            var data = await charts.Render(text, w, h, svg, args.Transparent, request, DrawTimeout).ConfigureAwait(false);
            return (data, w, h);
        }

        /// <summary>
        /// The text of a chart document (of the file store) or json file
        /// </summary>
        static async Task<String> Read(ChartAgent a, String url, HttpServerRequest request, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(url))] String argument = null)
        {
            if (String.IsNullOrWhiteSpace(url))
                throw AiTool.MissingArgument(argument);
            url = url.Trim().Trim('"');
            var store = a.Session.GetFileStore(request?.Session);
            if ((store != null) && store.TryGetText(url, out var doc, out _))
                return doc;
            var f = await AiImageTools.LoadImage(url, request).ConfigureAwait(false);
            if ((f?.Data == null) || (f.Data.Length > a.ChartTemplate.MaxChars * 4L))
                throw new ArgumentException(f?.Data == null ? "The chart can't be read" : "The chart is too large");
            return Encoding.UTF8.GetString(f.Data).TrimStart('\uFEFF');
        }
    }

    /// <summary>
    /// A chart to draw (ChartRender)
    /// </summary>
    public class ChartRenderArgs
    {
        /// <summary>The url of the chart document (or of a chart json file)</summary>
        public String Url;

        /// <summary>The width in pixels [120, 4096], 0 for 960</summary>
        [AiOptional]
        public int Width;

        /// <summary>The height in pixels [120, 4096], 0 for 540</summary>
        [AiOptional]
        public int Height;

        /// <summary>"png" (default) or "svg"</summary>
        [AiOptional]
        public String Format;

        /// <summary>True for no background</summary>
        [AiOptional]
        public bool Transparent;
    }

    /// <summary>
    /// A chart to look at (ChartLookAt)
    /// </summary>
    public sealed class ChartLookAtArgs : ChartRenderArgs
    {
        /// <summary>The question about the picture, ex: "Is it easy to read? What looks wrong or cheap?"</summary>
        public String Question;
    }
}
