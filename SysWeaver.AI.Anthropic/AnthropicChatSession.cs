using Anthropic;
using Anthropic.Models.Messages;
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
    /// A chat session using the Anthropic (Claude) messages API.
    /// The conversation state is kept locally (in ApiMessages) and the full history is sent on every request.
    /// Thinking blocks are kept during a turn (required when continuing after tool calls) and removed when the turn is complete,
    /// so that the system prompt can change and tool calls can be removed between turns.
    /// </summary>
    public sealed class AnthropicChatSession : AiChatSessionBase
    {
        internal AnthropicChatSession(bool isPrivate, IAnthropicClient c, AnthropicSessionParams p, bool promptCaching, IAiToolCache toolCache, String joinAuth, String clearAuth, PerfMonitor monitor, AsyncLock chatLock, IAiMemory memory, bool optimizePrompt)
            : this(isPrivate, c, p, promptCaching, AnthropicModels.GetSettings(AnthropicModels.GetOptions(p.Model), p.Reasoning ?? AiReasoning.Low, p.MaxTokens ?? DefaultMaxTokens), toolCache, joinAuth, clearAuth, monitor, chatLock, memory, optimizePrompt)
        {
        }

        AnthropicChatSession(bool isPrivate, IAnthropicClient c, AnthropicSessionParams p, bool promptCaching, AnthropicModels.Settings s, IAiToolCache toolCache, String joinAuth, String clearAuth, PerfMonitor monitor, AsyncLock chatLock, IAiMemory memory, bool optimizePrompt)
            : base(isPrivate, p.Model, s.Temp, true, true, toolCache, joinAuth, clearAuth, monitor, chatLock, memory, AnthropicAiService.ServiceName + ".svg", optimizePrompt)
        {
            Tracked = new AiConversationMessages<MessageParam>(this, DescribeMessage, LabelMessage, HideMessage);
            Settings = s;
            MaxTokens = p.MaxTokens ?? DefaultMaxTokens;
            PromptCaching = promptCaching;
            Client = c;
        }

        readonly IAnthropicClient Client;
        /// <summary>
        /// The highest number of output tokens of a response (thinking included) unless the session parameters have one
        /// </summary>
        const int DefaultMaxTokens = 32000;

        readonly int MaxTokens;
        AnthropicModels.Settings Settings;
        readonly bool PromptCaching;

        /// <inheritdoc />
        protected override void ApplyModel(String model, AiReasoning reasoning)
        {
            //  (thinking is signed for the model that made it)
            if (model != Model)
                AnthropicModels.StripThinking(ApiMessages, Tracked.Moved);
            Settings = AnthropicModels.GetSettings(AnthropicModels.GetOptions(model), reasoning, MaxTokens);
            SetModel(model, Settings.Temp, true, true);
        }

        /// <inheritdoc />
        public override AiMessageUsageFlags GetMessageUsageFlags()
        {
            var res = AiMessageUsageFlags.None;
            foreach (var m in ApiMessages)
            {
                res |= AiMessageUsageFlags.Text;
                foreach (var b in AnthropicModels.GetBlocks(m))
                {
                    if (b.TryPickImage(out var _))
                        res |= AiMessageUsageFlags.Image;
                    else if (b.TryPickDocument(out var _))
                        res |= AiMessageUsageFlags.Data;
                }
            }
            return res;
        }

        /// <summary>
        /// The conversation history (excluding the system prompt), sent on every request.
        /// </summary>
        public readonly List<MessageParam> ApiMessages = new List<MessageParam>();

        #region Conversation messages

        //  Hidden and shown messages change the conversation from the next turn on (HideWithinTurn is false): the thinking of a turn is signed against the conversation before it

        readonly AiConversationMessages<MessageParam> Tracked;

        static String TextOf(IEnumerable<ContentBlockParam> blocks)
            => String.Join("\n", blocks.Select(x => x.TryPickText(out var t) ? t.Text : null).Where(x => x != null));

        static String TextOf(ToolResultBlockParam r)
        {
            var c = r.Content;
            if (c == null)
                return "";
            if (c.TryPickString(out var s))
                return s ?? "";
            if (c.TryPickBlocks(out var b))
                return String.Join("\n", b.Select(x => x.TryPickTextBlockParam(out var t) ? t.Text : null).Where(x => x != null));
            return "";
        }

        static List<ToolResultBlockParam> ResultsOf(IEnumerable<ContentBlockParam> blocks)
            => blocks.Select(x => x.TryPickToolResult(out var r) ? r : null).Where(x => x != null).ToList();

        static List<ToolUseBlockParam> CallsOf(IEnumerable<ContentBlockParam> blocks)
            => blocks.Select(x => x.TryPickToolUse(out var r) ? r : null).Where(x => x != null).ToList();

        static AiMessageInfo? DescribeMessage(MessageParam m)
        {
            var blocks = AnthropicModels.GetBlocks(m);
            if (AnthropicModels.IsAssistant(m))
            {
                var calls = CallsOf(blocks);
                var text = TextOf(blocks);
                if (calls.Count <= 0)
                    return new AiMessageInfo(AiMessageKind.Answer, null, text);
                var callText = String.Join("\n", calls.Select(c => String.Concat(c.Name, " ", JsonSerializer.Serialize(c.Input))));
                return new AiMessageInfo(text.Length > 0 ? AiMessageKind.Answer : AiMessageKind.ToolCall, String.Join(", ", calls.Select(c => c.Name)), text.Length > 0 ? String.Concat(text, "\n", callText) : callText);
            }
            var results = ResultsOf(blocks);
            if (results.Count > 0)
                return new AiMessageInfo(AiMessageKind.ToolResult, null, String.Join("\n", results.Select(TextOf)));
            return new AiMessageInfo(AiMessageKind.User, null, TextOf(blocks));
        }

        /// <summary>
        /// A tool result with a text before its content
        /// </summary>
        static ToolResultBlockParam Prefixed(ToolResultBlockParam r, String prefix)
        {
            var c = r.Content;
            if ((c != null) && c.TryPickBlocks(out var b))
            {
                var nb = new List<Block>(b.Count + 1) { new TextBlockParam { Text = prefix } };
                nb.AddRange(b);
                return r with { Content = nb };
            }
            return r with { Content = String.Concat(prefix, " ", TextOf(r)) };
        }

        static MessageParam LabelMessage(MessageParam m, long id)
        {
            if (AnthropicModels.IsAssistant(m))
                return m;
            var blocks = AnthropicModels.GetBlocks(m);
            var label = AiConversationMessage.IdText(id);
            var results = ResultsOf(blocks);
            if (results.Count > 0)
                return new UserMessageParam { Content = blocks.Select(x => x.TryPickToolResult(out var r) ? (ContentBlockParam)Prefixed(r, label) : x).ToList() };
            var nb = new List<ContentBlockParam>(blocks.Count + 1) { new TextBlockParam { Text = label } };
            nb.AddRange(blocks);
            return new UserMessageParam { Content = nb };
        }

        static MessageParam HideMessage(MessageParam m, long id, String text)
        {
            var blocks = AnthropicModels.GetBlocks(m);
            if (AnthropicModels.IsAssistant(m))
            {
                //  (the calls keep their ids, so that their results still pair)
                var input = new Dictionary<String, JsonElement> { { "hidden", JsonSerializer.SerializeToElement(text) } };
                var nb = new List<ContentBlockParam> { new TextBlockParam { Text = text } };
                nb.AddRange(CallsOf(blocks).Select(c => (ContentBlockParam)new ToolUseBlockParam { ID = c.ID, Name = c.Name, Input = input }));
                return new AssistantMessageParam { Content = nb };
            }
            var label = String.Concat(AiConversationMessage.IdText(id), " ", text);
            var results = ResultsOf(blocks);
            if (results.Count > 0)
                return new UserMessageParam { Content = results.Select(r => (ContentBlockParam)new ToolResultBlockParam { ToolUseID = r.ToolUseID, Content = label }).ToList() };
            return new UserMessageParam { Content = new List<ContentBlockParam> { new TextBlockParam { Text = label } } };
        }

        #endregion//Conversation messages

        /// <summary>
        /// Get a function that builds each request of a turn (the system prompt and tools must not change during a turn)
        /// </summary>
        /// <param name="systemPrompt">The system prompt</param>
        /// <param name="conversation">True for the chat's conversation (ids inline, hidden messages replaced), false for a query</param>
        Func<List<MessageParam>, MessageCreateParams> RequestBuilder(String systemPrompt, bool conversation = true)
        {
            var tools = GetTools().Select(AnthropicModels.GetTool).ToArray();
            var s = Settings;
            var temp = HaveTemperature ? Temperature : (float?)null;
            var cache = PromptCaching;
            var model = Model;
            //  (the conversation as it is sent: ids inline, hidden messages replaced, hide changes applied at the first request of the turn)
            var first = true;
            return h =>
            {
                var mapped = conversation ? Tracked.Map(h, first) : h;
                first = false;
                return AnthropicModels.BuildParams(model, s, systemPrompt, tools, AiCompletionToolChoices.Auto, temp, mapped, cache);
            };
        }

        /// <summary>
        /// Update the system prompt from the session (once per turn)
        /// </summary>
        async Task<String> UpdateSystemPrompt(HttpSession session)
        {
            if (session != null)
            {
                var p = await BuildSystemPrompt(session).ConfigureAwait(false);
                if (p != null)
                    SystemPrompt = p;
            }
            return SystemPrompt;
        }

        /// <inheritdoc />
        protected override async Task<String> QueryCore(String text, AiDebugMessage debug, Func<String, long, long, Task> onUsage, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Query));
            var history = new List<MessageParam> { AnthropicModels.CreateUserMessage(text, extraData, null) };
            var sb = new StringBuilder();
            var err = await AnthropicModels.Run(Client, Model, RequestBuilder(SystemPrompt, false), history,
                calls => AiCalls(calls, null, debug, null, cancel),
                (send, undo) => SendRequest(null, send, undo, cancel), Monitor, debug, onUsage, null, null, sb, cancel).ConfigureAwait(false);
            return err ?? sb.ToString();
        }

        /// <inheritdoc />
        protected override async Task<String> CompleteCore(String text, HttpServerRequest request, AiDebugMessage debug, String from, Func<String, long, long, Task> onUsage, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Complete));
            var messages = ApiMessages;
            messages.Add(AnthropicModels.CreateUserMessage(UserText(text), null, from));
            var sb = new StringBuilder();
            var build = RequestBuilder(await UpdateSystemPrompt(request?.Session).ConfigureAwait(false));
            String err;
            try
            {
                err = await AnthropicModels.Run(Client, Model, build, messages,
                    calls => AiCalls(calls, request, debug, null, cancel),
                    (send, undo) => SendRequest(ChatLock, send, undo, cancel), Monitor, debug, onUsage, null, null, sb, cancel).ConfigureAwait(false);
            }
            finally
            {
                AnthropicModels.StripThinking(messages, Tracked.Moved);
            }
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
            var messages = ApiMessages;
            text = AppendAttachmentUrls(text, extraData);
            messages.Add(AnthropicModels.CreateUserMessage(text, extraData, from));
            StringBuilder link = new StringBuilder();
            if (GetTools().Length > 0)
                SetToolContext(request, link, saveFile, saveData);
            int linkLen = link.Length;
            var firstMessage = messages.Count;
            var sb = new StringBuilder();
            var build = RequestBuilder(await UpdateSystemPrompt(request.Session).ConfigureAwait(false));
            String err;
            try
            {
                err = await AnthropicModels.Run(Client, Model, build, messages,
                    calls => AiCalls(calls, request, debug, onTools, cancel),
                    (send, undo) => SendRequest(ChatLock, send, undo, cancel), Monitor, debug, onUsage,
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
                        //  User messages sent while the model works: a user message after the tool results (the API combines consecutive user messages)
                        foreach (var x in TakeInjectedMessages(sb.ToString(), link.ToString()))
                            messages.Add(AnthropicModels.CreateUserMessage(AppendAttachmentUrls(x.Text, x.ExtraData), x.ExtraData, x.From));
                    },
                    sb, cancel).ConfigureAwait(false);
            }
            finally
            {
                //  Remove tool call messages (assistant messages with tool use and the user messages with the tool results),
                //  user messages sent during the turn stay
                if (AutoRemoveToolCalls)
                {
                    int output = firstMessage;
                    var ml = messages.Count;
                    for (int i = firstMessage; i < ml; ++i)
                    {
                        var m = messages[i];
                        if (AnthropicModels.IsAssistant(m) ? AnthropicModels.HaveToolUse(m) : (ResultsOf(AnthropicModels.GetBlocks(m)).Count > 0))
                            continue;
                        messages[output] = m;
                        ++output;
                    }
                    if (output < ml)
                        messages.RemoveRange(output, ml - output);
                }
                AnthropicModels.StripThinking(messages, Tracked.Moved);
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
            ApiMessages.Clear();
            ClearConversation();
        }

        /// <inheritdoc />
        protected override void WriteConversation(Utf8JsonWriter writer)
        {
            var tools = GetTools();
            if (tools.Length > 0)
            {
                writer.WritePropertyName("tools");
                writer.WriteStartArray();
                foreach (var x in tools)
                    JsonSerializer.Serialize(writer, AnthropicModels.GetTool(x));
                writer.WriteEndArray();
            }
            var sp = SystemPrompt;
            if (!String.IsNullOrEmpty(sp))
            {
                writer.WritePropertyName("system");
                writer.WriteStringValue(sp);
            }
            writer.WritePropertyName("messages");
            writer.WriteStartArray();
            foreach (var m in ApiMessages)
                JsonSerializer.Serialize(writer, m);
            writer.WriteEndArray();
        }
    }
}
