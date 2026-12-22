using OpenAI.Chat;
using System;
using System.ClientModel;
using System.ClientModel.Primitives;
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
    /// A chat session using the OpenAI chat completions API
    /// </summary>
    public sealed class OpenAiCompletionsChatSession : AiChatSessionBase, IOpenAiChatSession
    {
        /// <inheritdoc />
        public OpenAiChatApi ChatApi => OpenAiChatApi.Completions;

        internal OpenAiCompletionsChatSession(bool isPrivate, Func<String, ChatClient> clientOf, OpenAiSessionParams p, IAiToolCache toolCache, String joinAuth, String clearAuth, PerfMonitor monitor, AsyncLock chatLock, IAiMemory memory, bool optimizePrompt)
            : this(isPrivate, clientOf, p, OpenAiModels.GetOptions(p.Model), toolCache, joinAuth, clearAuth, monitor, chatLock, memory, optimizePrompt)
        {
        }

        OpenAiCompletionsChatSession(bool isPrivate, Func<String, ChatClient> clientOf, OpenAiSessionParams p, OpenAiModels.Opt o, IAiToolCache toolCache, String joinAuth, String clearAuth, PerfMonitor monitor, AsyncLock chatLock, IAiMemory memory, bool optimizePrompt)
            : base(isPrivate, p.Model, o.Temp, o.System, o.PTools, toolCache, joinAuth, clearAuth, monitor, chatLock, memory, OpenAiService.ServiceName + ".svg", optimizePrompt)
        {
            Tracked = new AiConversationMessages<ChatMessage>(this, DescribeMessage, LabelMessage, HideMessage);
            WantedTier = p.Tier ?? OpenAiServiceTier.Auto;
            ClientOf = clientOf;
            UseOptions(p.Model, o, p.Reasoning ?? AiReasoning.Low);
        }

        #region Options

        /// <summary>
        /// Makes the client of a model (a client only talks to one model)
        /// </summary>
        readonly Func<String, ChatClient> ClientOf;

        ChatClient Client;

        volatile ChatCompletionOptions Options;

#pragma warning disable OPENAI001

        bool CanDisableReasoning;
        ChatReasoningEffortLevel? ReasonigLevel;
        ChatServiceTier? Tier;

        /// <summary>
        /// The tier of the requests to the models that have tiers
        /// </summary>
        readonly OpenAiServiceTier WantedTier;

        /// <summary>
        /// Make the client and the options that depend on the model
        /// </summary>
        void UseOptions(String model, OpenAiModels.Opt o, AiReasoning reasoning)
        {
            CanDisableReasoning = o.CanDisableReasoning;
            //  (default, not null: null is converted to a level by the string conversion of the type)
            ReasonigLevel = o.CanReason ? OpenAiModels.ChatReasoningLevels[(int)o.GetReasoning(reasoning)] : default(ChatReasoningEffortLevel?);
            Tier = o.HaveTiers ? OpenAiModels.ChatTiers[(int)WantedTier] : default(ChatServiceTier?);
            Client = ClientOf(model);
        }

        /// <inheritdoc />
        protected override void ApplyModel(String model, AiReasoning reasoning)
        {
            var o = OpenAiModels.GetOptions(model);
            UseOptions(model, o, reasoning);
            SetModel(model, o.Temp, o.System, o.PTools);
        }

        /// <inheritdoc />
        protected override void OnToolsChanged()
        {
            Options = null;
        }

        ChatCompletionOptions CreateOptions()
        {
            var options = Options;
            if (options != null)
                return options;
            options = OpenAiModels.CreateChatOptions(GetTools(), HaveTemperature, Temperature, CanDisableReasoning, ReasonigLevel, Tier, SupportParallelToolCalls);
            Options = options;
            return options;
        }

#pragma warning restore OPENAI001

        #endregion//Options

        /// <inheritdoc />
        protected override void OnSystemPromptChanged(String prompt)
            => MsgSystemPrompt =
                String.IsNullOrEmpty(prompt)
                ?
                    null
                :
                    (SupportSystemRole
                        ?
                            new SystemChatMessage(prompt)
                        :
                            new UserChatMessage(prompt));

        /// <summary>
        /// The system prompt as an API message (a system message, or a user message if the model has no system role), null if no system prompt is set
        /// </summary>
        public ChatMessage MsgSystemPrompt { get; private set; }

        /// <summary>
        /// The conversation history (excluding the system prompt), sent on every request.
        /// </summary>
        public readonly List<ChatMessage> ApiMessages = new List<ChatMessage>();

        /// <summary>
        /// The messages of a request: the system prompt and the conversation as it is sent (ids inline, hidden messages replaced)
        /// </summary>
        /// <param name="p">The system prompt to set, null to keep the current one</param>
        /// <param name="newTurn">True for the first request of a turn</param>
        List<ChatMessage> EnumMessages(String p, bool newTurn)
        {
            if (p != null)
                SystemPrompt = p;
            var mapped = Tracked.Map(ApiMessages, newTurn);
            var m = MsgSystemPrompt;
            if (m != null)
                mapped.Insert(0, m);
            return mapped;
        }

        #region Conversation messages

        readonly AiConversationMessages<ChatMessage> Tracked;

        /// <inheritdoc />
        protected override bool HideWithinTurn => true;

        static String TextOf(ChatMessageContent c)
            => c == null ? "" : String.Join("\n", c.Where(x => x.Kind == ChatMessageContentPartKind.Text).Select(x => x.Text));

        static String CallsOf(IEnumerable<ChatToolCall> calls)
            => String.Join(", ", calls.Select(x => x.FunctionName));

        static AiMessageInfo? DescribeMessage(ChatMessage x)
        {
            switch (x)
            {
                case UserChatMessage u:
                    return new AiMessageInfo(AiMessageKind.User, null, TextOf(u.Content));
                case AssistantChatMessage a:
                    var calls = a.ToolCalls;
                    var text = TextOf(a.Content);
                    if (calls.Count <= 0)
                        return new AiMessageInfo(AiMessageKind.Answer, null, text);
                    var callText = String.Join("\n", calls.Select(c => String.Concat(c.FunctionName, " ", c.FunctionArguments?.ToString())));
                    return new AiMessageInfo(text.Length > 0 ? AiMessageKind.Answer : AiMessageKind.ToolCall, CallsOf(calls), text.Length > 0 ? String.Concat(text, "\n", callText) : callText);
                case ToolChatMessage t:
                    return new AiMessageInfo(AiMessageKind.ToolResult, null, TextOf(t.Content));
            }
            return null;
        }

        static ChatMessage LabelMessage(ChatMessage x, long id)
        {
            switch (x)
            {
                case UserChatMessage u:
                    var parts = new List<ChatMessageContentPart>(u.Content.Count + 1) { ChatMessageContentPart.CreateTextPart(AiConversationMessage.IdText(id)) };
                    parts.AddRange(u.Content);
                    return new UserChatMessage(parts) { ParticipantName = u.ParticipantName };
                case ToolChatMessage t:
                    return new ToolChatMessage(t.ToolCallId, String.Concat(AiConversationMessage.IdText(id), " ", TextOf(t.Content)));
            }
            return x;
        }

        static ChatMessage HideMessage(ChatMessage x, long id, String text)
        {
            switch (x)
            {
                case UserChatMessage u:
                    return new UserChatMessage(String.Concat(AiConversationMessage.IdText(id), " ", text)) { ParticipantName = u.ParticipantName };
                case AssistantChatMessage a:
                    var calls = a.ToolCalls;
                    if (calls.Count <= 0)
                        return new AssistantChatMessage(text);
                    //  (the calls keep their ids, so that their results still pair)
                    var args = BinaryData.FromString(AiConversationMessage.HiddenArguments(text));
                    return new AssistantChatMessage(calls.Select(c => ChatToolCall.CreateFunctionToolCall(c.Id, c.FunctionName, args)).ToList());
                case ToolChatMessage t:
                    return new ToolChatMessage(t.ToolCallId, String.Concat(AiConversationMessage.IdText(id), " ", text));
            }
            return x;
        }

        #endregion//Conversation messages

        async Task AiCalls(IReadOnlyList<ChatToolCall> tcs, HttpServerRequest request, AiDebugMessage debugMsg, Action<AiToolBatch> onToolCalls, List<ChatMessage> messages, CancellationToken cancel)
        {
            var tcl = tcs.Count;
            if (tcl <= 0)
                return;
            var calls = new AiFunctionCall[tcl];
            for (int i = 0; i < tcl; ++i)
                calls[i] = new AiFunctionCall(tcs[i].FunctionName, tcs[i].FunctionArguments);
            var res = await AiCalls(calls, request, debugMsg, onToolCalls, cancel).ConfigureAwait(false);
            if (messages == null)
                return;
            for (int i = 0; i < tcl; ++i)
                messages.Add(new ToolChatMessage(tcs[i].Id, res[i]));
        }

        /// <summary>
        /// Create a user message
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="extraData">The attachments sent as content, null if none</param>
        /// <param name="from">The name of the user, null if unknown</param>
        /// <returns>The message</returns>
        static UserChatMessage CreateUserMessage(String text, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, String from)
        {
            var um = new UserChatMessage(text);
            if (extraData != null)
                foreach (var x in extraData)
                    um.Content.Add(OpenAiModels.ToChatPart(x.Item1));
            if (!String.IsNullOrEmpty(from))
                um.ParticipantName = from;
            return um;
        }

        /// <inheritdoc />
        protected override async Task<String> QueryCore(String text, AiDebugMessage debug, Func<String, long, long, Task> onUsage, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Query));
            List<ChatMessage> messages = new List<ChatMessage>(2);
            var s = MsgSystemPrompt;
            if (s != null)
                messages.Add(s);
            var um = new UserChatMessage(text);
            if (extraData != null)
                foreach (var x in extraData)
                    um.Content.Add(OpenAiModels.ToChatPart(x.Item1));
            messages.Add(um);
            return await InternalComplete(messages, messages, null, debug, onUsage, false, cancel).ConfigureAwait(false);
        }

        /// <inheritdoc />
        protected override async Task<String> CompleteCore(String text, HttpServerRequest request, AiDebugMessage debug, String from, Func<String, long, long, Task> onUsage, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Complete));
            var messages = ApiMessages;
            var um = new UserChatMessage(UserText(text));
            if (!String.IsNullOrEmpty(from))
                um.ParticipantName = from;
            messages.Add(um);
            return await InternalComplete(null, messages, request, debug, onUsage, true, cancel).ConfigureAwait(false);
        }

        /// <summary>
        /// Run (non-streaming) requests until the model stops calling tools
        /// </summary>
        /// <param name="input">The input messages, if null the system prompt (built from the session) and ApiMessages are used</param>
        /// <param name="messages">The list to add response messages and tool results to</param>
        /// <param name="request">The request (null for queries)</param>
        /// <param name="debug">Optional debug tracking</param>
        /// <param name="onUsage">Optional usage callback</param>
        /// <param name="useLock">True to use the chat lock</param>
        /// <param name="cancel">Stops the run: the request to the model is aborted (an <see cref="OperationCanceledException"/> is thrown)</param>
        async Task<String> InternalComplete(List<ChatMessage> input, List<ChatMessage> messages, HttpServerRequest request, AiDebugMessage debug, Func<String, long, long, Task> onUsage, bool useLock, CancellationToken cancel)
        {
            var options = CreateOptions();
            var session = request?.Session;
            long totalIn = 0;
            long totalOut = 0;
            var model = Model;
            for (bool first = true; ; first = false)
            {
                //  (a stopped run sends no more requests, also after its tool results are added)
                cancel.ThrowIfCancellationRequested();
                IEnumerable<ChatMessage> mm = input;
                if (mm == null)
                    mm = EnumMessages(session == null ? null : await BuildSystemPrompt(session).ConfigureAwait(false), first);
                ClientResult<ChatCompletion> r;
                using (var _b = await ((useLock ? ChatLock : null)?.Lock() ?? AsyncLock.NoLock).ConfigureAwait(false))
                {
                    using var _c = Monitor?.Track(nameof(Client.CompleteChatAsync));
                    r = await Client.CompleteChatAsync(mm, options, cancel).ConfigureAwait(false);
                }
                var v = r.Value;
                var e = v.Refusal;
                var usage = v.Usage;
                if (usage != null)
                {
                    AiUsageScope.AddCached(usage.InputTokenDetails?.CachedTokenCount ?? 0);
                    totalIn += usage.InputTokenCount;
                    totalOut += usage.OutputTokenCount;
                }
                if (!String.IsNullOrEmpty(e))
                {
                    if (onUsage != null)
                        await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
                    throw new Exception("Model refused to complete: " + e);
                }
                var fr = v.FinishReason;
                switch (fr)
                {
                    case ChatFinishReason.Stop:
                        messages.Add(new AssistantChatMessage(r));
                        var sb = new StringBuilder();
                        foreach (var x in v.Content)
                        {
                            switch (x.Kind)
                            {
                                case ChatMessageContentPartKind.Text:
                                    var t = x.Text;
                                    sb.AppendLine(t);
                                    break;
                                case ChatMessageContentPartKind.Image:
                                    break;

                            }
                        }
                        if (onUsage != null)
                            await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
                        return sb.ToString();
                    case ChatFinishReason.ToolCalls:
                        messages.Add(new AssistantChatMessage(r));
                        var tcs = v.ToolCalls;
                        if (tcs != null)
                            await AiCalls(tcs, request, debug, null, messages, cancel).ConfigureAwait(false);
                        break;
                    case ChatFinishReason.Length:
                        if (onUsage != null)
                            await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
                        return AiStopTexts.MaxTokens;

                    case ChatFinishReason.ContentFilter:
                        if (onUsage != null)
                            await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
                        return "Error: Omitted content due to a content filter flag.";

                    case ChatFinishReason.FunctionCall:
                        if (onUsage != null)
                            await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
                        return "Error: Deprecated in favor of tool calls.";
                    default:
                        if (onUsage != null)
                            await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
                        return "Error: " + fr;

                }

            }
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
            messages.Add(CreateUserMessage(AppendAttachmentUrls(text, extraData), extraData, from));
            var options = CreateOptions();
            StringBuilder link = new StringBuilder();
            if (options.Tools.Count > 0)
                SetToolContext(request, link, saveFile, saveData);
            int linkLen = link.Length;
            long totalIn = 0;
            long totalOut = 0;
            StringBuilder sb = new StringBuilder();
            var firstMessage = messages.Count;
            var session = request.Session;
            var client = Client;
            var model = Model;
            for (bool first = true; ; first = false)
            {
                //  (a stopped run sends no more requests, also after its tool results are added)
                cancel.ThrowIfCancellationRequested();
                //  Where the text of this request starts in the text of the whole answer
                var roundStart = sb.Length;
                StringBuilder e = new StringBuilder();
                Dictionary<String, Tuple<int, String>> toolCallIndices = new Dictionary<string, Tuple<int, string>>(StringComparer.Ordinal);
                List<StringBuilder> toolCalls = new List<StringBuilder>();
                var p = await BuildSystemPrompt(session).ConfigureAwait(false);
                var mm = EnumMessages(p, first);
                using (var _ = await (ChatLock?.Lock() ?? AsyncLock.NoLock).ConfigureAwait(false))
                {
                    using var _b = Monitor?.Track(nameof(Client.CompleteChatStreaming));
                    //                    await foreach (var sp in Client.CompleteChatStreamingAsync(mm, options))
                    ChatTokenUsage usage = null;
                    foreach (var sp in client.CompleteChatStreaming(mm, options, cancel))
                    {
                        usage = usage ?? sp.Usage;
                        if (!String.IsNullOrEmpty(sp.RefusalUpdate))
                            e.Append(sp.RefusalUpdate);
                        if (sp.ContentUpdate != null)
                        {
                            bool changed = false;
                            foreach (var x in sp.ContentUpdate)
                            {
                                switch (x.Kind)
                                {
                                    case ChatMessageContentPartKind.Text:
                                        var t = x.Text;
                                        if (!String.IsNullOrEmpty(t))
                                        {
                                            sb.Append(x.Text);
                                            changed = true;
                                        }
                                        break;
                                }
                            }
                            if (changed)
                                await onUpdate(sb.ToString(), link?.ToString()).ConfigureAwait(false);
                        }
                        var tcs = sp.ToolCallUpdates;
                        if (tcs != null)
                        {
                            foreach (var x in tcs)
                            {
                                var tid = x.ToolCallId;
                                var index = x.Index;
                                if (tid != null)
                                {
                                    if (!toolCallIndices.TryGetValue(tid, out var call))
                                    {
                                        call = new Tuple<int, string>(index, x.FunctionName);
                                        toolCallIndices.Add(tid, call);
                                    }
                                }
                                while (index >= toolCalls.Count)
                                    toolCalls.Add(new StringBuilder());



                                if (x.FunctionArgumentsUpdate != null)
                                {
                                    using (var ts = x.FunctionArgumentsUpdate.ToStream())
                                        if (ts.Length <= 0)
                                            continue;
                                    toolCalls[index].Append(x.FunctionArgumentsUpdate.ToString());
                                }
                            }
                        }
                    }

                    if (usage != null)
                    {
                        AiUsageScope.AddCached(usage.InputTokenDetails?.CachedTokenCount ?? 0);
                        totalIn += usage.InputTokenCount;
                        totalOut += usage.OutputTokenCount;
                        if (debug != null)
                        {
                            debug.InputTokenCount += usage.InputTokenCount;
                            debug.OutputTokenCount += usage.OutputTokenCount;
                        }
                    }
                }
                if (e.Length > 0)
                {
                    if (onUsage != null)
                        await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
                    throw new Exception("Model refused to complete: " + e.ToString());
                }
                //  (only the text of this request: the text of the earlier ones is in the conversation already)
                if (sb.Length > roundStart)
                    messages.Add(new AssistantChatMessage(sb.ToString(roundStart, sb.Length - roundStart)));
                var tcl = toolCalls.Count;
                if (tcl <= 0)
                    break;
                ChatToolCall[] newCalls = new ChatToolCall[tcl];
                foreach (var x in toolCallIndices)
                {
                    var val = x.Value;
                    var index = val.Item1;
                    var vb = toolCalls[index];
                    newCalls[index] = ChatToolCall.CreateFunctionToolCall(x.Key, val.Item2, vb.Length > 0 ? BinaryData.FromString(vb.ToString()) : null);
                }
                messages.Add(new AssistantChatMessage(newCalls));
                await AiCalls(newCalls, request, debug, onTools, ApiMessages, cancel).ConfigureAwait(false);
                var newL = link.Length;
                if (newL != linkLen)
                {
                    linkLen = newL;
                    await onUpdate(sb.ToString(), newL > 0 ? link.ToString() : null).ConfigureAwait(false);
                }
                onTools?.Invoke(null);
                //  User messages sent while the model works: a user message after the tool messages
                foreach (var x in TakeInjectedMessages(sb.ToString(), link.ToString()))
                    messages.Add(CreateUserMessage(AppendAttachmentUrls(x.Text, x.ExtraData), x.ExtraData, x.From));
            }
            //  Remove tool call messages (assistant messages with tool calls and the tool messages), user messages sent during the turn stay
            if (AutoRemoveToolCalls)
            {
                int output = firstMessage;
                var ml = messages.Count;
                for (int i = firstMessage; i < ml; ++i)
                {
                    var m = messages[i];
                    if (m is AssistantChatMessage a)
                    {
                        if (a.ToolCalls.Count > 0)
                            continue;
                    }
                    else if (m is not UserChatMessage)
                        continue;
                    messages[output] = m;
                    ++output;
                }
                if (output < ml)
                    messages.RemoveRange(output, ml - output);
            }
            if (onUsage != null)
                await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
            if ((sb.Length > 0) || (link.Length > 0))
                return null;
            return AiStopTexts.NoText;
        }

#pragma warning disable OPENAI001

        /// <inheritdoc />
        public override AiMessageUsageFlags GetMessageUsageFlags()
        {
            var res = AiMessageUsageFlags.None;
            foreach (var m in ApiMessages)
            {
                res |= AiMessageUsageFlags.Text;
                foreach (var p in m.Content)
                {
                    switch (p.Kind)
                    {
                        case ChatMessageContentPartKind.Image:
                            res |= AiMessageUsageFlags.Image;
                            break;
                        case ChatMessageContentPartKind.InputAudio:
                            res |= AiMessageUsageFlags.Audio;
                            break;
                        case ChatMessageContentPartKind.File:
                            res |= AiMessageUsageFlags.Data;
                            break;
                    }
                }
            }
            return res;
        }

#pragma warning restore OPENAI001

        /// <inheritdoc />
        public override void ClearApiMessages()
        {
            ApiMessages.Clear();
            ClearConversation();
        }

        /// <inheritdoc />
        protected override void WriteConversation(Utf8JsonWriter writer)
        {
            var opt = ModelReaderWriterOptions.Json;
            var tools = GetTools();
            if (tools.Length > 0)
            {
                writer.WritePropertyName("tools");
                writer.WriteStartArray();
                foreach (var x in tools)
                    (OpenAiModels.GetChatTool(x) as IJsonModel<ChatTool>).Write(writer, opt);
                writer.WriteEndArray();
            }
            writer.WritePropertyName("messages");
            writer.WriteStartArray();
            var t = MsgSystemPrompt;
            if (t != null)
                (t as IJsonModel<ChatMessage>).Write(writer, opt);
            foreach (IJsonModel<ChatMessage> m in ApiMessages)
                m.Write(writer, opt);
            writer.WriteEndArray();
        }

    }

}
