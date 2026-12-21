using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The template of a text agent (<see cref="TextAgent"/>) and the base of the templates of the agents that derive from it: what the app adds to
    /// the agent (its instructions, tools and set up).
    /// Register it with <c>AddAgentTemplate&lt;TextAgent&gt;(new TextAgentTemplate { ... })</c> on an AI service or a chat.
    /// </summary>
    public class TextAgentTemplate : AiAgentTemplate
    {
        /// <summary>
        /// The template id used when <see cref="AiAgentTemplate.Id"/> isn't set
        /// </summary>
        public const String DefaultId = "text";

        /// <summary>
        /// The description used when <see cref="AiAgentTemplate.Description"/> isn't set
        /// </summary>
        public const String DefaultDescription = "Writes and changes text documents of any format (css, javascript, markdown, csv, xml, yaml, config files, source code, plain text), checks them with the validators of their format and converts them to other formats. Query it with what to write, the file names (with the extension of the format) and the urls of documents to change; it answers with the document urls.";

        /// <summary>
        /// Create a template with the default id and description (it edits documents: the documents are built with the document tools)
        /// </summary>
        public TextAgentTemplate()
        {
            Id = DefaultId;
            Description = DefaultDescription;
            EditsDocuments = true;
        }

        /// <summary>
        /// Instructions of the app, appended to the agent's system prompt (what the documents are for, limits, how to deliver them), may be null
        /// </summary>
        public String Instructions;

        /// <summary>
        /// More tools for the agent (the object, the method and the name the AI calls it by), ex: a tool that puts a file into the app's project, may be null
        /// </summary>
        public IReadOnlyList<(Object Target, MethodInfo Method, String Name)> Tools;

        /// <summary>
        /// Called when an agent is set up, before its tools are added (the AI service, the agent's chat, the agent and the CreateAgent options):
        /// the app's own set up of the chat (its token counting, more tools, chat settings), may be null
        /// </summary>
        public Action<AiServiceBase, AiChatSessionBase, BaseAiAgent, AiAgentOptions> OnInit;
    }

    /// <summary>
    /// An agent that writes text documents: it builds them as documents of the file store with the document tools (CreateDocument, UpdateDocument:
    /// each change is checked by the validators of the format; ValidateDocument, BeautifyDocument, ConvertDocument with the validators, beautifiers
    /// and format converters of the service manager) and answers with their urls. Generic: for text that needs no tools or instructions of its own;
    /// the agents of a format derive from it (<see cref="SvgAgent"/>, <see cref="HtmlAgent"/>, <see cref="JsonAgent"/>): they replace the system
    /// prompt (<see cref="BuildPrompt"/>) and add their tools (<see cref="InitAgent"/>).
    /// </summary>
    public class TextAgent : BaseAiAgent
    {
        /// <summary>
        /// The template of the agent (with the defaults when it was created from a template of another type)
        /// </summary>
        public TextAgentTemplate TextTemplate { get; private set; }

        /// <summary>
        /// The AI service of the agent's chat
        /// </summary>
        public AiServiceBase Service { get; private set; }

        /// <summary>
        /// The agent's chat
        /// </summary>
        public AiChatSessionBase Session { get; private set; }

        /// <summary>
        /// The agents by their chat (gone with the chat)
        /// </summary>
        static readonly ConditionalWeakTable<IAiChatSession, TextAgent> Agents = new();

        /// <summary>
        /// The agent of a tool call (the chat of its tool context)
        /// </summary>
        /// <typeparam name="T">The type of agent that the tool is for</typeparam>
        /// <param name="request">The request of the tool call</param>
        /// <returns>The agent</returns>
        /// <exception cref="InvalidOperationException">The chat isn't the chat of such an agent</exception>
        public static T Of<T>(HttpServerRequest request) where T : TextAgent
        {
            var s = (request?.Properties != null) && request.Properties.TryGetValue(AiServiceBase.RequestAiToolContext, out var c) ? (c as AiToolContext)?.Session : null;
            if ((s != null) && Agents.TryGetValue(s, out var a) && (a is T t))
                return t;
            throw new InvalidOperationException("Only " + (typeof(T) == typeof(TextAgent) ? "a text agent" : "an agent of the type " + typeof(T).Name) + " can use this tool");
        }

        /// <inheritdoc />
        public sealed override bool Init(AiAgentTemplate template, AiServiceBase service, AiChatSessionBase session, AiAgentOptions options)
        {
            var t = template as TextAgentTemplate ?? DefaultTemplate();
            TextTemplate = t;
            Service = service;
            Session = session;
            Agents.AddOrUpdate(session, this);
            t.OnInit?.Invoke(service, session, this, options);
            if (!InitAgent(t, options))
                return false;
            if (t.Tools != null)
                foreach (var (target, method, name) in t.Tools)
                    session.AddTool(target, method, name);
            var sb = new StringBuilder(BuildPrompt(t));
            if (!String.IsNullOrWhiteSpace(t.Instructions))
                sb.Append("\n\n## The app\n\n").Append(t.Instructions.Trim());
            Prompt = AiTools.MinimizePrompt(sb.ToString());
            return true;
        }

        String Prompt;

        /// <inheritdoc />
        public sealed override String GetSystemPrompt(HttpSession session) => Prompt;

        /// <summary>
        /// The template used when the agent is created from a template that isn't a <see cref="TextAgentTemplate"/>
        /// </summary>
        protected virtual TextAgentTemplate DefaultTemplate() => new TextAgentTemplate();

        /// <summary>
        /// Set up the agent's chat (<see cref="Session"/>): add its tools, document types etc. The chat has the document tools already (the template
        /// edits documents); the app's tools (<see cref="TextAgentTemplate.Tools"/>) are added after this.
        /// </summary>
        /// <param name="template">The template</param>
        /// <param name="options">The options of the CreateAgent call (a copy)</param>
        /// <returns>True if the agent is ready, false if it can't be created (throw an exception to give the reason to the model)</returns>
        protected virtual bool InitAgent(TextAgentTemplate template, AiAgentOptions options) => true;

        /// <summary>
        /// The system prompt of the agent (the app's instructions are appended to it, then it's minimized)
        /// </summary>
        /// <param name="template">The template</param>
        /// <returns>The system prompt as markdown</returns>
        protected virtual String BuildPrompt(TextAgentTemplate template)
            => String.Concat(
                "You write and change text documents (css, javascript, markdown, csv, xml, yaml, config files, source code, plain text ...).\n\n",
                "## Tools\n\n",
                DocumentToolsPrompt,
                ConversionsPrompt(),
                "\n",
                AnswerPrompt);

        /// <summary>
        /// How to use the document tools (a list for the "Tools" section of a prompt)
        /// </summary>
        protected const String DocumentToolsPrompt =
            "- Build each document: `CreateDocument(\"name.ext\", text)` once (the extension of its format), then change it with small " +
            "`UpdateDocument` edits, never by writing it again. Every change is checked by the validators of its format (when the app has any) and " +
            "refused with the problems when it isn't valid. `OpenDocument(url)` makes a document of a text file you are asked to change, " +
            "`CopyDocument` starts from another document.\n" +
            "- `GetDocument` reads a document or a range of its lines: read only what you need. An update answers the range of the changed lines; `GetChanges` true also answers those lines (only to check an edit you are unsure of).\n" +
            "- `ValidateDocument(url)` checks a document again (ex: after edits made with Validate false).\n" +
            "- `BeautifyDocument(url)` reformats a finished document for people to read, only when it's done (every line changes).\n";

        /// <summary>
        /// The ConvertDocument line of a prompt: the conversions that the app can do, empty if none
        /// </summary>
        protected String ConversionsPrompt()
        {
            var c = Service?.OwnerManager?.GetFormatConversions();
            if ((c == null) || (c.Count <= 0))
                return "";
            return String.Concat("- `ConvertDocument(url, to, options)`: a new file of another format (", String.Join(", ", c.Select(x => x.Replace(">", " to ", StringComparison.Ordinal))),
                "); files of the store that a document links to are included.\n");
        }

        /// <summary>
        /// How an agent answers (a section of a prompt)
        /// </summary>
        protected const String AnswerPrompt =
            "## The answer\n\n" +
            "Answer with the url of each document you made or changed and a line on what it is, never its text (the asker reads it by the url when " +
            "it needs to). Delete the drafts you don't deliver (`DeleteFiles`).\n";
    }
}
