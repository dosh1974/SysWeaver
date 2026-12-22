using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// A chat session using a local LLM (LLamaSharp).
    /// The conversation state is kept locally (in ApiMessages) and the full history is processed on every request.
    /// </summary>
    public sealed class LlamaSharpChatSession : AiChatSessionBase
    {
        internal LlamaSharpChatSession(bool isPrivate, LlamaSharpModel model, IAiToolCache toolCache, String joinAuth, String clearAuth, PerfMonitor monitor, AsyncLock chatLock, IAiMemory memory, bool optimizePrompt)
            : base(isPrivate, model.Name, true, model.Llm.SupportSystemRole, model.Llm.SupportTools ? true : null, toolCache, joinAuth, clearAuth, monitor, chatLock, memory, LlamaSharpAiService.ServiceName + ".svg", optimizePrompt)
        {
            LlmModel = model;
            Tracked = new AiConversationMessages<LlamaSharpMessage>(this, DescribeMessage, LabelMessage, HideMessage);
        }

        LlamaSharpModel LlmModel;

        /// <inheritdoc />
        protected override void ApplyModel(String model, AiReasoning reasoning)
        {
            //  (the reasoning effort of a local model can't be set)
            if (model == Model)
                return;
            var m = ((LlamaSharpAiService)ToolCache).GetModel(model);
            LlmModel = m;
            SetModel(m.Name, true, m.Llm.SupportSystemRole, m.Llm.SupportTools ? true : null);
        }

        /// <inheritdoc />
        public override AiMessageUsageFlags GetMessageUsageFlags()
            => ApiMessages.Count > 0 ? AiMessageUsageFlags.Text : AiMessageUsageFlags.None;

        /// <summary>
        /// The conversation history (excluding the system prompt), processed on every request.
        /// </summary>
        public readonly List<LlamaSharpMessage> ApiMessages = new List<LlamaSharpMessage>();

        #region Conversation messages

        readonly AiConversationMessages<LlamaSharpMessage> Tracked;

        /// <inheritdoc />
        protected override bool HideWithinTurn => true;

        List<LlamaSharpMessage> MapConversation(List<LlamaSharpMessage> history, bool newTurn) => Tracked.Map(history, newTurn);

        static AiMessageInfo? DescribeMessage(LlamaSharpMessage m)
        {
            if (m.IsToolResponse)
                return new AiMessageInfo(AiMessageKind.ToolResult, null, m.Content);
            if (m.IsToolCall)
                return new AiMessageInfo(AiMessageKind.ToolCall, null, m.Content);
            if (m.Role == LlamaSharpModel.RoleUser)
                return new AiMessageInfo(AiMessageKind.User, null, m.Content);
            return new AiMessageInfo(AiMessageKind.Answer, null, m.Content);
        }

        static LlamaSharpMessage LabelMessage(LlamaSharpMessage m, long id)
        {
            if (m.IsToolResponse || ((m.Role == LlamaSharpModel.RoleUser) && (!m.IsToolCall)))
                return new LlamaSharpMessage(m.Role, String.Concat(AiConversationMessage.IdText(id), " ", m.Content), m.IsToolCall, m.IsToolResponse);
            return m;
        }

        static LlamaSharpMessage HideMessage(LlamaSharpMessage m, long id, String text)
        {
            if (m.IsToolResponse || (m.Role == LlamaSharpModel.RoleUser))
                return new LlamaSharpMessage(m.Role, String.Concat(AiConversationMessage.IdText(id), " ", text), false, m.IsToolResponse);
            //  (a hidden tool call is a plain answer: its content is no longer a call)
            return new LlamaSharpMessage(m.Role, text);
        }

        #endregion//Conversation messages

        /// <summary>
        /// Get a function that gets the system prompt for each request (updating the system prompt from the session)
        /// </summary>
        Func<Task<String>> SystemPromptBuilder(HttpSession session)
            => async () =>
            {
                if (session != null)
                {
                    var p = await BuildSystemPrompt(session).ConfigureAwait(false);
                    if (p != null)
                        SystemPrompt = p;
                }
                return SystemPrompt;
            };

        /// <inheritdoc />
        protected override async Task<String> QueryCore(String text, AiDebugMessage debug, Func<String, long, long, Task> onUsage, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Query));
            var history = new List<LlamaSharpMessage> { LlamaSharpModel.CreateUserMessage(text, extraData, null) };
            var sb = new StringBuilder();
            var sp = SystemPrompt;
            var err = await LlmModel.Run(() => Task.FromResult(sp), history, GetTools, Temperature,
                calls => AiCalls(calls, null, debug, null, cancel),
                null, Monitor, debug, onUsage, null, null, sb, cancel).ConfigureAwait(false);
            return err ?? sb.ToString();
        }

        /// <inheritdoc />
        protected override async Task<String> CompleteCore(String text, HttpServerRequest request, AiDebugMessage debug, String from, Func<String, long, long, Task> onUsage, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Complete));
            var messages = ApiMessages;
            messages.Add(LlamaSharpModel.CreateUserMessage(UserText(text), null, from));
            var sb = new StringBuilder();
            var err = await LlmModel.Run(SystemPromptBuilder(request?.Session), messages, GetTools, Temperature,
                calls => AiCalls(calls, request, debug, null, cancel),
                ChatLock, Monitor, debug, onUsage, null, null, sb, cancel, MapConversation).ConfigureAwait(false);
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
            messages.Add(LlamaSharpModel.CreateUserMessage(text, extraData, from));
            StringBuilder link = new StringBuilder();
            if (GetTools().Length > 0)
                SetToolContext(request, link, saveFile, saveData);
            int linkLen = link.Length;
            var firstMessage = messages.Count;
            var sb = new StringBuilder();
            var err = await LlmModel.Run(SystemPromptBuilder(request.Session), messages, GetTools, Temperature,
                calls => AiCalls(calls, request, debug, onTools, cancel),
                ChatLock, Monitor, debug, onUsage,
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
                    //  User messages sent while the model works: a user message after the tool responses
                    foreach (var x in TakeInjectedMessages(sb.ToString(), link.ToString()))
                        messages.Add(LlamaSharpModel.CreateUserMessage(AppendAttachmentUrls(x.Text, x.ExtraData), x.ExtraData, x.From));
                },
                sb, cancel, MapConversation).ConfigureAwait(false);
            //  Remove tool call messages (user messages sent during the turn stay)
            if (AutoRemoveToolCalls)
            {
                int output = firstMessage;
                var ml = messages.Count;
                for (int i = firstMessage; i < ml; ++i)
                {
                    var m = messages[i];
                    if (m.IsToolCall || m.IsToolResponse)
                        continue;
                    messages[output] = m;
                    ++output;
                }
                if (output < ml)
                    messages.RemoveRange(output, ml - output);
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
                    writer.WriteRawValue(LlamaSharpModel.GetToolJson(x));
                writer.WriteEndArray();
            }
            var sp = SystemPrompt;
            if (!String.IsNullOrEmpty(sp))
                writer.WriteString("system", sp);
            writer.WritePropertyName("messages");
            writer.WriteStartArray();
            foreach (var m in ApiMessages)
            {
                writer.WriteStartObject();
                writer.WriteString("role", m.Role);
                writer.WriteString("content", m.Content);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
    }
}
