using Google.GenAI;
using Google.GenAI.Types;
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
    /// A chat session using the Google (Gemini) generate content API.
    /// The conversation state is kept locally (in ApiMessages) and the full history is sent on every request.
    /// </summary>
    public sealed class GoogleChatSession : AiChatSessionBase
    {
        internal GoogleChatSession(bool isPrivate, Client c, GoogleSessionParams p, IAiToolCache toolCache, String joinAuth, String clearAuth, PerfMonitor monitor, AsyncLock chatLock, IAiMemory memory, bool optimizePrompt)
            : this(isPrivate, c, p, GoogleModels.GetOptions(p.Model), toolCache, joinAuth, clearAuth, monitor, chatLock, memory, optimizePrompt)
        {
        }

        GoogleChatSession(bool isPrivate, Client c, GoogleSessionParams p, GoogleModels.Opt o, IAiToolCache toolCache, String joinAuth, String clearAuth, PerfMonitor monitor, AsyncLock chatLock, IAiMemory memory, bool optimizePrompt)
            : base(isPrivate, p.Model, o.Temp, o.System, o.PTools, toolCache, joinAuth, clearAuth, monitor, chatLock, memory, GoogleAiService.ServiceName + ".svg", optimizePrompt)
        {
            Tracked = new AiConversationMessages<Content>(this, DescribeContent, LabelContent, HideContent);
            Thinking = GoogleModels.GetThinking(o.Thinking, p.Reasoning ?? AiReasoning.Low);
            Tier = GoogleModels.GetTier(p.Tier ?? GoogleServiceTier.Default);
            Client = c;
        }

        readonly Client Client;
        ThinkingConfig Thinking;
        readonly ServiceTier? Tier;

        /// <inheritdoc />
        protected override void ApplyModel(String model, AiReasoning reasoning)
        {
            var o = GoogleModels.GetOptions(model);
            if (model != Model)
                StripThoughts();
            Thinking = GoogleModels.GetThinking(o.Thinking, reasoning);
            SetModel(model, o.Temp, o.System, o.PTools);
        }

        /// <summary>
        /// Remove the thoughts and the thought signatures from the conversation (they are of the model that made them), a signed function call gets the
        /// signature that isn't checked
        /// </summary>
        void StripThoughts()
        {
            var messages = ApiMessages;
            for (int i = 0; i < messages.Count; ++i)
            {
                var m = messages[i];
                var parts = m.Parts;
                if ((parts == null) || !parts.Any(x => (x.Thought ?? false) || (x.ThoughtSignature != null)))
                    continue;
                var keep = new List<Part>(parts.Count);
                foreach (var x in parts)
                {
                    if (x.Thought ?? false)
                        continue;
                    if (x.ThoughtSignature == null)
                        keep.Add(x);
                    else if (x.FunctionCall != null)
                        keep.Add(new Part { FunctionCall = x.FunctionCall, ThoughtSignature = GoogleAiService.DummySignature });
                    else if (!String.IsNullOrEmpty(x.Text))
                        keep.Add(new Part { Text = x.Text });
                }
                if (keep.Count <= 0)
                    keep.Add(new Part { Text = "" });
                var n = new Content { Role = m.Role, Parts = keep };
                Tracked.Moved(m, n);
                messages[i] = n;
            }
        }

        /// <inheritdoc />
        public override AiMessageUsageFlags GetMessageUsageFlags()
        {
            var res = AiMessageUsageFlags.None;
            foreach (var m in ApiMessages)
            {
                res |= AiMessageUsageFlags.Text;
                foreach (var p in m.Parts ?? [])
                {
                    var mime = p.InlineData?.MimeType ?? p.FileData?.MimeType;
                    if ((p.InlineData != null) || (p.FileData != null))
                        res |= AiMessageUsage.FromMime(mime);
                }
            }
            return res;
        }

        /// <summary>
        /// The conversation history (excluding the system prompt), sent on every request.
        /// </summary>
        public readonly List<Content> ApiMessages = new List<Content>();

        #region Conversation messages

        //  Hidden and shown messages change the conversation from the next turn on (HideWithinTurn is false): the thought signatures of a turn's function calls are checked

        readonly AiConversationMessages<Content> Tracked;

        List<Content> MapConversation(List<Content> history, bool newTurn) => Tracked.Map(history, newTurn);

        static String TextOf(IEnumerable<Part> parts)
            => String.Join("\n", parts.Where(x => (!(x.Thought ?? false)) && (!String.IsNullOrEmpty(x.Text))).Select(x => x.Text));

        static String OutputOf(FunctionResponse r)
        {
            var d = r.Response;
            if (d == null)
                return "";
            if ((d.Count == 1) && d.TryGetValue("output", out var o) && (o is String s))
                return s;
            return JsonSerializer.Serialize(d);
        }

        static AiMessageInfo? DescribeContent(Content c)
        {
            var parts = c.Parts ?? new List<Part>();
            if (c.Role == GoogleModels.RoleModel)
            {
                var calls = parts.Where(x => x.FunctionCall != null).Select(x => x.FunctionCall).ToList();
                var text = TextOf(parts);
                if (calls.Count <= 0)
                    return new AiMessageInfo(AiMessageKind.Answer, null, text);
                var callText = String.Join("\n", calls.Select(x => String.Concat(x.Name, " ", JsonSerializer.Serialize(x.Args))));
                return new AiMessageInfo(text.Length > 0 ? AiMessageKind.Answer : AiMessageKind.ToolCall, String.Join(", ", calls.Select(x => x.Name)), text.Length > 0 ? String.Concat(text, "\n", callText) : callText);
            }
            var results = parts.Where(x => x.FunctionResponse != null).Select(x => x.FunctionResponse).ToList();
            if (results.Count > 0)
                return new AiMessageInfo(AiMessageKind.ToolResult, String.Join(", ", results.Select(x => x.Name)), String.Join("\n", results.Select(OutputOf)));
            return new AiMessageInfo(AiMessageKind.User, null, TextOf(parts));
        }

        static Content LabelContent(Content c, long id)
        {
            if (c.Role == GoogleModels.RoleModel)
                return c;
            var parts = c.Parts ?? new List<Part>();
            var label = AiConversationMessage.IdText(id);
            if (parts.Any(x => x.FunctionResponse != null))
                return new Content
                {
                    Role = c.Role,
                    Parts = parts.Select(x =>
                    {
                        var r = x.FunctionResponse;
                        if (r == null)
                            return x;
                        var d = new Dictionary<String, Object>(r.Response ?? new Dictionary<String, Object>());
                        if (d.TryGetValue("output", out var o) && (o is String s))
                            d["output"] = String.Concat(label, " ", s);
                        else
                            d["message"] = label;
                        return new Part { FunctionResponse = new FunctionResponse { Id = r.Id, Name = r.Name, Response = d } };
                    }).ToList(),
                };
            var np = new List<Part>(parts.Count + 1) { new Part { Text = label } };
            np.AddRange(parts);
            return new Content { Role = c.Role, Parts = np };
        }

        static Content HideContent(Content c, long id, String text)
        {
            var parts = c.Parts ?? new List<Part>();
            if (c.Role == GoogleModels.RoleModel)
            {
                //  (the calls keep their ids and names, so that their results still pair)
                var np = new List<Part> { new Part { Text = text } };
                np.AddRange(parts.Where(x => x.FunctionCall != null).Select(x => new Part
                {
                    FunctionCall = new FunctionCall { Id = x.FunctionCall.Id, Name = x.FunctionCall.Name, Args = new Dictionary<String, Object> { { "hidden", text } } },
                }));
                return new Content { Role = c.Role, Parts = np };
            }
            var label = String.Concat(AiConversationMessage.IdText(id), " ", text);
            var results = parts.Where(x => x.FunctionResponse != null).Select(x => x.FunctionResponse).ToList();
            if (results.Count > 0)
                return new Content
                {
                    Role = c.Role,
                    Parts = results.Select(r => new Part { FunctionResponse = new FunctionResponse { Id = r.Id, Name = r.Name, Response = new Dictionary<String, Object> { { "output", label } } } }).ToList(),
                };
            return new Content { Role = c.Role, Parts = [new Part { Text = label }] };
        }

        #endregion//Conversation messages

        GenerateContentConfig CreateConfig()
            => GoogleModels.BuildConfig(GetTools(), HaveTemperature, Temperature, Thinking, Tier, SupportSystemRole ? SystemPrompt : null);

        /// <summary>
        /// The system prompt as the first user message (for models that don't support a system instruction), else null
        /// </summary>
        Content GetPrefix()
        {
            if (SupportSystemRole)
                return null;
            var sp = SystemPrompt;
            return String.IsNullOrEmpty(sp) ? null : GoogleModels.CreateTextContent(GoogleModels.RoleUser, sp);
        }

        /// <summary>
        /// Get a function that builds the config for each request (updating the system prompt from the session)
        /// </summary>
        Func<Task<GenerateContentConfig>> ConfigBuilder(HttpSession session)
            => async () =>
            {
                if (session != null)
                {
                    var p = await BuildSystemPrompt(session).ConfigureAwait(false);
                    if (p != null)
                        SystemPrompt = p;
                }
                return CreateConfig();
            };

        /// <inheritdoc />
        protected override async Task<String> QueryCore(String text, AiDebugMessage debug, Func<String, long, long, Task> onUsage, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Query));
            var history = new List<Content> { GoogleModels.CreateUserContent(text, extraData, null) };
            var sb = new StringBuilder();
            var config = CreateConfig();
            var err = await GoogleModels.Run(Client, Model, () => Task.FromResult(config), GetPrefix(), history,
                calls => AiCalls(calls, null, debug, null, cancel),
                null, Monitor, debug, onUsage, null, null, sb, cancel).ConfigureAwait(false);
            return err ?? sb.ToString();
        }

        /// <inheritdoc />
        protected override async Task<String> CompleteCore(String text, HttpServerRequest request, AiDebugMessage debug, String from, Func<String, long, long, Task> onUsage, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Complete));
            var messages = ApiMessages;
            messages.Add(GoogleModels.CreateUserContent(UserText(text), null, from));
            var sb = new StringBuilder();
            var getConfig = ConfigBuilder(request?.Session);
            var err = await GoogleModels.Run(Client, Model, getConfig, GetPrefix(), messages,
                calls => AiCalls(calls, request, debug, null, cancel),
                (send, undo) => SendRequest(ChatLock, send, undo, cancel), Monitor, debug, onUsage, null, null, sb, cancel, MapConversation).ConfigureAwait(false);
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
            messages.Add(GoogleModels.CreateUserContent(text, extraData, from));
            StringBuilder link = new StringBuilder();
            if (GetTools().Length > 0)
                SetToolContext(request, link, saveFile, saveData);
            int linkLen = link.Length;
            var firstMessage = messages.Count;
            var sb = new StringBuilder();
            var getConfig = ConfigBuilder(request.Session);
            var err = await GoogleModels.Run(Client, Model, getConfig, GetPrefix(), messages,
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
                    //  User messages sent while the model works: a user content after the function responses
                    foreach (var x in TakeInjectedMessages(sb.ToString(), link.ToString()))
                        messages.Add(GoogleModels.CreateUserContent(AppendAttachmentUrls(x.Text, x.ExtraData), x.ExtraData, x.From));
                },
                sb, cancel, MapConversation).ConfigureAwait(false);
            //  Remove tool call messages (model contents with function calls and the user contents with the function responses),
            //  user messages sent during the turn stay
            if (AutoRemoveToolCalls)
            {
                int output = firstMessage;
                var ml = messages.Count;
                for (int i = firstMessage; i < ml; ++i)
                {
                    var m = messages[i];
                    if (m.Role == GoogleModels.RoleModel ? GoogleModels.HaveFunctionCalls(m) : (m.Parts?.Any(x => x.FunctionResponse != null) ?? true))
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
                    JsonSerializer.Serialize(writer, GoogleModels.GetFunction(x));
                writer.WriteEndArray();
            }
            var sp = SystemPrompt;
            if (!String.IsNullOrEmpty(sp))
            {
                writer.WritePropertyName("systemInstruction");
                JsonSerializer.Serialize(writer, GoogleModels.CreateTextContent(null, sp));
            }
            writer.WritePropertyName("messages");
            writer.WriteStartArray();
            foreach (var m in ApiMessages)
                JsonSerializer.Serialize(writer, m);
            writer.WriteEndArray();
        }
    }
}
