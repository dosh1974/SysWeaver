using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The tools of a user's MCP server (<see cref="McpAiService.McpStart"/>): the external agent gets the steps of the chats of the http session
    /// that the server is bound to, and answers them. The server runs every call as that http session.
    /// </summary>
    [AiToolPrefix("Chat")]
    public sealed class McpAiDriverTools
    {
        internal McpAiDriverTools(McpAiService service)
        {
            Service = service;
        }

        readonly McpAiService Service;

        /// <inheritdoc />
        public override string ToString() => "The tools that let an external AI agent answer the AI chats";

        McpAiMailbox Box(HttpServerRequest request)
        {
            var box = Service.GetMailbox(request?.Session) ?? throw new Exception("This MCP server has no chat session");
            box.Touch();
            return box;
        }

        static IReadOnlySet<String> SessionsOf(String[] s)
        {
            var x = s?.Where(y => !String.IsNullOrWhiteSpace(y)).Select(y => y.Trim()).ToHashSet(StringComparer.Ordinal);
            return (x?.Count ?? 0) > 0 ? x : null;
        }

        /// <summary>
        /// Start here, and call again whenever you have nothing to do. Waits for work (the user types in the chat at any time) and returns a step to
        /// answer with ChatRespond, or Idle when nothing came: then call ChatNext again. Never stop calling it unless the person who runs you tells you to.
        /// </summary>
        /// <param name="args">How long to wait, and optionally which sessions</param>
        /// <param name="request"></param>
        /// <returns>The step, or Idle</returns>
        [AiTool("⏳")]
        [WebApiAuth]
        public Task<McpAiNext> Next(McpAiNextArgs args, HttpServerRequest request)
            => Box(request).Next(SessionsOf(args?.Sessions), args?.WaitSeconds ?? 0, null);

        /// <summary>
        /// Answer a step: Text (markdown, what the user or the calling chat sees) and / or ToolCalls of the step's session tools (they run on the
        /// server as the user, their results come in a later step of the same session). Then waits for and returns the next step (or Idle), like ChatNext.
        /// </summary>
        /// <param name="args">The step and the answer</param>
        /// <param name="request"></param>
        /// <returns>The next step, or Idle</returns>
        [AiTool("💬")]
        [WebApiAuth]
        public Task<McpAiNext> Respond(McpAiRespondArgs args, HttpServerRequest request)
        {
            var box = Box(request);
            if (String.IsNullOrWhiteSpace(args?.StepId))
                return box.Next(SessionsOf(args?.Sessions), args?.WaitSeconds ?? 0, "No StepId: nothing was answered.");
            var note = box.Respond(args.StepId, new McpAiReply
            {
                Text = args.Text,
                Calls = args.ToolCalls,
            });
            return box.Next(SessionsOf(args.Sessions), args.WaitSeconds, note);
        }

        /// <summary>
        /// Show text in the chat while you work on a step (ex: before you do something that takes long). The final text is the one of ChatRespond.
        /// </summary>
        /// <param name="args">The step and the text</param>
        /// <param name="request"></param>
        /// <returns>If it was shown</returns>
        [AiTool("✍️")]
        [WebApiAuth]
        public Task<String> Progress(McpAiProgressArgs args, HttpServerRequest request)
            => Box(request).Progress(args?.StepId, args?.Text);

        /// <summary>
        /// List the open sessions (the chats, their agents, the questions) and the steps that wait for you
        /// </summary>
        /// <param name="request"></param>
        /// <returns>The sessions</returns>
        [AiTool("📋")]
        [WebApiAuth]
        public McpAiSessionList Sessions(HttpServerRequest request)
            => new McpAiSessionList
            {
                Sessions = Box(request).GetConversations().Select(x => x.GetEntry()).OrderBy(x => x.Session, StringComparer.Ordinal).ToArray(),
            };

        /// <summary>
        /// Get a whole session again: its system prompt, its tools and all of its messages (ex: when you lost track of it)
        /// </summary>
        /// <param name="args">The session</param>
        /// <param name="request"></param>
        /// <returns>The session</returns>
        [AiTool("🗂️")]
        [WebApiAuth]
        public McpAiSessionInfo GetSession(McpAiSessionArgs args, HttpServerRequest request)
        {
            var c = Box(request).GetConversation(args?.Session) ?? throw new Exception("There is no session " + (args?.Session ?? "").ToQuoted() + ", ChatSessions lists them");
            return c.GetInfo();
        }

        /// <summary>
        /// Get the full descriptions and parameters of tools of a session (a step cuts long descriptions)
        /// </summary>
        /// <param name="args">The session and the tools</param>
        /// <param name="request"></param>
        /// <returns>The tools</returns>
        [AiTool("🧰")]
        [WebApiAuth]
        public McpAiToolInfo[] GetTools(McpAiToolsArgs args, HttpServerRequest request)
        {
            var c = Box(request).GetConversation(args?.Session) ?? throw new Exception("There is no session " + (args?.Session ?? "").ToQuoted() + ", ChatSessions lists them");
            var names = args.Names?.Where(x => !String.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToHashSet(StringComparer.Ordinal);
            var tools = c.Tools.Where(x => (names == null) || (names.Count <= 0) || names.Contains(x.FunctionName)).ToArray();
            if ((names?.Count > 0) && (tools.Length <= 0))
                throw new Exception("The session " + c.Id + " has none of the tools " + String.Join(", ", names));
            return tools.Select(x => McpAiConversation.ToolInfo(x, 0)).ToArray();
        }

        /// <summary>
        /// Read more of a long message text (a step cuts it, the note at its end says where the rest starts)
        /// </summary>
        /// <param name="args">The session, the message and where to start</param>
        /// <param name="request"></param>
        /// <returns>The part of the text, and where the next part starts</returns>
        [AiTool("📜")]
        [WebApiAuth]
        public McpAiText GetText(McpAiTextArgs args, HttpServerRequest request)
        {
            var c = Box(request).GetConversation(args?.Session) ?? throw new Exception("There is no session " + (args?.Session ?? "").ToQuoted() + ", ChatSessions lists them");
            return c.GetText(args.Message, args.Offset) ?? throw new Exception("The session " + c.Id + " has no message " + args.Message + " (it may have been removed)");
        }

        /// <summary>
        /// Look at a file of a message or a tool result: an image is returned as an image, a text file as text, other files are described
        /// </summary>
        /// <param name="args">The url of the file</param>
        /// <param name="request"></param>
        /// <returns>What the file is (an image comes with the result)</returns>
        [AiTool("👀")]
        [WebApiAuth]
        public async Task<String> GetFile(McpAiFileArgs args, HttpServerRequest request)
        {
            var box = Box(request);
            var url = args?.Url?.Trim();
            if (String.IsNullOrEmpty(url))
                throw new ArgumentException("No url");
            MemoryFile f = null;
            var c = box.GetConversation(args.Session);
            if (url.StartsWith("file:", StringComparison.Ordinal))
            {
                f = c?.GetAttachment(url);
                if (f == null)
                    foreach (var x in box.GetConversations())
                        if ((f = x.GetAttachment(url)) != null)
                            break;
                if (f == null)
                    throw new Exception("The file " + url.ToQuoted() + " is gone (a session keeps its latest files only)");
            }
            else
                f = await AiImageTools.LoadImage(url, request).ConfigureAwait(false);
            var data = f.Data ?? [];
            var mime = f.Mime ?? MimeTypeMap.Data;
            if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                var real = AiImageTools.GetImageMime(data) ?? mime;
                var ctx = request?.Properties != null && request.Properties.TryGetValue(OpenAiToolExt.RequestAiToolContext, out var o) ? o as IAiToolContext : null;
                if (ctx == null)
                    return String.Concat("The image ", (f.Name ?? url).ToQuoted(), " (", real, ", ", data.Length.ToString(), " bytes) can't be shown: this MCP server doesn't return files");
                ctx.AddMessageFile(real, new ReadOnlyMemory<Byte>(data), f.Name ?? "image");
                return String.Concat("The image ", (f.Name ?? url).ToQuoted(), " (", real, ", ", data.Length.ToString(), " bytes) is attached.");
            }
            if (mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || mime.Contains("json", StringComparison.OrdinalIgnoreCase) || mime.Contains("xml", StringComparison.OrdinalIgnoreCase) || mime.Contains("javascript", StringComparison.OrdinalIgnoreCase))
            {
                const int max = 100000;
                var text = Encoding.UTF8.GetString(data);
                return text.Length > max ? String.Concat(text.AsSpan(0, max), "\n… (", (text.Length - max).ToString(), " more characters)") : text;
            }
            return String.Concat("The file ", (f.Name ?? url).ToQuoted(), " is ", mime, ", ", data.Length.ToString(), " bytes: it can't be shown here. Use a tool of the session that reads it.");
        }
    }
}
