using OpenAI.Chat;
using System;
using System.ClientModel;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{

    /// <summary>
    /// A query session using the OpenAI chat completions API
    /// </summary>
    public class OpenAiQuerySession : AiQuerySessionBase
    {
        /// <summary>
        /// Create a query session
        /// </summary>
        /// <param name="c">The chat client to use</param>
        /// <param name="p">Session parameters (model, reasoning, service tier)</param>
        /// <param name="toolCache">Optional cache for tool results</param>
        /// <param name="monitor">Optional performance monitor</param>
        /// <param name="memory">Optional AI memory</param>
        public OpenAiQuerySession(ChatClient c, OpenAiSessionParams p, IAiToolCache toolCache = null, PerfMonitor monitor = null, IAiMemory memory = null)
            : this(c, p, OpenAiModels.GetOptions(p.Model), toolCache, monitor, memory)
        {
        }

        OpenAiQuerySession(ChatClient c, OpenAiSessionParams p, OpenAiModels.Opt o, IAiToolCache toolCache, PerfMonitor monitor, IAiMemory memory)
            : base(p.Model, o.Temp, o.System, o.PTools, toolCache, monitor, memory)
        {
            CanDisableReasoning = o.CanDisableReasoning;
            if (o.CanReason)
                ReasonigLevel = OpenAiModels.ChatReasoningLevels[(int)o.GetReasoning(p.Reasoning ?? AiReasoning.Low)];
            if (o.HaveTiers)
                Tier = OpenAiModels.ChatTiers[(int)(p.Tier ?? OpenAiServiceTier.Auto)];
            Client = c;
        }

        volatile ChatCompletionOptions Options;

#pragma warning disable OPENAI001

        readonly bool CanDisableReasoning;
        readonly ChatReasoningEffortLevel? ReasonigLevel;
        readonly ChatServiceTier? Tier;

        /// <inheritdoc />
        protected override void OnToolsChanged()
        {
            Options = null;
        }

        /// <summary>
        /// Create the chat completion options for a request (tools, temperature, reasoning level and service tier)
        /// </summary>
        /// <returns>The options</returns>
        protected ChatCompletionOptions CreateOptions()
        {
            var options = Options;
            if (options != null)
                return options;
            options = OpenAiModels.CreateChatOptions(GetTools(), HaveTemperature, Temperature, CanDisableReasoning, ReasonigLevel, Tier, SupportParallelToolCalls);
            Options = options;
            return options;
        }

#pragma warning restore OPENAI001


        /// <summary>
        /// The chat client used by this session
        /// </summary>
        protected readonly ChatClient Client;

        /// <inheritdoc />
        public override String SystemPrompt
        {
            get =>
                MsgSystemPrompt == null ? null : String.Join('\n', MsgSystemPrompt.Content.Select(x => x.Text));
            set =>
                MsgSystemPrompt =
                    String.IsNullOrEmpty(value)
                    ?
                        null
                    :
                        (SupportSystemRole
                            ?
                                new SystemChatMessage(value)
                            :
                                new UserChatMessage(value));
        }

        /// <summary>
        /// The system prompt as an API message (a system message, or a user message if the model has no system role), null if no system prompt is set
        /// </summary>
        public ChatMessage MsgSystemPrompt { get; private set; }

        /// <summary>
        /// Perform a query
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
            List<ChatMessage> messages = new List<ChatMessage>(2);
            var s = MsgSystemPrompt;
            if (s != null)
                messages.Add(s);
            var um = new UserChatMessage(text);
            var haveData = (extraData?.Count ?? 0) > 0;
            if (haveData)
                foreach (var x in extraData)
                    um.Content.Add(OpenAiModels.ToChatPart(x.Item1));
            messages.Add(um);
            var options = CreateOptions();
            long totalIn = 0;
            long totalOut = 0;
            var model = Model;
            for (; ; )
            {
                //  (a stopped run sends no more requests, also after its tool results are added)
                cancel.ThrowIfCancellationRequested();
                ClientResult<ChatCompletion> r;
                using (var _c = Monitor?.Track(nameof(Client.CompleteChatAsync)))
                    r = await Client.CompleteChatAsync(messages, options, cancel).ConfigureAwait(false);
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
                            await AiCalls(tcs, null, debug, null, messages, cancel).ConfigureAwait(false);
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

        /// <summary>
        /// Execute tool calls and add the results to the messages (if supplied)
        /// </summary>
        protected async Task AiCalls(IReadOnlyList<ChatToolCall> tcs, HttpServerRequest request, AiDebugMessage debugMsg, Action<String> onToolCalls, List<ChatMessage> messages, CancellationToken cancel)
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

    }

}
