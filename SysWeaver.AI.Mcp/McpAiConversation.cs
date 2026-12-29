using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace SysWeaver.AI
{
    /// <summary>
    /// A message of a session's conversation (what the model got and answered)
    /// </summary>
    sealed class McpAiMsg
    {
        /// <summary>
        /// The number of the message in its session (set when it's added)
        /// </summary>
        public long No;
        public McpAiRoles Role;
        public String From;
        public String Text;
        public McpAiFile[] Files;
        public McpAiToolCall[] Calls;
        public String CallId;
        public String Tool;

        /// <summary>
        /// The message for the agent
        /// </summary>
        /// <param name="session">The session id (for the note of a cut text)</param>
        /// <param name="maxChars">The most characters of the text, 0 or less for all</param>
        public McpAiMessage ToMessage(String session, int maxChars) => new McpAiMessage
        {
            Id = No,
            Role = Role.ToString(),
            From = From,
            Text = Cut(Text, session, No, maxChars),
            Files = Files,
            ToolCalls = Calls,
            CallId = CallId,
            Tool = Tool,
        };

        /// <summary>
        /// A text of at most a number of characters, with a note that tells how to read the rest
        /// </summary>
        public static String Cut(String text, String session, long no, int maxChars)
        {
            if ((text == null) || (maxChars <= 0) || (text.Length <= maxChars))
                return text;
            return String.Concat(text.Substring(0, maxChars), "\n… [cut: ", (text.Length - maxChars).ToString(), " more characters, ChatGetText with Session \"", session, "\", Message ", no.ToString(), ", Offset ", maxChars.ToString(), " reads them]");
        }
    }

    /// <summary>
    /// The conversation of a session (a chat, an agent or a query) and what the external agent was given of it: every step brings only what it
    /// hasn't seen (the agent keeps the conversation in its own context), the system prompt and the tools when they changed.
    /// Thread safety: the session's turn adds messages and builds steps (one turn at a time), the MCP tools read it: all under <see cref="Lock"/>.
    /// </summary>
    sealed class McpAiConversation
    {
        public McpAiConversation(String id, McpAiSessionKinds kind, McpAiParams p)
        {
            Id = id;
            Kind = kind;
            MaxAttachments = Math.Max(1, p.MaxAttachments);
            MaxToolDesc = p.MaxToolDescriptionChars;
            MaxToolChars = p.MaxStepToolChars;
            MaxMessageChars = p.MaxMessageChars;
        }

        readonly int MaxToolDesc;
        readonly int MaxToolChars;
        readonly int MaxMessageChars;
        long MessageCounter;

        /// <summary>
        /// The session id, ex: "c1" (unique in the service)
        /// </summary>
        public readonly String Id;

        public readonly Lock Lock = new();

        /// <summary>
        /// What the session is now (a chat becomes an agent's when it's made one)
        /// </summary>
        public McpAiSessionKinds Kind;

        /// <summary>
        /// A short description, ex: "Agent 'webbrowser' of c1"
        /// </summary>
        public String Title;

        /// <summary>
        /// The session that created this one, null if none
        /// </summary>
        public String Parent;

        /// <summary>
        /// A question (<see cref="McpAiSessionKinds.Query"/>): the session whose tool asks it (the one that answers that session never answers the question), null if none
        /// </summary>
        public McpAiConversation Owner;

        int Turns;

        /// <summary>
        /// True while the session works on an answer (it has a step that waits, or its tools run)
        /// </summary>
        public bool InTurn => Volatile.Read(ref Turns) > 0;

        public void BeginTurn() => Interlocked.Increment(ref Turns);

        public void EndTurn() => Interlocked.Decrement(ref Turns);

        /// <summary>
        /// Who got the last step (the mailbox for the agent's main loop, else a <see cref="McpAiHelper"/>), null if none
        /// </summary>
        Object GivenTo;

        /// <summary>
        /// The urls of the files that the one that got the last step opened in this session
        /// </summary>
        readonly HashSet<String> Opened = new(StringComparer.Ordinal);

        /// <summary>
        /// A file of this session was opened (or tried to)
        /// </summary>
        public void SetOpened(String url)
        {
            lock (Lock)
                Opened.Add(url);
        }

        /// <summary>
        /// The pictures of the session's messages that weren't opened yet by the one that got the last step
        /// </summary>
        public String[] NotOpened()
        {
            lock (Lock)
                return History.Where(x => x.Files != null).SelectMany(x => x.Files)
                    .Where(x => (x.Mime?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ?? false) && !Opened.Contains(x.Url)
                        && (!x.Url.StartsWith("file:", StringComparison.Ordinal) || Attachments.ContainsKey(x.Url)))
                    .Select(x => x.Url).Distinct(StringComparer.Ordinal).ToArray();
        }

        readonly List<McpAiMsg> History = new();

        /// <summary>
        /// The messages that the agent has got
        /// </summary>
        readonly HashSet<McpAiMsg> Sent = new(ReferenceEqualityComparer.Instance);

        String SentPrompt;
        String SentToolsKey;
        bool NeedReset = true;
        long StepCounter;

        /// <summary>
        /// The step that waits for an answer, null if none
        /// </summary>
        public McpAiPendingStep Pending;

        public int Count
        {
            get
            {
                lock (Lock)
                    return History.Count;
            }
        }

        public void Add(McpAiMsg m)
        {
            lock (Lock)
            {
                m.No = ++MessageCounter;
                History.Add(m);
            }
        }

        /// <summary>
        /// A part of the text of a message (ChatGetText)
        /// </summary>
        /// <param name="no">The number of the message, 0 for the system prompt</param>
        /// <param name="offset">The first character</param>
        /// <returns>The part, null if there is no such message</returns>
        public McpAiText GetText(long no, int offset)
        {
            String text;
            lock (Lock)
                text = no == 0 ? SentPrompt : History.FirstOrDefault(x => x.No == no)?.Text;
            if (text == null)
                return null;
            var len = text.Length;
            offset = Math.Clamp(offset, 0, len);
            var max = MaxMessageChars > 0 ? MaxMessageChars : len;
            var n = Math.Min(max, len - offset);
            return new McpAiText
            {
                Text = text.Substring(offset, n),
                Offset = offset,
                Length = len,
                Next = offset + n < len ? offset + n : null,
            };
        }

        /// <summary>
        /// Forget the conversation: the next step resets the agent's view of the session
        /// </summary>
        public void Clear()
        {
            lock (Lock)
            {
                History.Clear();
                Sent.Clear();
                SentPrompt = null;
                SentToolsKey = null;
                NeedReset = true;
                Attachments.Clear();
                AttachmentOrder.Clear();
            }
        }

        /// <summary>
        /// Remove the tool calls and their results that were added since a message count (a complete answer, see AutoRemoveToolCalls)
        /// </summary>
        public void RemoveToolCalls(int from)
        {
            lock (Lock)
            {
                var keep = new List<McpAiMsg>();
                for (int i = from; i < History.Count; ++i)
                {
                    var m = History[i];
                    if ((m.Role == McpAiRoles.Tool) || ((m.Role == McpAiRoles.Assistant) && ((m.Calls?.Length ?? 0) > 0) && String.IsNullOrEmpty(m.Text)))
                        continue;
                    keep.Add(m);
                }
                History.RemoveRange(from, History.Count - from);
                History.AddRange(keep);
            }
        }

        public bool HasImages
        {
            get
            {
                lock (Lock)
                    return History.Any(x => x.Files?.Any(f => f.Mime?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ?? false) ?? false);
            }
        }

        #region Attachments

        readonly Dictionary<String, MemoryFile> Attachments = new(StringComparer.Ordinal);
        readonly Queue<String> AttachmentOrder = new();
        readonly int MaxAttachments;
        static long AttachmentCounter;

        /// <summary>
        /// Keep a file that has no url (ex: an image in a query) for ChatGetFile
        /// </summary>
        /// <returns>Its url, "file:{id}"</returns>
        public String AddAttachment(String mime, ReadOnlyMemory<Byte> data, String name)
        {
            var id = "file:" + Id + "-" + Interlocked.Increment(ref AttachmentCounter);
            lock (Lock)
            {
                Attachments[id] = new MemoryFile(String.IsNullOrEmpty(name) ? "file" : name, mime ?? MimeTypeMap.Data, data.Span);
                AttachmentOrder.Enqueue(id);
                while (AttachmentOrder.Count > MaxAttachments)
                    Attachments.Remove(AttachmentOrder.Dequeue());
            }
            return id;
        }

        public MemoryFile GetAttachment(String id)
        {
            lock (Lock)
                return Attachments.TryGetValue(id, out var f) ? f : null;
        }

        #endregion//Attachments

        #region Steps

        /// <summary>
        /// The key of a tool list (changes when a tool is added, removed or changed)
        /// </summary>
        static String ToolsKey(AiToolFunction[] tools)
        {
            var sb = new StringBuilder();
            foreach (var t in tools)
                sb.Append(t.FunctionName).Append('\u001F').Append(t.FunctionDescription?.Length ?? 0).Append('\u001F').Append(t.FunctionParameters?.ToMemory().Length ?? 0).Append('\u001E');
            return sb.ToString();
        }

        public static McpAiToolInfo ToolInfo(AiToolFunction t, int maxDesc)
        {
            var desc = t.FunctionDescription ?? "";
            if ((maxDesc > 0) && (desc.Length > maxDesc))
                desc = desc.Substring(0, maxDesc) + "… (ChatGetTools has the whole description)";
            var p = t.FunctionParameters?.ToString();
            return new McpAiToolInfo
            {
                Name = t.FunctionName,
                Description = desc,
                Parameters = String.IsNullOrWhiteSpace(p) ? null : Minify(p),
            };
        }

        static String Minify(String json)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                return System.Text.Json.JsonSerializer.Serialize(doc.RootElement, MinifyOptions);
            }
            catch
            {
                return json;
            }
        }

        static readonly System.Text.Json.JsonSerializerOptions MinifyOptions = new()
        {
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        /// <summary>
        /// The tool list of a step or a session within <see cref="MaxToolChars"/>: with the parameters if it fits, else without them, then with short descriptions
        /// </summary>
        /// <returns>The tools and a note when something was left out</returns>
        (McpAiToolInfo[] Tools, String Note) ToolList(AiToolFunction[] tools)
        {
            var list = tools.Select(x => ToolInfo(x, MaxToolDesc)).ToArray();
            static int Size(McpAiToolInfo[] l) => l.Sum(x => (x.Name?.Length ?? 0) + (x.Description?.Length ?? 0) + (x.Parameters?.Length ?? 0) + 48);
            if ((MaxToolChars <= 0) || (Size(list) <= MaxToolChars))
                return (list, null);
            foreach (var x in list)
                x.Parameters = null;
            if (Size(list) <= MaxToolChars)
                return (list, "The tools' parameters are left out (the list is long): ChatGetTools gives them (and the whole descriptions), get them for the tools that you call.");
            const int shortDesc = 160;
            list = tools.Select(x => ToolInfo(x, shortDesc)).ToArray();
            foreach (var x in list)
                x.Parameters = null;
            return (list, "The tools' parameters are left out and their descriptions are short (the list is long): ChatGetTools gives them, get them for the tools that you call.");
        }

        /// <summary>
        /// Make the next step: what the agent hasn't got of the conversation, the system prompt and tools if they changed
        /// </summary>
        public McpAiStep BuildStep(String systemPrompt, AiToolFunction[] tools)
        {
            lock (Lock)
            {
                var reset = NeedReset;
                NeedReset = false;
                if (reset)
                    Sent.Clear();
                var toolsKey = ToolsKey(tools);
                var sendTools = reset || !String.Equals(toolsKey, SentToolsKey, StringComparison.Ordinal);
                var sendPrompt = reset || !String.Equals(systemPrompt, SentPrompt, StringComparison.Ordinal);
                SentToolsKey = toolsKey;
                SentPrompt = systemPrompt;
                LastTools = tools;
                var fresh = new List<McpAiMessage>();
                foreach (var m in History)
                    if (Sent.Add(m))
                        fresh.Add(m.ToMessage(Id, MaxMessageChars));
                var (list, note) = sendTools ? ToolList(tools) : (null, null);
                return new McpAiStep
                {
                    StepId = String.Concat(Id, ".", (++StepCounter).ToString()),
                    Session = Id,
                    Kind = Kind.ToString(),
                    Title = Title,
                    Parent = Parent,
                    Reset = reset,
                    SystemPrompt = sendPrompt ? McpAiMsg.Cut(systemPrompt ?? "", Id, 0, MaxMessageChars) : null,
                    Tools = list,
                    New = fresh.ToArray(),
                    Note = sendPrompt ? StepNote(systemPrompt, note) : note,
                };
            }
        }

        /// <summary>
        /// The most characters of the messages of a step that brings a whole session to someone new: with more, the texts of all but the last message are cut shorter
        /// </summary>
        const int MaxWholeChars = 60000;

        /// <summary>
        /// The step for the one that gets it: as it is for the one that got the session's steps before (or the first one), else with the whole session
        /// </summary>
        /// <param name="step">The step that waits (the last one made)</param>
        /// <param name="to">Who gets it (the mailbox for the agent's main loop, else a <see cref="McpAiHelper"/>)</param>
        /// <returns>The step</returns>
        public McpAiStep StepFor(McpAiStep step, Object to)
        {
            lock (Lock)
            {
                var prev = GivenTo;
                GivenTo = to;
                if (!ReferenceEquals(prev, to))
                    Opened.Clear();
                if ((prev == null) || ReferenceEquals(prev, to))
                    return step;
                var max = MaxMessageChars;
                if (max > 0)
                    foreach (var m in new[] { max, max / 4, 2000, 500 })
                    {
                        max = Math.Min(max, m);
                        if (History.SkipLast(1).Sum(x => (long)Math.Min(x.Text?.Length ?? 0, max)) <= MaxWholeChars)
                            break;
                    }
                var (list, note) = ToolList(LastTools);
                var res = step.Clone();
                res.Reset = true;
                res.SystemPrompt = McpAiMsg.Cut(SentPrompt ?? "", Id, 0, MaxMessageChars);
                res.Tools = list;
                res.New = History.Select((x, i) => x.ToMessage(Id, i == History.Count - 1 ? MaxMessageChars : max)).ToArray();
                res.Note = StepNote(SentPrompt, note);
                return res;
            }
        }

        /// <summary>
        /// The note of a step that has the system prompt
        /// </summary>
        String StepNote(String systemPrompt, String note)
            => (MaxMessageChars > 0) && (systemPrompt?.Length > MaxMessageChars)
                ? String.Concat("The system prompt is cut: read the rest with ChatGetText (Message 0, until there is no Next) before you answer, the session's rules are in it.", note == null ? "" : " ", note)
                : note;

        /// <summary>
        /// The tools of the last step, empty before the first
        /// </summary>
        AiToolFunction[] LastTools = [];

        /// <summary>
        /// The tools of the last step (what the agent may call)
        /// </summary>
        public AiToolFunction[] Tools
        {
            get
            {
                lock (Lock)
                    return LastTools;
            }
        }

        /// <summary>
        /// The whole session (for an agent that lost track of it), with the system prompt and the tools of its last step
        /// </summary>
        public McpAiSessionInfo GetInfo()
        {
            lock (Lock)
            {
                //  (the whole session in one tool result: the texts are cut shorter than in a step)
                var max = MaxMessageChars > 0 ? Math.Max(2000, MaxMessageChars / 4) : 0;
                return new McpAiSessionInfo
                {
                    Session = Id,
                    Kind = Kind.ToString(),
                    Title = Title,
                    Parent = Parent,
                    StepId = Pending?.Step.StepId,
                    SystemPrompt = McpAiMsg.Cut(SentPrompt ?? "", Id, 0, MaxMessageChars),
                    Tools = ToolList(LastTools).Tools,
                    Messages = History.Select(x => x.ToMessage(Id, max)).ToArray(),
                };
            }
        }

        public McpAiSessionEntry GetEntry()
        {
            lock (Lock)
                return new McpAiSessionEntry
                {
                    Session = Id,
                    Kind = Kind.ToString(),
                    Title = Title,
                    Parent = Parent,
                    StepId = Pending?.Step.StepId,
                    Messages = History.Count,
                };
        }

        /// <summary>
        /// Write the conversation as json properties (for the chat's "save" command)
        /// </summary>
        public void Write(System.Text.Json.Utf8JsonWriter w)
        {
            lock (Lock)
            {
                w.WritePropertyName("messages");
                System.Text.Json.JsonSerializer.Serialize(w, History.Select(x => x.ToMessage(Id, 0)).ToArray(), WriteOptions);
            }
        }

        static readonly System.Text.Json.JsonSerializerOptions WriteOptions = new()
        {
            IncludeFields = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        };

        #endregion//Steps
    }
}
