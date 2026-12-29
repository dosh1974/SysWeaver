using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Chat;
using SysWeaver.Auth;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// An AI service without a language model of its own: an external AI agent (ex: Claude Code, Codex, Claude Desktop) that is connected over MCP
    /// answers the chats, their agents and the queries of their tools. The users type and talk in the chat as with any other AI provider.
    /// <para>
    /// A user starts an MCP server for the chats of the http session (the chat menu > MCP agent: a temporary server of the <see cref="McpService"/>,
    /// bound to the http session, its url and API key are the user's own and stay the same), connects the agent to it and asks the agent to drive
    /// the chat. The agent then loops: ChatNext waits for work and returns a step (a model call: the new messages of a session, its system prompt and
    /// tools when they changed), ChatRespond answers it (text and / or tool calls) and returns the next step. The tool calls run here, as the user,
    /// exactly as with any other provider; their results come in the next step of the session.
    /// </para>
    /// <para>
    /// The steps of all the sessions of the http session (a chat, its agents and their agents, the queries that tools make) go to the same agent,
    /// in the order they come: a session's turn waits for its step, the agent's calls never wait for a particular session (an agent's step comes while
    /// the chat's tool call waits for the agent's answer), so nothing waits for itself.
    /// </para>
    /// </summary>
    [WebApiUrl("aimcp")]
    [RequiredDep<ApiHttpServerModule>]
    [OptionalDep<IUserStorageService>]
    [OptionalDep<IQrCodeService>]
    [OptionalDep<IHaveAiTools>]
    [OptionalDep<McpService>]
    [AiToolPrefix("")]
    public sealed partial class McpAiService : AiServiceBase
    {
        /// <summary>
        /// The id of the model (the external agent)
        /// </summary>
        public const String ModelId = "mcp";

        /// <summary>
        /// The name of the model
        /// </summary>
        public const String ModelName = "MCP agent";

        internal const String ServiceName = "Mcp";

        /// <summary>
        /// The icon of the provider and of the chat's answers, relative to the shared AI icon folder (ai/icons/): served by this assembly as aimcp/MCP.svg
        /// </summary>
        internal const String AgentIcon = "../../aimcp/MCP.svg";

        /// <summary>
        /// The script of the chat client with the "MCP agent" dialog, relative to the chat page
        /// </summary>
        const String ChatScript = "../aimcp/aimcp_chat.js";

        /// <summary>
        /// The function of <see cref="ChatScript"/> that shows the dialog
        /// </summary>
        const String DialogAction = "aiMcpServer";

        /// <summary>
        /// The id of the chat menu item
        /// </summary>
        const String MenuId = "AiMcpServer";

        /// <summary>
        /// Create the service
        /// </summary>
        /// <param name="sm">The service manager</param>
        /// <param name="p">The parameters</param>
        /// <param name="msg">Optional message host</param>
        public McpAiService(ServiceManager sm = null, McpAiParams p = null, IMessageHost msg = null)
            : base(sm, Prepare(ref p), msg, ServiceName, ModelId, null)
        {
            Params = p;
            McpAuth = p.McpAuth;
            McpAuthTokens = Authorization.GetRequiredTokens(p.McpAuth);
            McpInstance = String.IsNullOrWhiteSpace(p.McpInstance) ? null : p.McpInstance.Trim();
            DriverTools = new McpAiDriverTools(this);
            AddCommand("mcp", CmdMcp, null, "Show the MCP server of the chat: where an external AI agent connects to answer the chat");
        }

        /// <summary>
        /// The parameters (the defaults if none), and the model in the catalog before the base service validates its default model
        /// </summary>
        static McpAiParams Prepare(ref McpAiParams p)
        {
            p ??= new McpAiParams();
            //  The model is free (the agent's own costs aren't known here) and understands text and images
            AiModelCatalog.Push([new AiModelInfo
            {
                Id = ModelId,
                Name = ModelName,
                Features = String.Join(',', AiModelFeatures.Text, AiModelFeatures.Image, AiModelFeatures.TextOut, AiModelFeatures.Tools),
                InputCost = 0,
                OutputCost = 0,
                CachedInputCost = 0,
            }], ServiceName);
            return p;
        }

        internal readonly McpAiParams Params;

        /// <inheritdoc />
        protected override String IconName => AgentIcon;

        /// <inheritdoc />
        protected override Task<AiModels> FetchModels()
            => Task.FromResult(new AiModels([new AiLlmModel
            {
                Id = ModelId,
                Name = ModelName,
                Description = "An external AI agent (Claude Code, Codex, ...) connected over MCP answers: start the MCP server in the chat menu (MCP agent) and connect your agent to it.",
                Owner = ServiceName,
            }], null));

        /// <inheritdoc />
        public override void Dispose()
        {
            base.Dispose();
            foreach (var x in Mailboxes.Keys.ToArray())
                x.Dispose();
            Mailboxes.Clear();
        }

        #region Sessions

        long SessionCounter;

        /// <summary>
        /// A new session id: the kind ('c' chat, 'q' query) and a number
        /// </summary>
        internal String NextSessionId(Char kind) => String.Concat(kind.ToString(), Interlocked.Increment(ref SessionCounter).ToString());

        /// <summary>
        /// Create a chat session
        /// </summary>
        /// <param name="isPrivate">If true, this chat is user only</param>
        /// <param name="p">Optional parameters (the model is always the external agent)</param>
        /// <param name="joinAuth">Optional comma separated list of required auth tokens</param>
        /// <param name="clearAuth">Auth required to clear the chat session</param>
        /// <param name="defaultTools">true to add the default tools</param>
        /// <param name="memory">An optional memory implementation</param>
        /// <param name="optimizePrompt">True to minimize the users' messages, null for the service's <see cref="AiServiceBase.OptimizePrompt"/></param>
        /// <returns>A new chat session</returns>
        public McpChatSession CreateChatSession(bool isPrivate, AiSessionParams p = null, String joinAuth = "", String clearAuth = "Admin", bool defaultTools = true, IAiMemory memory = null, bool? optimizePrompt = null)
        {
            var s = new McpChatSession(this, isPrivate, ValidateModel(ModelId), joinAuth, clearAuth, memory, optimizePrompt ?? OptimizePrompt);
            if (defaultTools)
                AddDefaultTools(s);
            return s;
        }

        /// <inheritdoc />
        protected override IAiChatSession CreateAiChatSession(bool isPrivate, AiSessionParams p, String joinAuth, String clearAuth, bool defaultTools, IAiMemory memory, bool? optimizePrompt)
            => CreateChatSession(isPrivate, p, joinAuth, clearAuth, defaultTools, memory, optimizePrompt);

        /// <summary>
        /// Create a query session
        /// </summary>
        /// <returns>A new query session</returns>
        public McpQuerySession CreateQuerySession()
            => RecordUsage(new McpQuerySession(this, ValidateModel(ModelId)));

        /// <inheritdoc />
        protected override IAiQuerySession CreateAiQuerySession(AiSessionParams p)
            => CreateQuerySession();

        /// <summary>
        /// A completion is one step of a one-off session: the conversation as a transcript, with the pictures and files of all its messages. The caller's tools
        /// are the session's: the agent's tool calls are the result (the caller runs them and asks again with their results in the conversation)
        /// </summary>
        protected override async Task<AiCompletionResult> CompleteCore(AiCompletionRequest request, Func<String, Task> onText)
        {
            var tools = request.ToolChoice == AiCompletionToolChoices.None ? [] : request.Tools?.Where(x => x != null).ToArray() ?? [];
            var box = GetQueryMailbox(null);
            var c = new McpAiConversation(NextSessionId('q'), McpAiSessionKinds.Query, Params)
            {
                Title = tools.Length > 0
                    ? "A question: answer it as the system prompt says, or call its tools first (the question comes again as a new session, with their results)"
                    : "A question (one answer): answer it as the system prompt says",
            };
            SetOwner(c, box);
            var parts = request.Messages.Where(x => x?.Parts != null).SelectMany(x => x.Parts).Where(x => x != null).Select(x => ValueTuple.Create(x, x.Uri?.ToString())).ToArray();
            c.Add(new McpAiMsg
            {
                Role = McpAiRoles.User,
                Text = McpAiRunner.WithTextParts(GetTranscript(request), parts),
                Files = McpAiRunner.Files(c, parts),
            });
            try
            {
                box.Register(c);
                var step = c.BuildStep(request.SystemPrompt, tools);
                var reply = await box.Ask(c, step, onText, null, request.Cancel).ConfigureAwait(false);
                var calls = tools.Length > 0 ? McpAiRunner.Normalize(reply.Calls) : [];
                var text = reply.Text?.Trim() ?? "";
                if (onText != null)
                    await onText(text).ConfigureAwait(false);
                var (tin, tout) = McpAiRunner.EstimateTokens(step, text, calls);
                return new AiCompletionResult
                {
                    Model = ModelId,
                    Text = text,
                    ToolCalls = calls.Length > 0 ? calls.Select(x => new AiCompletionToolCall { Id = x.Id, Name = x.Name, Arguments = x.Arguments }).ToList() : null,
                    FinishReason = calls.Length > 0 ? AiCompletionFinishReasons.ToolCalls : AiCompletionFinishReasons.Stop,
                    InputTokens = tin,
                    OutputTokens = tout,
                };
            }
            finally
            {
                box.Unregister(c);
            }
        }

        /// <summary>
        /// The "MCP agent" item of the menu of a chat that the agent answers: the dialog that starts the MCP server and shows where the agent connects
        /// </summary>
        protected override ChatMenuItem[] GetProviderMenus(AiChatSessionBase chat, HttpSession session)
        {
            var a = session?.Auth;
            if ((chat.AgentDepth > 0) || (a == null) || !a.IsValid(McpAuthTokens))
                return null;
            return [new ChatMenuItem
            {
                Id = MenuId,
                Name = "MCP agent",
                Desc = "Start the MCP server of your chats, and see where an external AI agent (Claude Code, Codex, ...) connects to answer them",
                Icon = "link",
                Action = DialogAction,
            }];
        }

        /// <inheritdoc />
        protected override String ProviderChatScript => ChatScript;

        #endregion//Sessions

        #region Mailboxes

        /// <summary>
        /// The mailboxes of the http sessions (that have one)
        /// </summary>
        readonly ConcurrentDictionary<McpAiMailbox, Byte> Mailboxes = new();

        const String MailboxKey = "SysWeaver.AI.McpAiService.Mailbox";

        /// <summary>
        /// The mailbox and the session of the current async flow (a chat's turn, and the tools that it calls): the queries of those tools go to the same agent
        /// </summary>
        static readonly AsyncLocal<AmbientScope> Ambient = new();

        sealed class AmbientScope : IDisposable
        {
            public AmbientScope(McpAiMailbox box, McpAiConversation conversation, AmbientScope prev)
            {
                Box = box;
                Conversation = conversation;
                Prev = prev;
            }
            public readonly McpAiMailbox Box;
            public readonly McpAiConversation Conversation;
            readonly AmbientScope Prev;
            public void Dispose() => Ambient.Value = Prev;
        }

        /// <summary>
        /// Make a mailbox and a session the ones of the current async flow (dispose to restore)
        /// </summary>
        internal static IDisposable UseMailbox(McpAiMailbox box, McpAiConversation c)
        {
            var scope = new AmbientScope(box, c, Ambient.Value);
            Ambient.Value = scope;
            return scope;
        }

        /// <summary>
        /// Set the session that a query is made for: the one of the current async flow, if it has the same mailbox
        /// </summary>
        internal static void SetOwner(McpAiConversation query, McpAiMailbox box)
        {
            var a = Ambient.Value;
            if ((a == null) || !ReferenceEquals(a.Box, box))
                return;
            query.Owner = a.Conversation;
            query.Parent = a.Conversation.Id;
        }

        /// <summary>
        /// The mailbox of an http session (made when needed)
        /// </summary>
        /// <param name="s">The http session, null for none</param>
        /// <returns>The mailbox, null if there is no session</returns>
        internal McpAiMailbox GetMailbox(HttpSession s)
        {
            if (s == null)
                return null;
            if (s.TryGet<McpAiMailbox>(MailboxKey, out var box) && (box.Service == this))
                return box;
            lock (Mailboxes)
            {
                if (s.TryGet(MailboxKey, out box) && (box.Service == this))
                    return box;
                box = new McpAiMailbox(this, s);
                s.Set(MailboxKey, box);
                Mailboxes[box] = 0;
                s.OnClose += _ =>
                {
                    Mailboxes.TryRemove(box, out var _);
                    box.Dispose();
                };
            }
            return box;
        }

        /// <summary>
        /// The mailbox of a query: the one of the chat that makes it (the current async flow, or the chat's http session), else the user's (of
        /// the <see cref="AiUsageScope"/>): one with an agent connected, else one whose MCP server runs (its agent may be busy with a long step)
        /// </summary>
        /// <exception cref="Exception">There is none</exception>
        internal McpAiMailbox GetQueryMailbox(HttpSession chatSession)
        {
            var box = Ambient.Value?.Box;
            if ((box != null) && (box.Service == this))
                return box;
            box = GetMailbox(chatSession);
            if (box != null)
                return box;
            var user = AiUsageScope.CurrentUser;
            if (!String.IsNullOrEmpty(user))
            {
                box = Mailboxes.Keys
                    .Where(x => String.Equals(x.Session.Auth?.Username, user, StringComparison.Ordinal) && (x.AgentConnected || (McpRunningFor(x.Session.Auth?.Guid) != null)))
                    .OrderByDescending(x => x.AgentConnected)
                    .ThenByDescending(x => x.LastAgentActivity ?? DateTime.MinValue)
                    .FirstOrDefault();
                if (box != null)
                    return box;
            }
            throw new Exception("No MCP agent can answer this question: it isn't asked for a chat that an MCP agent answers");
        }

        /// <summary>
        /// A session is gone
        /// </summary>
        internal void Forget(McpAiConversation c)
        {
            foreach (var x in Mailboxes.Keys)
                x.Unregister(c);
        }

        /// <summary>
        /// What a chat shows while its step waits for an agent
        /// </summary>
        internal String NoAgentText(HttpSession s)
            => McpRunningFor(s?.Auth?.Guid) != null
                ? "⏳ *Waiting for the MCP agent: the MCP server runs, connect your AI agent to it (the chat menu > MCP agent) and ask it to call ChatNext.*"
                : "⏳ *Waiting for an MCP agent: start the MCP server (the chat menu > MCP agent), connect your AI agent (Claude Code, Codex, ...) to it and ask it to call ChatNext.*";

        #endregion//Mailboxes

        #region Commands

        async Task<ChatMessage> CmdMcp(String args, IAiChatSession s, HttpServerRequest r)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            var run = McpRunOf(r?.Session?.Auth?.Guid);
            var box = GetMailbox(r?.Session);
            String text;
            if (run == null)
                text = "The MCP server of this chat isn't running: start it in the chat menu (**MCP agent**).";
            else
                text = String.Concat("The MCP server runs at `", run.Url, "` (", run.Tools.ToString(), " tools), the API key is in the chat menu (**MCP agent**).\n\n",
                    (box?.AgentConnected ?? false) ? "An agent is connected." : "No agent is connected: connect your AI agent to it and ask it to call **ChatNext**.");
            return new ChatMessage
            {
                Text = text,
                Format = ChatMessageFormats.MarkDown,
            };
        }

        #endregion//Commands
    }
}
