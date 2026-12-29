using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// A chat session (a chat or an agent) answered by the external agent of <see cref="McpAiService"/>: every model call is a step that the agent
    /// gets from ChatNext / ChatRespond (of the MCP server of the http session of the chat), the tool calls of its answers run here as usual.
    /// </summary>
    public sealed class McpChatSession : AiChatSessionBase
    {
        internal McpChatSession(McpAiService service, bool isPrivate, String model, String joinAuth, String clearAuth, IAiMemory memory, bool optimizePrompt)
            : base(isPrivate, model, false, true, true, service, joinAuth, clearAuth, service.PerfMon, null, memory, McpAiService.AgentIcon, optimizePrompt)
        {
            Service = service;
            Conversation = new McpAiConversation(service.NextSessionId('c'), McpAiSessionKinds.Chat, service.Params);
            foreach (var x in HiddenTools)
                RemoveTool(x);
        }

        /// <summary>
        /// The agent keeps the conversation in its own context: hiding messages from it saves nothing (a chat that moves here from another AI
        /// service brings these tools along, they're left out of the steps)
        /// </summary>
        static readonly HashSet<String> HiddenTools = new(StringComparer.Ordinal) { "HideMessage", "ShowMessage", "ListMessages" };

        /// <summary>
        /// The tools that the agent gets
        /// </summary>
        AiTool[] AgentTools() => GetTools().Where(x => !HiddenTools.Contains(x.Name)).ToArray();

        readonly McpAiService Service;

        internal readonly McpAiConversation Conversation;

        /// <summary>
        /// The id of the session as the agent knows it, ex: "c1"
        /// </summary>
        public String SessionId => Conversation.Id;

        /// <inheritdoc />
        protected override void ApplyModel(String model, AiReasoning reasoning)
            => SetModel(model, false, true, true);

        /// <inheritdoc />
        public override AiMessageUsageFlags GetMessageUsageFlags()
        {
            if (Conversation.Count <= 0)
                return AiMessageUsageFlags.None;
            var res = AiMessageUsageFlags.Text;
            if (Conversation.HasImages)
                res |= AiMessageUsageFlags.Image;
            return res;
        }

        /// <summary>
        /// Update what the agent is told about the session (an agent's chat is made one after it is created)
        /// </summary>
        void Describe()
        {
            var c = Conversation;
            var parent = ParentChat;
            lock (c.Lock)
            {
                if (AgentDepth > 0)
                {
                    c.Kind = McpAiSessionKinds.Agent;
                    c.Parent = (parent as McpChatSession)?.SessionId;
                    c.Title = String.Concat("Agent ", (AgentName ?? "").ToQuoted(), c.Parent == null ? "" : " of " + c.Parent, ": answer the queries of the session that created it");
                }
                else
                {
                    c.Kind = McpAiSessionKinds.Chat;
                    c.Parent = null;
                    c.Title = String.Concat("Chat ", (ChatId ?? "").ToQuoted(), ": answer the user");
                }
            }
        }

        McpAiMailbox GetMailbox(HttpServerRequest request)
        {
            var s = request?.Session ?? HttpSession;
            return Service.GetMailbox(s) ?? throw new Exception("The chat has no http session: an MCP agent can't answer it");
        }

        async Task<String> SystemPromptOf(HttpServerRequest request)
        {
            var s = request?.Session;
            if (s != null)
            {
                var p = await BuildSystemPrompt(s).ConfigureAwait(false);
                if (p != null)
                    SystemPrompt = p;
            }
            return SystemPrompt;
        }

        void AddUser(String text, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, String from)
            => Conversation.Add(new McpAiMsg
            {
                Role = McpAiRoles.User,
                From = from,
                Text = McpAiRunner.WithTextParts(text, extraData),
                Files = McpAiRunner.Files(Conversation, extraData),
            });

        /// <inheritdoc />
        protected override async Task<String> QueryCore(String text, AiDebugMessage debug, Func<String, long, long, Task> onUsage, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, CancellationToken cancel)
        {
            //  A query of a chat session: a one-off conversation of its own
            using var _a = Monitor?.Track(nameof(Query));
            var box = Service.GetQueryMailbox(HttpSession);
            var c = new McpAiConversation(Service.NextSessionId('q'), McpAiSessionKinds.Query, Service.Params)
            {
                Title = "A question (one answer), from " + SessionId,
                Parent = SessionId,
                Owner = Conversation,
            };
            c.Add(new McpAiMsg { Role = McpAiRoles.User, Text = McpAiRunner.WithTextParts(text, extraData), Files = McpAiRunner.Files(c, extraData) });
            var sb = new StringBuilder();
            try
            {
                var err = await McpAiRunner.Run(Service, box, c, Model, SystemPrompt, AgentTools, calls => AiCalls(calls, null, debug, null, cancel), null, null, sb, debug, onUsage, cancel).ConfigureAwait(false);
                return err ?? sb.ToString();
            }
            finally
            {
                box.Unregister(c);
            }
        }

        /// <inheritdoc />
        protected override async Task<String> CompleteCore(String text, HttpServerRequest request, AiDebugMessage debug, String from, Func<String, long, long, Task> onUsage, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Complete));
            var box = GetMailbox(request);
            Describe();
            using var _b = McpAiService.UseMailbox(box, Conversation);
            AddUser(UserText(text), null, from);
            var sb = new StringBuilder();
            var sp = await SystemPromptOf(request).ConfigureAwait(false);
            var err = await McpAiRunner.Run(Service, box, Conversation, Model, sp, AgentTools, calls => AiCalls(calls, request, debug, null, cancel), null, null, sb, debug, onUsage, cancel).ConfigureAwait(false);
            return err ?? sb.ToString();
        }

        /// <inheritdoc />
        protected override async Task<String> CompleteUpdateCore(String text,
            IReadOnlyList<ValueTuple<AiContentPart, String>> extraData,
            HttpServerRequest request,
            Func<String, String, Task> onUpdate,
            Func<String, String, String, String> saveFile,
            Func<Object, String> saveData,
            Action<AiToolBatch> onTools,
            AiDebugMessage debug,
            String from,
            Func<String, long, long, Task> onUsage,
            CancellationToken cancel
            )
        {
            using var _a = Monitor?.Track(nameof(CompleteUpdate));
            var box = GetMailbox(request);
            Describe();
            using var _b = McpAiService.UseMailbox(box, Conversation);
            var c = Conversation;
            var firstMessage = c.Count;
            AddUser(UserText(text), extraData, from);
            var link = new StringBuilder();
            if (GetTools().Length > 0)
                SetToolContext(request, link, saveFile, saveData);
            var linkLen = link.Length;
            var sb = new StringBuilder();
            var sp = await SystemPromptOf(request).ConfigureAwait(false);
            String err;
            try
            {
                err = await McpAiRunner.Run(Service, box, c, Model, sp, AgentTools,
                    calls => AiCalls(calls, request, debug, onTools, cancel),
                    t => onUpdate(t, link.ToString()),
                    async () =>
                    {
                        var newL = link.Length;
                        if (newL != linkLen)
                        {
                            linkLen = newL;
                            await onUpdate(sb.ToString(), newL > 0 ? link.ToString() : null).ConfigureAwait(false);
                        }
                        onTools?.Invoke(null);
                        //  User messages sent while the agent works: they come with the tool results
                        foreach (var x in TakeInjectedMessages(sb.ToString(), link.ToString()))
                            AddUser(x.Text, x.ExtraData, x.From);
                    },
                    sb, debug, onUsage, cancel).ConfigureAwait(false);
            }
            finally
            {
                if (AutoRemoveToolCalls)
                    c.RemoveToolCalls(firstMessage);
            }
            if (err != null)
                return err;
            if ((sb.Length > 0) || (link.Length > 0))
                return null;
            return AiStopTexts.NoText;
        }

        /// <inheritdoc />
        public override void ClearApiMessages()
        {
            Conversation.Clear();
            ClearConversation();
        }

        /// <inheritdoc />
        protected override void WriteConversation(Utf8JsonWriter writer)
        {
            var sp = SystemPrompt;
            if (!String.IsNullOrEmpty(sp))
            {
                writer.WritePropertyName("system");
                writer.WriteStringValue(sp);
            }
            Conversation.Write(writer);
        }

        /// <inheritdoc />
        protected override void OnDispose()
        {
            Service.Forget(Conversation);
            base.OnDispose();
        }
    }
}
