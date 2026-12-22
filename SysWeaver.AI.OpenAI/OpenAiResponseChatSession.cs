using OpenAI.Responses;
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

#pragma warning disable OPENAI001

    /// <summary>
    /// A chat session using the OpenAI Responses API.
    /// The conversation state is kept locally (in ApiMessages) and the full history is sent on every request (nothing is stored server side).
    /// </summary>
    public sealed class OpenAiResponseChatSession : AiChatSessionBase, IOpenAiChatSession
    {
        /// <inheritdoc />
        public OpenAiChatApi ChatApi => OpenAiChatApi.Responses;

        internal OpenAiResponseChatSession(bool isPrivate, ResponsesClient c, OpenAiSessionParams p, IAiToolCache toolCache, String joinAuth, String clearAuth, PerfMonitor monitor, AsyncLock chatLock, IAiMemory memory, bool optimizePrompt)
            : this(isPrivate, c, p, OpenAiModels.GetOptions(p.Model), toolCache, joinAuth, clearAuth, monitor, chatLock, memory, optimizePrompt)
        {
        }

        OpenAiResponseChatSession(bool isPrivate, ResponsesClient c, OpenAiSessionParams p, OpenAiModels.Opt o, IAiToolCache toolCache, String joinAuth, String clearAuth, PerfMonitor monitor, AsyncLock chatLock, IAiMemory memory, bool optimizePrompt)
            : base(isPrivate, p.Model, o.Temp, o.System, o.PTools, toolCache, joinAuth, clearAuth, monitor, chatLock, memory, OpenAiService.ServiceName + ".svg", optimizePrompt) 
        {
            Tracked = new AiConversationMessages<ResponseItem>(this, DescribeItem, LabelItem, HideItem);
            WantedTier = p.Tier ?? OpenAiServiceTier.Auto;
            UseOptions(o, p.Reasoning ?? AiReasoning.Low);
            if (p.ExtendedPromptCache == true)
                CacheRetention = ResponsePromptCacheRetentionPolicy.Max24Hours;
            Client = c;
        }

        /// <summary>
        /// The prompt_cache_key of every request of this chat: its requests share long prefixes (the system prompt, the tools, the conversation so far),
        /// and requests with the same key go to the same cache, so most of every request after the first is read from the cache
        /// </summary>
        readonly String CacheKey = Guid.NewGuid().ToString("N");

        /// <summary>
        /// The prompt cache retention of this chat's requests, null for the API's default (in memory)
        /// </summary>
        readonly ResponsePromptCacheRetentionPolicy? CacheRetention;

        #region Options

        readonly ResponsesClient Client;
        bool CanReason;
        ResponseReasoningEffortLevel? ReasonigLevel;
        ResponseServiceTier? Tier;

        /// <summary>
        /// The tier of the requests to the models that have tiers
        /// </summary>
        readonly OpenAiServiceTier WantedTier;

        /// <summary>
        /// Make the options that depend on the model
        /// </summary>
        void UseOptions(OpenAiModels.Opt o, AiReasoning reasoning)
        {
            CanReason = o.CanReason;
            //  (default, not null: null is converted to a level by the string conversion of the type)
            ReasonigLevel = o.CanReason ? OpenAiModels.ResponseReasoningLevels[(int)o.GetReasoning(reasoning)] : default(ResponseReasoningEffortLevel?);
            Tier = o.HaveTiers ? OpenAiModels.ResponseTiers[(int)WantedTier] : default(ResponseServiceTier?);
        }

        /// <inheritdoc />
        protected override void ApplyModel(String model, AiReasoning reasoning)
        {
            var o = OpenAiModels.GetOptions(model);
            if (model != Model)
                StripReasoning();
            UseOptions(o, reasoning);
            SetModel(model, o.Temp, o.System, o.PTools);
        }

        /// <summary>
        /// Remove the reasoning items from the conversation (they are encrypted for the model that made them). The API refuses an answer or a call that is
        /// sent without the reasoning it was made with, recognized by its id: they are replaced by copies without an id.
        /// </summary>
        void StripReasoning()
        {
            var messages = ApiMessages;
            messages.RemoveAll(x => x is ReasoningResponseItem);
            for (int i = 0; i < messages.Count; ++i)
            {
                var x = messages[i];
                ResponseItem n = x switch
                {
                    MessageResponseItem m when m.Role == MessageRole.Assistant => ResponseItem.CreateAssistantMessageItem(TextOf(m)),
                    FunctionCallResponseItem f => ResponseItem.CreateFunctionCallItem(f.CallId, f.FunctionName, f.FunctionArguments),
                    _ => x,
                };
                Tracked.Moved(x, n);
                messages[i] = n;
            }
        }

        /// <inheritdoc />
        public override AiMessageUsageFlags GetMessageUsageFlags()
        {
            var res = AiMessageUsageFlags.None;
            foreach (var x in ApiMessages)
            {
                res |= AiMessageUsageFlags.Text;
                if (x is not MessageResponseItem m)
                    continue;
                foreach (var p in m.Content)
                {
                    if (p.Kind == ResponseContentPartKind.InputImage)
                        res |= AiMessageUsageFlags.Image;
                    else if (p.Kind == ResponseContentPartKind.InputFile)
                        res |= AiMessageUsageFlags.Data;
                }
            }
            return res;
        }

        volatile ResponseTool[] ApiTools;

        /// <inheritdoc />
        protected override void OnToolsChanged()
        {
            ApiTools = null;
        }

        ResponseTool[] GetApiTools()
        {
            var t = ApiTools;
            if (t != null)
                return t;
            t = GetTools().Select(OpenAiModels.GetResponseTool).ToArray();
            ApiTools = t;
            return t;
        }

        /// <summary>
        /// Create the options for a request, the options are NOT cached since they contain the input items.
        /// </summary>
        /// <param name="inputItems">The input items to use</param>
        /// <returns></returns>
        CreateResponseOptions CreateOptions(IEnumerable<ResponseItem> inputItems)
        {
            var options = new CreateResponseOptions(Model, inputItems)
            {
                // History is kept locally, so no need to store anything on the server
                StoredOutputEnabled = false,
                ServiceTier = Tier,
                PromptCacheKey = CacheKey,
                PromptCacheRetentionPolicy = CacheRetention,
            };
            if (HaveTemperature)
                options.Temperature = Temperature;
            if (CanReason)
            {
                options.ReasoningOptions = new ResponseReasoningOptions
                {
                    ReasoningEffortLevel = ReasonigLevel,
                };
                // Required to pass reasoning items back when nothing is stored server side
                options.IncludedProperties.Add(IncludedResponseProperty.ReasoningEncryptedContent);
            }
            var tools = GetApiTools();
            if (tools.Length > 0)
            {
                var d = options.Tools;
                foreach (var x in tools)
                    d.Add(x);
                options.ParallelToolCallsEnabled = SupportParallelToolCalls;
            }
            return options;
        }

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
                            ResponseItem.CreateSystemMessageItem(prompt)
                        :
                            ResponseItem.CreateUserMessageItem(prompt));

        /// <summary>
        /// The system prompt as an API item, null if no system prompt is set
        /// </summary>
        public MessageResponseItem MsgSystemPrompt { get; private set; }

        /// <summary>
        /// The conversation history (excluding the system prompt), sent as input items on every request.
        /// </summary>
        public readonly List<ResponseItem> ApiMessages = new List<ResponseItem>();

        #region Conversation messages

        readonly AiConversationMessages<ResponseItem> Tracked;

        /// <inheritdoc />
        protected override bool HideWithinTurn => true;

        static String TextOf(MessageResponseItem m)
            => String.Join("\n", m.Content.Where(x => (x.Kind == ResponseContentPartKind.InputText) || (x.Kind == ResponseContentPartKind.OutputText)).Select(x => x.Text));

        static AiMessageInfo? DescribeItem(ResponseItem x)
        {
            switch (x)
            {
                case MessageResponseItem m:
                    if (m.Role == MessageRole.User)
                        return new AiMessageInfo(AiMessageKind.User, null, TextOf(m));
                    if (m.Role == MessageRole.Assistant)
                        return new AiMessageInfo(AiMessageKind.Answer, null, TextOf(m));
                    return null;
                case FunctionCallResponseItem f:
                    return new AiMessageInfo(AiMessageKind.ToolCall, f.FunctionName, String.Concat(f.FunctionName, " ", f.FunctionArguments?.ToString()));
                case FunctionCallOutputResponseItem o:
                    return new AiMessageInfo(AiMessageKind.ToolResult, null, o.FunctionOutput);
            }
            //  (reasoning items have no id)
            return null;
        }

        static ResponseItem LabelItem(ResponseItem x, long id)
        {
            switch (x)
            {
                case MessageResponseItem m when m.Role == MessageRole.User:
                    var parts = new List<ResponseContentPart>(m.Content.Count + 1) { ResponseContentPart.CreateInputTextPart(AiConversationMessage.IdText(id)) };
                    parts.AddRange(m.Content);
                    return ResponseItem.CreateUserMessageItem(parts);
                case FunctionCallOutputResponseItem o:
                    return ResponseItem.CreateFunctionCallOutputItem(o.CallId, String.Concat(AiConversationMessage.IdText(id), " ", o.FunctionOutput));
            }
            return x;
        }

        static ResponseItem HideItem(ResponseItem x, long id, String text)
        {
            switch (x)
            {
                case MessageResponseItem m when m.Role == MessageRole.User:
                    return ResponseItem.CreateUserMessageItem(String.Concat(AiConversationMessage.IdText(id), " ", text));
                case MessageResponseItem:
                    return ResponseItem.CreateAssistantMessageItem(text);
                case FunctionCallResponseItem f:
                    return ResponseItem.CreateFunctionCallItem(f.CallId, f.FunctionName, BinaryData.FromString(AiConversationMessage.HiddenArguments(text)));
                case FunctionCallOutputResponseItem o:
                    return ResponseItem.CreateFunctionCallOutputItem(o.CallId, String.Concat(AiConversationMessage.IdText(id), " ", text));
            }
            return x;
        }

        #endregion//Conversation messages

        async Task AiCalls(IReadOnlyList<FunctionCallResponseItem> tcs, HttpServerRequest request, AiDebugMessage debugMsg, Action<AiToolBatch> onToolCalls, List<ResponseItem> messages, CancellationToken cancel)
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
                messages.Add(ResponseItem.CreateFunctionCallOutputItem(tcs[i].CallId, res[i]));
        }

        #region Response helpers

        static MessageResponseItem CreateUserMessage(String text, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, String from)
        {
            List<ResponseContentPart> parts = new List<ResponseContentPart>(2 + (extraData?.Count ?? 0));
            //  The responses API have no participant name, so add it as a separate text part
            if (!String.IsNullOrEmpty(from))
                parts.Add(ResponseContentPart.CreateInputTextPart("[Message from: " + from + "]"));
            parts.Add(ResponseContentPart.CreateInputTextPart(text));
            if (extraData != null)
                foreach (var x in extraData)
                    parts.Add(OpenAiModels.ToResponsePart(x.Item1));
            return ResponseItem.CreateUserMessageItem(parts);
        }

        static String GetRefusal(IEnumerable<ResponseItem> items)
        {
            StringBuilder sb = null;
            foreach (var m in items.OfType<MessageResponseItem>())
            {
                foreach (var x in m.Content)
                {
                    if (x.Kind != ResponseContentPartKind.Refusal)
                        continue;
                    var r = x.Refusal;
                    if (String.IsNullOrEmpty(r))
                        continue;
                    sb = sb ?? new StringBuilder();
                    sb.Append(r);
                }
            }
            return sb?.ToString();
        }

        static String GetText(IEnumerable<ResponseItem> items)
        {
            var sb = new StringBuilder();
            foreach (var m in items.OfType<MessageResponseItem>())
            {
                foreach (var x in m.Content)
                {
                    if (x.Kind != ResponseContentPartKind.OutputText)
                        continue;
                    sb.AppendLine(x.Text);
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Returns an error message if the response isn't completed, else null.
        /// </summary>
        static String GetStatusError(ResponseResult v)
        {
            switch (v.Status)
            {
                case null:
                case ResponseStatus.Completed:
                    return null;
                case ResponseStatus.Incomplete:
                    var reason = v.IncompleteStatusDetails?.Reason;
                    if (reason == ResponseIncompleteStatusReason.MaxOutputTokens)
                        return AiStopTexts.MaxTokens;
                    if (reason == ResponseIncompleteStatusReason.ContentFilter)
                        return "Error: Omitted content due to a content filter flag.";
                    return "Error: Incomplete model output: " + reason;
                case ResponseStatus.Failed:
                    var e = v.Error;
                    return e == null ? "Error: Response failed." : String.Concat("Error: ", e.Code.ToString(), " - ", e.Message);
                default:
                    return "Error: " + v.Status;
            }
        }

        #endregion//Response helpers

        /// <summary>
        /// Perform a query (the query is not added to the conversation history)
        /// </summary>
        /// <param name="text">The query text</param>
        /// <param name="debug">An optional obejct used to track tool calls etc</param>
        /// <param name="onUsage">An optional function to call when token in/out usage is changed</param>
        /// <param name="extraData">optional attachements</param>
        /// <param name="cancel">Stops the query</param>
        /// <returns>The Ai response, typically MD encoded text</returns>
        /// <exception cref="Exception"></exception>
        protected override async Task<String> QueryCore(String text, AiDebugMessage debug, Func<String, long, long, Task> onUsage, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Query));
            List<ResponseItem> messages = new List<ResponseItem>(2);
            var s = MsgSystemPrompt;
            if (s != null)
                messages.Add(s);
            messages.Add(CreateUserMessage(text, extraData, null));
            return await InternalComplete(messages, messages, null, debug, onUsage, false, cancel).ConfigureAwait(false);
        }

        /// <summary>
        /// Run requests until the model stops calling tools (non-streaming).
        /// </summary>
        /// <param name="input">The input messages, used when there is no session (null for the conversation)</param>
        /// <param name="messages">The list to add response messages and tool results to</param>
        /// <param name="request">The request (null for queries)</param>
        /// <param name="debug">Optional debug tracking</param>
        /// <param name="onUsage">Optional usage callback</param>
        /// <param name="useLock">True to use the chat lock</param>
        /// <param name="cancel">Stops the run: the request to the model is aborted (an <see cref="OperationCanceledException"/> is thrown)</param>
        async Task<String> InternalComplete(IEnumerable<ResponseItem> input, List<ResponseItem> messages, HttpServerRequest request, AiDebugMessage debug, Func<String, long, long, Task> onUsage, bool useLock, CancellationToken cancel)
        {
            long totalIn = 0;
            long totalOut = 0;
            var model = Model;
            var session = request?.Session;
            for (bool first = true; ; first = false)
            {
                //  (a stopped run sends no more requests, also after its tool results are added)
                cancel.ThrowIfCancellationRequested();
                IEnumerable<ResponseItem> mm = session != null
                    ? EnumMessages(await BuildSystemPrompt(session).ConfigureAwait(false), first)
                    : (input ?? EnumMessages(null, first));
                var options = CreateOptions(mm);
                ClientResult<ResponseResult> r;
                using (var _b = await ((useLock ? ChatLock : null)?.Lock() ?? AsyncLock.NoLock).ConfigureAwait(false))
                {
                    using var _c = Monitor?.Track(nameof(Client.CreateResponseAsync));
                    r = await Client.CreateResponseAsync(options, cancel).ConfigureAwait(false);
                }
                var v = r.Value;
                var usage = v.Usage;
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
                var output = v.OutputItems;
                var e = GetRefusal(output);
                if (!String.IsNullOrEmpty(e))
                {
                    if (onUsage != null)
                        await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
                    throw new Exception("Model refused to complete: " + e);
                }
                var err = GetStatusError(v);
                if (err != null)
                {
                    if (onUsage != null)
                        await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
                    return err;
                }
                messages.AddRange(output);
                var tcs = output.OfType<FunctionCallResponseItem>().ToList();
                if (tcs.Count > 0)
                {
                    await AiCalls(tcs, request, debug, null, messages, cancel).ConfigureAwait(false);
                    continue;
                }
                if (onUsage != null)
                    await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
                return GetText(output);
            }
        }


        /// <summary>
        /// The input items of a request: the system prompt and the conversation as it is sent (ids inline, hidden messages replaced)
        /// </summary>
        /// <param name="p">The system prompt to set, null to keep the current one</param>
        /// <param name="newTurn">True for the first request of a turn</param>
        List<ResponseItem> EnumMessages(String p, bool newTurn)
        {
            if (p != null)
                SystemPrompt = p;
            var items = ApiMessages;
            var hidden = new List<bool>(items.Count);
            var mapped = Tracked.Map(items, newTurn, hidden);
            var res = new List<ResponseItem>(mapped.Count + 1);
            var m = MsgSystemPrompt;
            if (m != null)
                res.Add(m);
            var ml = mapped.Count;
            for (int i = 0; i < ml; ++i)
            {
                //  A reasoning item must be followed by the item it was made for, a hidden item is a new item: leave its reasoning out
                if ((items[i] is ReasoningResponseItem) && (i + 1 < ml) && hidden[i + 1])
                    continue;
                res.Add(mapped[i]);
            }
            return res;
        }


        /// <inheritdoc />
        protected override async Task<String> CompleteCore(String text, HttpServerRequest request, AiDebugMessage debug, String from, Func<String, long, long, Task> onUsage, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Complete));
            var messages = ApiMessages;
            messages.Add(CreateUserMessage(UserText(text), null, from));
            return await InternalComplete(null, messages, request, debug, onUsage, true, cancel).ConfigureAwait(false);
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
            messages.Add(CreateUserMessage(text, extraData, from));
            StringBuilder link = new StringBuilder();
            if (GetApiTools().Length > 0)
                SetToolContext(request, link, saveFile, saveData);
            int linkLen = link.Length;
            long totalIn = 0;
            long totalOut = 0;
            StringBuilder sb = new StringBuilder();
            var firstMessage = messages.Count;
            var session = request.Session;
            var client = Client;
            var model = Model;
            String statusError = null;
            for (bool first = true; ; first = false)
            {
                //  (a stopped run sends no more requests, also after its tool results are added)
                cancel.ThrowIfCancellationRequested();
                StringBuilder e = new StringBuilder();
                SortedDictionary<int, ResponseItem> doneItems = new SortedDictionary<int, ResponseItem>();
                ResponseResult final = null;
                String failed = null;
                var p = await BuildSystemPrompt(session).ConfigureAwait(false);
                var options = CreateOptions(EnumMessages(p, first));
                options.StreamingEnabled = true;
                using (var _ = await (ChatLock?.Lock() ?? AsyncLock.NoLock).ConfigureAwait(false))
                {
                    using var _b = Monitor?.Track(nameof(Client.CreateResponseStreamingAsync));
                    //  (a stopped turn stops the response too, also while the model thinks)
                    await foreach (var sp in (await client.CreateResponseStreamingAsync(options, cancel).ConfigureAwait(false)).ConfigureAwait<StreamingResponseUpdate>(false))
                    {
                        switch (sp)
                        {
                            case StreamingResponseOutputTextDeltaUpdate x:
                                if (!String.IsNullOrEmpty(x.Delta))
                                {
                                    sb.Append(x.Delta);
                                    await onUpdate(sb.ToString(), link?.ToString()).ConfigureAwait(false);
                                }
                                break;
                            case StreamingResponseRefusalDeltaUpdate x:
                                if (!String.IsNullOrEmpty(x.Delta))
                                    e.Append(x.Delta);
                                break;
                            case StreamingResponseOutputItemDoneUpdate x:
                                if (x.Item != null)
                                    doneItems[x.OutputIndex] = x.Item;
                                break;
                            case StreamingResponseCompletedUpdate x:
                                final = x.Response;
                                break;
                            case StreamingResponseIncompleteUpdate x:
                                final = x.Response;
                                break;
                            case StreamingResponseFailedUpdate x:
                                final = x.Response;
                                failed = GetStatusError(x.Response) ?? "Error: Response failed.";
                                break;
                            case StreamingResponseErrorUpdate x:
                                failed = String.Concat("Error: ", x.Code, " - ", x.Message);
                                break;
                        }
                    }

                    var usage = final?.Usage;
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
                if (failed != null)
                {
                    if (onUsage != null)
                        await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
                    throw new Exception(failed);
                }
                IList<ResponseItem> output = final?.OutputItems;
                if ((output == null) || (output.Count <= 0))
                    output = doneItems.Values.ToList();
                messages.AddRange(output);
                var newCalls = output.OfType<FunctionCallResponseItem>().ToList();
                if (newCalls.Count <= 0)
                {
                    if (final != null)
                        statusError = GetStatusError(final);
                    break;
                }
                await AiCalls(newCalls, request, debug, onTools, messages, cancel).ConfigureAwait(false);
                var newL = link.Length;
                if (newL != linkLen)
                {
                    linkLen = newL;
                    await onUpdate(sb.ToString(), newL > 0 ? link.ToString() : null).ConfigureAwait(false);
                }
                onTools?.Invoke(null);
                //  User messages sent while the model works: a user message after the function call outputs
                foreach (var x in TakeInjectedMessages(sb.ToString(), link.ToString()))
                    messages.Add(CreateUserMessage(AppendAttachmentUrls(x.Text, x.ExtraData), x.ExtraData, x.From));
            }
            //  Remove tool call messages (and reasoning items, since they can't be sent without their following item), the user messages
            //  sent during the turn stay (messages too)
            if (AutoRemoveToolCalls)
            {
                int output = firstMessage;
                var ml = messages.Count;
                for (int i = firstMessage; i < ml; ++i)
                {
                    var m = messages[i] as MessageResponseItem;
                    if (m == null)
                        continue;
                    messages[output] = m;
                    ++output;
                }
                if (output < ml)
                    messages.RemoveRange(output, ml - output);
            }
            if (onUsage != null)
                await onUsage(model, totalIn, totalOut).ConfigureAwait(false);
            if (statusError != null)
                return statusError;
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
            var opt = ModelReaderWriterOptions.Json;
            var tools = GetApiTools();
            if (tools.Length > 0)
            {
                writer.WritePropertyName("tools");
                writer.WriteStartArray();
                foreach (IJsonModel<ResponseTool> x in tools)
                    x.Write(writer, opt);
                writer.WriteEndArray();
            }
            writer.WritePropertyName("messages");
            writer.WriteStartArray();
            var t = MsgSystemPrompt;
            if (t != null)
                (t as IJsonModel<ResponseItem>).Write(writer, opt);
            foreach (IJsonModel<ResponseItem> m in ApiMessages)
                m.Write(writer, opt);
            writer.WriteEndArray();
        }
    }

#pragma warning restore OPENAI001

}
