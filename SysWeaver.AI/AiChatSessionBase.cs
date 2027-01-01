using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Net;

namespace SysWeaver.AI
{

    /// <summary>
    /// API agnostic base class for chat sessions.
    /// Handles menus, commands, appearance, messages, system prompt building etc.
    /// Derived classes implements the actual API calls.
    /// </summary>
    public abstract partial class AiChatSessionBase : AiQuerySessionBase, IAiChatSession
    {

        /// <inheritdoc />
        public event Action<IAiChatSession, String, HttpServerRequest> OnUserMessage;

        /// <inheritdoc />
        public event Action<IAiChatSession, String, HttpServerRequest> OnAiResponseCompleted;

        internal void InvokeOnUserMessageBegin(String body, HttpServerRequest request)
            => OnUserMessage?.Invoke(this, body, request);

        internal void InvokeAiResponseCompleted(String body, HttpServerRequest request)
            => OnAiResponseCompleted?.Invoke(this, body, request);

        /// <inheritdoc />
        public event Action<IAiChatSession, HttpServerRequest> OnCleared;

        internal void InvokeCleared(HttpServerRequest request)
        {
            ClearFileStore();
            ResetCost();
            OnCleared?.Invoke(this, request);
        }

        /// <inheritdoc />
        public String ThinkMessage { get; set; } ="🤔 thinking..";

        /// <summary>
        /// Optional lock used to limit the number of concurrent requests to the API
        /// </summary>
        protected readonly AsyncLock ChatLock;

        /// <summary>
        /// Create a chat session
        /// </summary>
        /// <param name="isPrivate">If true, this chat is user only</param>
        /// <param name="model">The model used</param>
        /// <param name="haveTemperature">True if the model supports setting the temperature</param>
        /// <param name="supportSystemRole">True if the model supports a system prompt (system role)</param>
        /// <param name="supportParallelToolCalls">True if the model supports parallel tool calls, null if unknown</param>
        /// <param name="toolCache">The tool cache</param>
        /// <param name="joinAuth">Comma separated list of required auth tokens</param>
        /// <param name="clearAuth">Auth required to clear the chat session</param>
        /// <param name="monitor">Optional performance monitor</param>
        /// <param name="chatLock">Optional lock used to limit the number of concurrent requests to the API</param>
        /// <param name="memory">Optional memory implementation</param>
        /// <param name="agentIcon">The filename of the agent icon (in the icon root), ex: "openai.svg"</param>
        /// <param name="optimizePrompt">True to minimize the user messages sent to the model (see <see cref="OptimizePrompt"/>)</param>
        protected AiChatSessionBase(bool isPrivate, String model, bool haveTemperature, bool supportSystemRole, bool? supportParallelToolCalls, IAiToolCache toolCache, String joinAuth, String clearAuth, PerfMonitor monitor, AsyncLock chatLock, IAiMemory memory, String agentIcon, bool optimizePrompt)
            : base(model, haveTemperature, supportSystemRole, supportParallelToolCalls, toolCache, monitor, memory)
        {
            IsPrivate = isPrivate;
            OptimizePrompt = optimizePrompt;
            ChatLock = chatLock;
            AgentName = model;
            var iconRoot = AiTools.IconRoot;
            DefaultAgentImageUrl = iconRoot + agentIcon;
            AgentImageUrl = DefaultAgentImageUrl;
            ErrorImageUrl = iconRoot + "error.svg";
            DebugImageUrl = iconRoot + "debug.svg";
            WorkingImageUrl = iconRoot + "working.svg";

            JoinAuth = Authorization.GetRequiredTokens(joinAuth);
            ClearAuth = Authorization.GetRequiredTokens(clearAuth);

            foreach (var x in AiTools.DebugItems)
            {
                var y = x.Clone();
                AddToMenu(true, y, SendFunctionDebug);
            }
            //  Register tools:
            AddCommand("tools", ListTools, null, "List all tools available to the AI");
            AddCommand("tool", HelpTool, "<tool name>", "Get information about a tool");
            //  The model hides and shows messages of its conversation
            var mt = AiMessageTools.Instance;
            AddTool(mt, AiMessageTools.Method_HideMessage, "HideMessage", Monitor, "");
            AddTool(mt, AiMessageTools.Method_ShowMessage, "ShowMessage", Monitor, "");
            AddTool(mt, AiMessageTools.Method_ListMessages, "ListMessages", Monitor, "");
        }


        /// <inheritdoc />
        public String ChatId { get; internal set;  }

        /// <inheritdoc />
        public override string ToString() => ChatId;

        #region Menu

        internal readonly ConcurrentDictionary<String, AiCommand> Commands = new(StringComparer.Ordinal);

        /// <inheritdoc />
        public void AddCommand(String name, Func<String, IAiChatSession, HttpServerRequest, Task<Chat.ChatMessage>> func, String args, String desc, params String[] auths)
        {
            Commands.TryAdd(name, new AiCommand(name, auths, func, args, desc));
        }

        Task<Chat.ChatMessage> ListTools(String args, IAiChatSession s, HttpServerRequest r)
        {
            StringBuilder p = new StringBuilder();
            var infos = new List<Chat.ChatTextInfo>();
            p.AppendLine("Available tools in this session:");
            var session = r.Session;
            var haveDebug = session.IsValid(["debug"]);
            foreach (var x in Tools.OrderBy(x => x.Key))
            {
                var t = x.Value;
                var a = t.Auth;
                if (!haveDebug)
                    if (!session.IsValid(a))
                        continue;
                var icon = t.Icon;
                var name = String.IsNullOrEmpty(icon) ? t.Name : String.Concat(t.Name, " [", icon, "]");
                p.Append("- **").Append(AiTools.MdEscape(name)).Append("**");
                infos.Add(new Chat.ChatTextInfo
                {
                    Text = name,
                    Title = "Tool",
                    Rows =
                    [
                        new("Tool name", t.Name),
                        new("Description", AiToolBatch.CreateInfo(t).Description),
                    ],
                });
                if (haveDebug)
                {
                    if (a != null)
                    {
                        if (a.Count == 0)
                        {
                            p.Append(" *user*");
                        }
                        else
                        {
                            var st = String.Join(String.Join("] [", a), '[', ']');
                            p.Append(" *").Append(AiTools.MdEscape(st)).Append("*");
                        }
                    }
                }
                p.AppendLine();
            }
            return Task.FromResult(new Chat.ChatMessage
            {
                Text = p.ToString(),
                Format = Chat.ChatMessageFormats.MarkDown,
                TextInfos = infos.ToArray(),
            });
        }

        Task<Chat.ChatMessage> HelpTool(String args, IAiChatSession s, HttpServerRequest r)
        {
            if (String.IsNullOrEmpty(args))
                throw new Exception("Expected a tool name as argument!");
            if (!Tools.TryGetValue(args, out var t))
                throw new Exception(args.ToQuoted() + " is an unknown tool!");
            StringBuilder p = new StringBuilder();
            p.Append("## ").Append(AiTools.MdEscape(t.Name));
            var icon = t.Icon;
            if (!String.IsNullOrEmpty(icon))
                p.Append(" [").Append(AiTools.MdEscape(icon)).Append(']');
            p.AppendLine();
            var tt = t.Tool;
            var desc = tt.FunctionDescription;
            if (!String.IsNullOrEmpty(desc))
                p.Append(AiTools.MdEscape(desc)).AppendLine("  ");
            var fp = tt.FunctionParameters?.ToString();
            if (!String.IsNullOrEmpty(fp))
                p.Append(String.Join(AiTools.BeautifyJson(fp), "\n```json\n", "\n```\n"));
            return Task.FromResult(new Chat.ChatMessage
            {
                Text = p.ToString(),
                Format = Chat.ChatMessageFormats.MarkDown,
            });
        }

        /// <inheritdoc />
        public bool TryGetToolCommand(string name, out AiCommand cmd)
        {
            cmd = null;
            if (!Tools.TryGetValue(name, out var tool))
                return false;
            cmd = tool.AsCommand;
            return true;
        }

        long AddOrder;

        /// <inheritdoc />
        public bool AddToMenu(bool toMessageMenu, Chat.ChatMenuItem item, IAiChatSession.SetVarDel setFunc = null, Chat.ChatMenuItem parent = null)
        {
            if (!Values.TryAdd(item.Id, Tuple.Create(Interlocked.Increment(ref AddOrder), item, setFunc, parent, toMessageMenu)))
                return false;
#if DEBUG
            if (item.Children != null)
                throw new Exception("Can't have children! (must call AddToMenu with a parent that was already added instead)");
#endif//DEBUG
            if (parent == null)
                return true;
#if DEBUG
            if (parent == item)
                throw new Exception("Parent can't be same as item!");
            if (!Values.TryGetValue(parent.Id, out var x))
                throw new Exception("Parent not found");
            if (x.Item2 != parent)
                throw new Exception("Parent not found");
#endif//DEBUG
            parent.Children = parent.Children.Push(item);
            return true;
        }

        readonly ConcurrentDictionary<String, Tuple<long, Chat.ChatMenuItem, IAiChatSession.SetVarDel, Chat.ChatMenuItem, bool>> Values = new ConcurrentDictionary<string, Tuple<long, Chat.ChatMenuItem, IAiChatSession.SetVarDel, Chat.ChatMenuItem, bool>>(StringComparer.Ordinal);

        /// <inheritdoc />
        public Task<bool> SetValue(Chat.IChatController c, String providerChatId, Chat.ChatScopes scope, HttpSession session, long messageId, String key, String value)
        {
            if (!Values.TryGetValue(key, out var v))
                throw new Exception("Variable " + key.ToQuoted() + " is unknown!");
            var fn = v.Item3;
            if (fn == null)
                throw new Exception("Variable " + key.ToQuoted() + " is invalid!");
            //  The parsed requirement (null if the requirement is null)
            var ia = v.Item2.GetAuthTokens();
            var a = session.Auth;
            if (a == null)
            {
                if (ia != null)
                    throw new Exception("No authorized to change value " + key.ToQuoted());
            }
            else
            {
                if (!a.IsValid(ia))
                    throw new Exception("No authorized to change value " + key.ToQuoted());
            }
            return fn(c, providerChatId, scope, session, messageId, value);
        }

        Task<bool> SendFunctionDebug(Chat.IChatController c, String providerChatId, Chat.ChatScopes scope, HttpSession session, long messageId, String value)
        {
            //  The reply goes to the asking user only: an anonymous caller (no user to send it to) would have published the debug data of any
            //  message (tool parameters and results) to everyone in the session
            var guid = session?.Auth?.Guid;
            if (String.IsNullOrEmpty(guid))
                throw new Exception("Sign in to see the debug information of a message");
            Chat.ChatMessage m;
            lock (Messages)
            {
                MessageLookup.TryGetValue(messageId, out m);
                //  (a message to another user is not found)
                if ((m == null) || !m.IsFor(guid))
                    throw new Exception("Message #" + messageId + " not found!");
            }
            var val = m.GetData(AiTools.DebugKey) as AiDebugMessage;
            if (val == null)
                throw new Exception("No debug data for message!");
            var message = val.Get();
            if (String.IsNullOrEmpty(message))
                throw new Exception("No debug data for message!");

            m = new Chat.ChatMessage
            {
                Id = NextMsgId(),
                From = AgentName + " debug",
                FromImage = DebugImageUrl,
                Text = message,
                Time = DateTime.UtcNow,
                Lang = "en",
                Format = Chat.ChatMessageFormats.MarkDown,
            };
            m.SetTo(session?.Auth?.Guid);
            c.PostMessage(providerChatId, m, session, scope);
            lock (Messages)
            {
                Messages.Add(m);
                MessageLookup[m.Id] = m;
            }
            return TaskExt.TrueTask;
        }


        /// <inheritdoc />
        public Chat.ChatMenuItem[] GetMenu(HttpSession session, bool isMessage, IReadOnlySet<String> exclude = null)
        {
            exclude = exclude ?? AiTools.EmptyStringSet;
            var v = Values;
            var auth = session.Auth;
            Chat.ChatMenuItem[] chatMenuItems = null;
            void AddRec(ref Chat.ChatMenuItem[] items, Chat.ChatMenuItem item)
            {
                if (exclude.Contains(item.Id))
                    return;
                //  The parsed requirement (null if the requirement is null)
                var ia = item.GetAuthTokens();
                if (auth == null)
                {
                    if (ia != null)
                        return;
                } else
                {
                    if (!auth.IsValid(ia))
                        return;
                }
                var cc = item.Children;
                item = item.Clone(false);
                items = items.Push(item);
                if (cc == null)
                    return;
                foreach (var c in cc)
                    AddRec(ref item.Children, c);
            }
            foreach (var x in v.Where(y => y.Value.Item4 == null).OrderBy(y => y.Value.Item1))
            {
                if (x.Value.Item5 == isMessage)
                    AddRec(ref chatMenuItems, x.Value.Item2);
            }
            return chatMenuItems;
        }

        #endregion//Menu

        #region Appearance

        /// <inheritdoc />
        public bool IsPrivate { get; }


        /// <summary>
        /// Name used for AI response messages
        /// </summary>
        public String AgentName
        {
            get => InternalAgentName;
            set
            {
                if (value.FastEquals(InternalAgentName))
                    return;
                InternalAgentName = value;
                AgentSpeechName = AiTools.FilterSpeechName(value);
            }
        }

        /// <inheritdoc />
        public String AgentSpeechName { get; set; } = "AI";

        String InternalAgentName;

        /// <inheritdoc />
        public String AgentMemoryName
        {
            get => InternalAgentMemoryName;
            set
            {
                value = AiAgentMemory.CheckName(value);
                if (value == InternalAgentMemoryName)
                    return;
                InternalAgentMemoryName = value;
                TurnAgentMemory = null;
                if (value == null)
                    AiAgentMemoryTools.RemoveFrom(this);
                else
                    AiAgentMemoryTools.AddTo(this, Monitor);
            }
        }

        volatile String InternalAgentMemoryName;

        /// <inheritdoc />
        public Func<AiAgentTemplate, String> AgentMemoryFor { get; set; }

        /// <summary>
        /// Name used for error messages
        /// </summary>
        public String ErrorName { get; set; } = "Error";

        /// <summary>
        /// Url to image used for AI response messages
        /// </summary>
        public String AgentImageUrl { get; set; }

        /// <summary>
        /// The image of the provider, <see cref="AgentImageUrl"/> unless the application sets another one
        /// </summary>
        readonly String DefaultAgentImageUrl;

        /// <summary>
        /// Url to image used for error messages
        /// </summary>
        public String ErrorImageUrl { get; set; }

        /// <summary>
        /// Url to image used for debug messages
        /// </summary>
        public String DebugImageUrl { get; set; }


        /// <summary>
        /// If true, speech should be enabled by default
        /// </summary>
        public bool EnableSpeechByDefault { get; set; }

        /// <summary>
        /// If true, the user may input markdown text (client is allowed to send the message with the MarkDown format).
        /// </summary>
        public bool AllowUserMarkDown { get; set; } = true;

        /// <summary>
        /// Allow storing files and links on the server (requires a UserStore).
        /// </summary>
        public bool AllowStore { get; set; } = true;

        /// <summary>
        /// If true, the server supports message translation (to the users language)
        /// </summary>
        public bool CanTranslate { get; set; } = true;

        /// <summary>
        /// If true, enable the menu option to show a user profile
        /// </summary>
        public bool CanShowProfile { get; set; }

        /// <summary>
        /// If true a user may upload files
        /// </summary>
        public bool CanUpload { get; set; } = true;

        /// <summary>
        /// The image to use when the AI is working
        /// </summary>
        public String WorkingImageUrl { get; set; }



        /// <inheritdoc />
        public String[] SpeechNames { get; set; } =
            [
                "{0}",
                "All|-",
            ];

        /// <inheritdoc />
        public Chat.ChatVoice[] Voices { get; set; } = [
                new Chat.ChatVoice
                {
                    Name = "{0}",
                    Language = "en-GB",
                    Pitch = 1.1f,
                    Rate = 1.25f,
                },
                new Chat.ChatVoice
                {
                    Name = "{1}",
                    Language = "en-GB",
                    Rate = 1.25f,
                    Male = true,
                },
            ];

        #endregion//Appearance

        #region System prompt

        /// <summary>
        /// The function used to get the system prompt
        /// </summary>
        public Func<HttpSession, String> GetSystemPrompt { get; set; }

        /// <summary>
        /// Completes the texts of the system prompt before they are used: gets the session of the user and a text (the prompt of <see cref="GetSystemPrompt"/> with the
        /// prompt enhancer, and the list of the agents) and returns the text to use, ex: with the user's values for the variables in it. Null (the default): the texts are used as they are.
        /// The memory section isn't passed (it is text of the user and the AI).
        /// </summary>
        public Func<HttpSession, String, String> ResolvePrompt { get; set; }

        /// <summary>
        /// A text that is added at the end of the system prompt, read again for every request, ex: what all agents of a project have to know (its style, its shared files). It is used as it is.
        /// Null (the default) or an empty text: nothing is added.
        /// </summary>
        public Func<HttpSession, String> Briefing { get; set; }

        /// <summary>
        /// Called when an agent of this chat, or an agent of its agents, gets a query and again when it has answered it (<see cref="AiAgentRun.Ended"/>
        /// is set then), with a request of the user. The agent waits for it. Null for none.
        /// </summary>
        public Func<AiAgentRun, HttpServerRequest, System.Threading.Tasks.Task> OnAgentRun { get; set; }

        /// <summary>
        /// Asked before an agent of this chat starts on a query of its AI, with the id of the agent's template, its enhancer (null for none), the query and the request: the reason why it can't start now
        /// (the AI gets it as the response and the agent isn't asked), null to let it start. Null for none.
        /// </summary>
        public Func<String, String, AiAgentQuery, HttpServerRequest, System.Threading.Tasks.Task<String>> CheckAgentQuery { get; set; }

        /// <summary>
        /// Called when the AI of this chat, or one of its agents (of their agents too), calls a tool and again when the tool is over (<see cref="AiToolRun.Ended"/> is set then, on the same
        /// object), with the request of the call. The call waits for it: be quick. Null for none.
        /// </summary>
        public Func<AiToolRun, HttpServerRequest, System.Threading.Tasks.Task> OnToolRun { get; set; }

        private protected override async Task ReportTool(AiToolRun run, HttpServerRequest request)
        {
            run.Agent = AgentDepth > 0 ? AgentName : null;
            for (var c = this; c != null; c = c.ParentChat)
            {
                if (c.OnToolRun is not { } on)
                    continue;
                try
                {
                    await on(run, request).ConfigureAwait(false);
                }
                catch
                {
                    //  (a record that can't be kept must not stop the work)
                }
            }
        }

        /// <summary>
        /// The prompt enhancer of the chat: its instructions follow the system prompt of <see cref="GetSystemPrompt"/>, null for none.
        /// It may be changed at any time, the next user message uses it.
        /// </summary>
        public AiPromptEnhancer Enhancer { get; set; }

        /// <summary>
        /// The function used to format a user message.
        /// Parameters are: session, user name, the message (with the list of the attachments that aren't images after its text).
        /// </summary>
        public Func<HttpSession, String, String, String> FormatUserMessage { get; set; }

        /// <summary>
        /// Optional check of an answer before it is done, null for none: it gets the request, the answer's text and how many times this turn was sent
        /// back (0 for the first answer). The text for the AI it returns sends the turn back: the AI goes on with it as a message (the user doesn't
        /// see it) and its next answer replaces this one. The text for the user is added to the answer. Both null: the answer is good.
        /// It ends the "I have made it" of a model that didn't. The text for the AI is ignored after <see cref="AnswerChecks"/> times.
        /// </summary>
        public Func<HttpServerRequest, String, int, Task<(String ForAi, String ForUser)>> CheckAnswer { get; set; }

        /// <summary>
        /// How many times <see cref="CheckAnswer"/> can send a turn back, when the chat doesn't say (<see cref="AnswerChecks"/>)
        /// </summary>
        public const int MaxAnswerChecks = 3;

        /// <summary>
        /// How many times <see cref="CheckAnswer"/> can send a turn back. A check that sees whether the AI gets on with long work can allow many, and end it itself.
        /// </summary>
        public int AnswerChecks { get; set; } = MaxAnswerChecks;

        const String MemSection = """
                                  ## MEMORY  
                                  """;



        const String MemHeader =    """

                                    This is a list of all key / value pairs you have previously stored about this user
                                    
                                    | Key | Last used | Short description |
                                    |-----|-----------|-------------------|
                                    """;

        const String MemInstruction =   """
                                        Please store / retrieve whatever you see fit to improve the user experience.  
                                        Make sure to store key information about a user to make the experience more personal.  
                                        Things to store: personal details, recent discussed items and so on.  
                                        Update the memory when something worth keeping comes up, at most once per answer (together with other tool calls: every call sends the whole conversation again).
                                        Consult stored memory when in doubt.  
                                        Use a consistent key naming to avoid unnecessary memory retrieval.  

                                        Memory can be modified using the following tools:  
                                        - AddMemory to add a NEW memory.  
                                        - GetMemory  
                                        - SetMemory to update an EXISTING memory.   
                                        - RemoveMemory  
                                          
                                        The memory stored with key "Global" will be available in the system prompt, keep frequent used, personal memories there.
                                        """;

        const String MemGlobal =    """
                                    ### GLOBAL MEMORY 
                                    This is the content of the global memory for this user:
                                    """;

        const String RestAPI = """
                                    ### REST API  
                                    Tools that have a REST API url in their description can be invoked using a JSON post to that url (response is JSON).  
                                    The url in the tool is relative to the site root, so the site root must be prepended.
                                    Never assume property names, always read the tool descriptions.  
                                    The site root is *[ROOT]*.  
                                    ALWAYS use the full absolute url when invoking any API.  
                                    Make sure to respect the casing of properties.  

                                    Table reference rule:
                                    - Check if API's return a table data reference or a table data.
                                    - A table data reference is temporary: it is only valid for a few minutes, in this conversation. Read its data here with the GetTableData tool.
                                    - Code and pages (anything that is kept) never use table data references or GetTableData: they call an API that answers the data itself (rows). If only an API that answers a reference is known, say so instead of using it.
                                    - When an agent makes code or a page that shows data, tell it which API to call: the absolute url, the request body (an example with the exact property names and values) and the response (the property that holds the rows, the column names and their meaning).

                                    REST request body rule:
                                    - For REST API calls, remove the outer tool-function input wrapper from the request schema.
                                    - Example: if a tool’s input is `{ "queryParams": { ... } }`, POST only `{ ... }`, not `{ "queryParams": { ... } }`.
                                    
                                    Verification before delivery:
                                    - For generated HTML or other code that calls APIs, validate every endpoint path, request-body shape and response property name against the function descriptions and/or an actual successful tool response.  
                                    - ALWAYS call the ValidateRestApiCall tool, to validate your code.  
                                    - Whenever a fix is requested, regenerate the artifact and immediately display the corrected version.  

                                    """;

        /// <summary>
        /// If true, instructions about rest API calling is in the system prompt
        /// </summary>
        public bool IncludeRestApi = true;


        /// <summary>
        /// The memory section of the running turn's prompt and the turn it was made for (see <see cref="GetMemoryPrompt"/>)
        /// </summary>
        volatile Tuple<CancellationToken, String> TurnMemory;

        /// <summary>
        /// The memory section of the system prompt. It is made once a turn: a provider's prompt cache only matches up to the first changed character,
        /// so a prompt that changes between the requests of a turn (a memory the AI just wrote or read) makes the whole conversation after it
        /// cost the full price again. The AI knows what it wrote; the next turn has it in the prompt.
        /// </summary>
        /// <param name="s">The session of the user</param>
        /// <returns>The section, null if the chat has no memory</returns>
        async Task<String> GetMemoryPrompt(HttpSession s)
        {
            var mem = Memory;
            if (mem == null)
                return null;
            var turn = TurnCancel;
            var made = TurnMemory;
            if ((made != null) && turn.CanBeCanceled && (made.Item1 == turn))
                return made.Item2;
            String res;
            var r = await mem.GetMemoryEntries(s).ConfigureAwait(false);
            if ((r?.Length ?? 0) <= 0)
                res = MemSection + "\n" + MemInstruction;
            else
            {
                res = String.Concat(MemSection + "\n" + MemHeader, "\n", String.Join("\n", r.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.MdTableRow)), "\n\n" + MemInstruction);
                var gmem = await mem.GetMemory(s, "Global").ConfigureAwait(false);
                if (!String.IsNullOrEmpty(gmem))
                    res = String.Concat(res, "\n" + MemGlobal, "\n", gmem);
            }
            TurnMemory = Tuple.Create(turn, res);
            return res;
        }

        /// <summary>
        /// The agent memory section of the running turn's prompt and the turn it was made for (as <see cref="TurnMemory"/>)
        /// </summary>
        volatile Tuple<CancellationToken, String> TurnAgentMemory;

        /// <summary>
        /// The section of the system prompt about the agent's own memory (<see cref="AgentMemoryName"/>), made once a turn as <see cref="GetMemoryPrompt"/>
        /// </summary>
        /// <returns>The section, null if the chat has no agent memory</returns>
        async Task<String> GetAgentMemoryPrompt()
        {
            var name = AgentMemoryName;
            if (name == null)
                return null;
            var turn = TurnCancel;
            var made = TurnAgentMemory;
            if ((made != null) && turn.CanBeCanceled && (made.Item1 == turn))
                return made.Item2;
            var res = await AiAgentMemory.Get(name).GetPrompt().ConfigureAwait(false);
            TurnAgentMemory = Tuple.Create(turn, res);
            return res;
        }

        /// <summary>
        /// Build the complete system prompt (user supplied prompt, prompt enhancer, memory and REST API instructions)
        /// </summary>
        /// <param name="s">The http session</param>
        /// <returns>The system prompt</returns>
        protected internal async Task<String> BuildSystemPrompt(HttpSession s)
        {
            var gs = GetSystemPrompt;
            var p = gs == null ? null : gs(s);
            var enhancer = Enhancer?.ToPrompt();
            if (enhancer != null)
                p = String.IsNullOrEmpty(p) ? enhancer : String.Concat(p, "\n\n", enhancer);
            var resolve = ResolvePrompt;
            if ((resolve != null) && (p != null))
                p = resolve(s, p);
            var mem = await GetMemoryPrompt(s).ConfigureAwait(false);
            if (mem != null)
                p = String.IsNullOrEmpty(p) ? mem : String.Concat(p, "\n\n", mem);
            var own = await GetAgentMemoryPrompt().ConfigureAwait(false);
            if (own != null)
                p = String.IsNullOrEmpty(p) ? own : String.Concat(p, "\n\n", own);
            if (IncludeRestApi)
                p = String.Concat(p, "\n\n", RestAPI.Replace("[ROOT]", StringTools.EscapeMD(s.SiteRoot)));
            //  The agents it can create (one line each), last: what to delegate
            var agents = OwnerService?.GetAgentsPrompt(this, s);
            if ((resolve != null) && (agents != null))
                agents = resolve(s, agents);
            if (agents != null)
                p = String.IsNullOrEmpty(p) ? agents : String.Concat(p, "\n\n", agents);
            //  (it can change during the chat: at the end, so that a change keeps what is cached before it)
            var briefing = Briefing?.Invoke(s);
            if (!String.IsNullOrEmpty(briefing))
                p = String.IsNullOrEmpty(p) ? briefing : String.Concat(p, "\n\n", briefing);
            return p;
        }

        #endregion//System prompt

        #region Chat

        /// <inheritdoc />
        public AsyncLock ChatQueryLock { get; } = new AsyncLock();

        /// <summary>
        /// Add a user message to the conversation and get the AI response (tools are executed as needed).
        /// </summary>
        /// <param name="text">The user message</param>
        /// <param name="request">The request</param>
        /// <param name="debug">An optional obejct used to track tool calls etc</param>
        /// <param name="from">Optional name of the user</param>
        /// <param name="onUsage">An optional function to call when token in/out usage is changed</param>
        /// <param name="cancel">Stops the response (as does <see cref="AiQuerySessionBase.CancelTurn"/> while a turn runs): the request to the AI is aborted, no more tools are started,
        /// and an <see cref="OperationCanceledException"/> is thrown</param>
        /// <returns>The AI response</returns>
        public async Task<String> Complete(String text, HttpServerRequest request, AiDebugMessage debug = null, String from = null, Func<String, long, long, Task> onUsage = null, CancellationToken cancel = default)
        {
            using var linked = LinkTurn(cancel, out var token);
            SetTurnUser(request?.Session);
            return await CompleteCore(text, request, debug, from, onUsage, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Add a user message to the conversation and get the AI response, the API specific part of <see cref="Complete"/>
        /// </summary>
        /// <param name="text">The user message</param>
        /// <param name="request">The request</param>
        /// <param name="debug">An optional obejct used to track tool calls etc</param>
        /// <param name="from">Optional name of the user</param>
        /// <param name="onUsage">An optional function to call when token in/out usage is changed</param>
        /// <param name="cancel">Stops the response (the caller's token and the turn's): pass it to the request to the AI and to <see cref="AiQuerySessionBase.AiCalls"/></param>
        /// <returns>The AI response</returns>
        protected abstract Task<String> CompleteCore(String text, HttpServerRequest request, AiDebugMessage debug, String from, Func<String, long, long, Task> onUsage, CancellationToken cancel);

        /// <summary>
        /// Add a user message to the conversation and stream the AI response (tools are executed as needed).
        /// </summary>
        /// <param name="text">The user message</param>
        /// <param name="extraData">Optional attachments</param>
        /// <param name="request">The request</param>
        /// <param name="onUpdate">Called with the accumulated text and links whenever they change</param>
        /// <param name="saveFile">Function used by tools to save a file (mime type, data, file name), returns the url</param>
        /// <param name="saveData">Function used by tools to save data, returns the url</param>
        /// <param name="onTools">Optional callback with the tools being called (icons and calls): called again with the same instance when a call of the batch starts or ends (from any thread), null when the batch ends</param>
        /// <param name="debug">An optional obejct used to track tool calls etc</param>
        /// <param name="from">Optional name of the user</param>
        /// <param name="onUsage">An optional function to call when token in/out usage is changed</param>
        /// <param name="cancel">Stops the response (as does <see cref="AiQuerySessionBase.CancelTurn"/> while a turn runs): the request to the AI is aborted, no more tools are started,
        /// and an <see cref="OperationCanceledException"/> is thrown</param>
        /// <returns>null if successful, else an error message</returns>
        public async Task<String> CompleteUpdate(String text,
            IReadOnlyList<ValueTuple<AiContentPart, String>> extraData,
            HttpServerRequest request,
            Func<String, String, Task> onUpdate,
            Func<String, String, String, String> saveFile,
            Func<Object, String> saveData,
            Action<AiToolBatch> onTools,
            AiDebugMessage debug,
            String from,
            Func<String, long, long, Task> onUsage,
            CancellationToken cancel = default
            )
        {
            using var linked = LinkTurn(cancel, out var token);
            SetTurnUser(request?.Session);
            return await CompleteUpdateCore(text, extraData, request, onUpdate, saveFile, saveData, onTools, debug, from, onUsage, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Add a user message to the conversation and stream the AI response, the API specific part of <see cref="CompleteUpdate"/>
        /// </summary>
        /// <param name="text">The user message</param>
        /// <param name="extraData">Optional attachments</param>
        /// <param name="request">The request</param>
        /// <param name="onUpdate">Called with the accumulated text and links whenever they change</param>
        /// <param name="saveFile">Function used by tools to save a file (mime type, data, file name), returns the url</param>
        /// <param name="saveData">Function used by tools to save data, returns the url</param>
        /// <param name="onTools">Optional callback with the tools being called (icons and calls): called again with the same instance when a call of the batch starts or ends (from any thread), null when the batch ends</param>
        /// <param name="debug">An optional obejct used to track tool calls etc</param>
        /// <param name="from">Optional name of the user</param>
        /// <param name="onUsage">An optional function to call when token in/out usage is changed</param>
        /// <param name="cancel">Stops the response (the caller's token and the turn's): pass it to the request to the AI and to <see cref="AiQuerySessionBase.AiCalls"/></param>
        /// <returns>null if successful, else an error message</returns>
        protected abstract Task<String> CompleteUpdateCore(String text,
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
            );

        /// <summary>
        /// Clear the conversation history sent to the API
        /// </summary>
        public abstract void ClearApiMessages();

        /// <summary>
        /// Write the tools and messages (including the system prompt) as json properties (the containing object is written by the caller).
        /// </summary>
        /// <param name="writer">The writer to use</param>
        protected abstract void WriteConversation(Utf8JsonWriter writer);

        /// <summary>
        /// Set the tool context of a request (used by tools to add links, files, data etc to the response message).
        /// </summary>
        /// <param name="request">The request</param>
        /// <param name="link">Links added by tools are appended here (separated by ';')</param>
        /// <param name="saveFile">Function used to save a file (mime, data, filename) returns an url</param>
        /// <param name="saveData">Function used to save some data, returns an id</param>
        protected void SetToolContext(HttpServerRequest request, StringBuilder link, Func<String, String, String, String> saveFile, Func<Object, String> saveData)
        {
            if (request != null)
                request.Properties[OpenAiToolExt.RequestAiToolContext] = new AiToolContext(this, link, saveFile, saveData, request);
        }

        /// <summary>
        /// Append the urls of any attachments to the user message text (so that the AI can refer to them)
        /// </summary>
        /// <param name="text">The user message</param>
        /// <param name="extraData">The attachments</param>
        /// <returns>The text to send to the AI</returns>
        protected static String AppendAttachmentUrls(String text, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData)
        {
            if ((extraData?.Count ?? 0) <= 0)
                return text;
            return String.Concat(text, "\n\n\nThe supplied content can be accessed using the following URL's:\n * ", String.Join("\n * ", extraData.Select(x => StringTools.EscapeMD(x.Item2).ToQuoted())));
        }

        /// <inheritdoc />
        public bool AutoRemoveToolCalls { get; set; }

        /// <inheritdoc />
        public bool OptimizePrompt { get; set; }

        /// <summary>
        /// The text of a user message as it is sent to the model: minimized when <see cref="OptimizePrompt"/> is set (<see cref="AiTools.MinimizePrompt(string)"/>)
        /// </summary>
        /// <param name="text">The text the user wrote</param>
        /// <returns>The text to send</returns>
        public String UserText(String text) => OptimizePrompt ? AiTools.MinimizePrompt(text) : text;

        #endregion//Chat

        #region User messages while answering

        /// <summary>
        /// Starts the text of a user message that the model gets during an answer (with the results of its tool calls)
        /// </summary>
        public const String InjectedPrefix = "(The user sent this message while you were working, take it into account before you go on.)\n\n";

        /// <summary>
        /// Guards the waiting user messages and the state of the running answer
        /// </summary>
        readonly Object InputLock = new Object();

        /// <summary>
        /// The user messages that wait for the running answer, in the order they were sent
        /// </summary>
        readonly List<AiPendingUserMessage> PendingInput = new List<AiPendingUserMessage>();

        /// <summary>
        /// True while a chat service answers user messages in this chat (from <see cref="QueueOrStartAnswer"/> to the <see cref="EndAnswerTurn"/> that hands nothing on)
        /// </summary>
        bool AnswerRunning;

        /// <summary>
        /// Who the running turn answers (see <see cref="AiPendingUserMessage.Owner"/>), only their messages are added to it
        /// </summary>
        Object AnswerOwner;

        /// <summary>
        /// Called by <see cref="TakeInjectedMessages"/> with the messages the model gets (and the answer text and links so far), null when no turn takes messages
        /// </summary>
        Action<IReadOnlyList<AiPendingUserMessage>, String, String> InputTaken;

        /// <summary>
        /// Completed while a message of the running turn's owner waits (see <see cref="UserInputPending"/>)
        /// </summary>
        TaskCompletionSource InputSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Complete or reset <see cref="InputSignal"/> (call with <see cref="InputLock"/> held)
        /// </summary>
        void UpdateInputSignal()
        {
            var has = false;
            if (InputTaken != null)
            {
                var owner = AnswerOwner;
                foreach (var x in PendingInput)
                    if (Equals(x.Owner, owner))
                    {
                        has = true;
                        break;
                    }
            }
            if (has)
                InputSignal.TrySetResult();
            else if (InputSignal.Task.IsCompleted)
                InputSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>
        /// A task that completes while a user message waits for the running answer: the model gets it with the results of its next tool calls.
        /// A tool that waits for something (ex: GetAgentResponse) should return early when it completes, so that the model gets the message sooner.
        /// Get it again after it completed (it is replaced once the message is taken).
        /// </summary>
        public Task UserInputPending
        {
            get
            {
                lock (InputLock)
                    return InputSignal.Task;
            }
        }

        /// <summary>
        /// When the user wrote last, default for never
        /// </summary>
        internal DateTime LastUserMessage { get; private set; }

        /// <summary>
        /// Start answering a user message, or queue it if an answer runs (it is then added to that answer, or starts the next one).
        /// </summary>
        /// <param name="message">The message</param>
        /// <returns>True if the caller must answer the message (call <see cref="BeginAnswerTurn"/>, run the turn and end it with <see cref="EndAnswerTurn"/>),
        /// false if it waits: <see cref="AiPendingUserMessage.Result"/> tells what happened to it</returns>
        internal bool QueueOrStartAnswer(AiPendingUserMessage message)
        {
            lock (InputLock)
            {
                LastUserMessage = DateTime.UtcNow;
                if (Disposed)
                {
                    message.SetResult(AiPendingResults.Dropped);
                    return false;
                }
                if (!AnswerRunning)
                {
                    AnswerRunning = true;
                    return true;
                }
                PendingInput.Add(message);
                UpdateInputSignal();
                return false;
            }
        }

        /// <summary>
        /// A turn starts: the waiting messages of its owner are added to it (see <see cref="TakeInjectedMessages"/>)
        /// </summary>
        /// <param name="owner">Who the turn answers (see <see cref="AiPendingUserMessage.Owner"/>)</param>
        /// <param name="taken">Called with the messages the model gets, before it gets them, and the answer text and links so far (the raw text of the provider)</param>
        internal void BeginAnswerTurn(Object owner, Action<IReadOnlyList<AiPendingUserMessage>, String, String> taken)
        {
            lock (InputLock)
            {
                AnswerOwner = owner;
                InputTaken = taken;
                UpdateInputSignal();
            }
        }

        /// <summary>
        /// A turn ended: the first waiting message (if any) starts the next turn, its sender gets <see cref="AiPendingResults.Answer"/> and must run it
        /// </summary>
        internal void EndAnswerTurn()
        {
            lock (InputLock)
            {
                InputTaken = null;
                AnswerOwner = null;
                if (PendingInput.Count > 0)
                {
                    //  (the answer stays running: the sender of the message runs it)
                    var next = PendingInput[0];
                    PendingInput.RemoveAt(0);
                    next.SetResult(AiPendingResults.Answer);
                }
                else
                    AnswerRunning = false;
                UpdateInputSignal();
            }
        }

        /// <summary>
        /// Drop the waiting user messages (the chat is cleared or disposed): their senders get <see cref="AiPendingResults.Dropped"/>
        /// </summary>
        internal void DropPendingInput()
        {
            AiPendingUserMessage[] dropped;
            lock (InputLock)
            {
                dropped = PendingInput.ToArray();
                PendingInput.Clear();
                UpdateInputSignal();
            }
            foreach (var x in dropped)
                x.SetResult(AiPendingResults.Dropped);
        }

        /// <summary>
        /// Take the user messages that wait for the running answer, call between two requests of a turn: after the tool results are added to the conversation,
        /// before the next request. Add each returned message to the conversation as a user message (after the tool results).
        /// Only the messages of the user that the turn answers are taken, and none once the turn is stopped.
        /// </summary>
        /// <param name="text">The text of the answer so far (all of it, as passed to onUpdate)</param>
        /// <param name="link">The links of the answer so far (all of them, as passed to onUpdate)</param>
        /// <returns>The messages to add (empty if none), each text starts with <see cref="InjectedPrefix"/></returns>
        protected IReadOnlyList<AiInjectedMessage> TakeInjectedMessages(String text, String link)
        {
            List<AiPendingUserMessage> taken = null;
            Action<IReadOnlyList<AiPendingUserMessage>, String, String> handler;
            lock (InputLock)
            {
                handler = InputTaken;
                if ((handler == null) || (PendingInput.Count <= 0) || TurnCancel.IsCancellationRequested)
                    return [];
                var owner = AnswerOwner;
                for (int i = 0; i < PendingInput.Count;)
                {
                    var x = PendingInput[i];
                    if (!Equals(x.Owner, owner))
                    {
                        ++i;
                        continue;
                    }
                    (taken ??= new List<AiPendingUserMessage>()).Add(x);
                    PendingInput.RemoveAt(i);
                }
                if (taken == null)
                    return [];
                UpdateInputSignal();
            }
            try
            {
                handler(taken, text, link);
            }
            finally
            {
                foreach (var x in taken)
                    x.SetResult(AiPendingResults.Delivered);
            }
            return taken.Select(x => new AiInjectedMessage(InjectedPrefix + x.Text, x.ExtraData, x.From)).ToArray();
        }

        #endregion//User messages while answering

        #region Conversation messages

        long ConversationIdCounter;

        /// <summary>
        /// Allocate the id of a conversation message
        /// </summary>
        internal long NextConversationId() => Interlocked.Increment(ref ConversationIdCounter);

        volatile AiConversationMessage[] Conversation = [];

        /// <summary>
        /// The messages of the conversation as the model last got them (its last request), in order.
        /// The model hides and shows them with the HideMessage and ShowMessage tools.
        /// </summary>
        public IReadOnlyList<AiConversationMessage> ConversationMessages => Conversation;

        internal void SetConversation(List<AiConversationMessage> messages)
        {
            Conversation = messages.ToArray();
            LastRequestTicks = DateTime.UtcNow.Ticks;
        }

        long LastRequestTicks;

        /// <summary>
        /// True to hide the large old tool results when a new user message comes, when that costs less than sending them again (see <see cref="HideOldResults"/>)
        /// </summary>
        public bool HidesOldResults = true;

        /// <summary>
        /// The least characters of a tool result that is hidden when it's old
        /// </summary>
        const int OldResultChars = 4000;

        /// <summary>
        /// The last messages of the conversation, which are never hidden
        /// </summary>
        const int KeptMessages = 20;

        /// <summary>
        /// How long an AI service keeps a conversation in its prompt cache after a request (the shortest of the services)
        /// </summary>
        static readonly TimeSpan PromptCacheTime = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Hide the large tool results that are far back in the conversation. Called before the first request of a turn only. A change makes the
        /// service read what follows it at full price once (about 10 times the cached price), so it's done when the cache is gone anyway, or when
        /// what is hidden is at least half of what follows (it then pays off within a turn of 20 requests).
        /// </summary>
        internal void HideOldResults()
        {
            var c = Conversation;
            var end = c.Length - KeptMessages;
            if (!HidesOldResults || (end <= 0))
                return;
            var first = -1;
            long hidden = 0, after = 0;
            bool Old(int i) => (i < end) && (c[i].Kind == AiMessageKind.ToolResult) && (c[i].Hide == null) && !c[i].Wanted && (c[i].Body.Length >= OldResultChars);
            for (int i = 0; i < c.Length; ++i)
            {
                if (Old(i))
                {
                    if (first < 0)
                        first = i;
                    hidden += c[i].Body.Length;
                }
                else if (first >= 0)
                    after += c[i].Hide?.Length ?? c[i].Body.Length;
            }
            if (first < 0)
                return;
            var cached = (DateTime.UtcNow.Ticks - LastRequestTicks) < PromptCacheTime.Ticks;
            if (cached && (hidden * 2 < after))
                return;
            for (int i = first; i < end; ++i)
                if (Old(i))
                    c[i].Hide = String.Concat("an old result", c[i].Tool == null ? "" : " of " + c[i].Tool, ", ", c[i].Body.Length.ToString(), " characters (ShowMessage gets it back)");
        }

        /// <summary>
        /// Forget the conversation messages (call when the API messages are cleared)
        /// </summary>
        protected void ClearConversation() => Conversation = [];

        /// <summary>
        /// True if a hidden or shown message changes the next request of the running turn, false if it changes the requests from the next user message on.
        /// APIs that validate the model's thinking against the conversation so far (signed thinking) must not change it within a turn.
        /// </summary>
        protected internal virtual bool HideWithinTurn => false;

        #endregion//Conversation messages

        #region Chat messages

        /// <inheritdoc />
        public IReadOnlyList<String> JoinAuth { get; }

        /// <inheritdoc />
        public IReadOnlyList<String> ClearAuth { get; }

        /// <inheritdoc />
        public List<Chat.ChatMessage> Messages { get; } = new List<Chat.ChatMessage>();

        /// <inheritdoc />
        public Dictionary<long, Chat.ChatMessage> MessageLookup { get; } = new Dictionary<long, Chat.ChatMessage>();

        long InternalMsgId;

        /// <inheritdoc />
        public long MsgId => Interlocked.Read(ref InternalMsgId);

        /// <summary>
        /// Get the next (new) message id
        /// </summary>
        /// <returns>The new message id</returns>
        public long NextMsgId() => Interlocked.Increment(ref InternalMsgId);

        #endregion//Chat messages

        #region Properties

        ConcurrentDictionary<String, Object> Props = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);

        internal void SetProperty<T>(String key, T value) => Props[key] = value;

        internal bool TryGetProperty<T>(String key, out T value)
        {
            if (!Props.TryGetValue(key, out var x))
            {
                value = default;
                return false;
            }
            value = (T)x;
            return true;
        }

        internal bool TryRemoveProperty<T>(String key, out T value)
        {
            if (!Props.TryRemove(key, out var x))
            {
                value = default;
                return false;
            }
            value = (T)x;
            return true;
        }

        #endregion//Properties

        #region Agents

        /// <summary>
        /// The agent templates of this chat (in addition to the templates of the AI service)
        /// </summary>
        internal AiAgentTemplates AgentTemplates { get; private set; } = new AiAgentTemplates();

        /// <summary>
        /// The ids of the AI service's agent templates that this chat can't use (<see cref="RemoveAgentTemplate(String)"/>)
        /// </summary>
        ConcurrentDictionary<String, Byte> HiddenTemplateIds = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The agent types whose templates of the AI service this chat can't use (<see cref="RemoveAgentTemplate{T}"/>)
        /// </summary>
        ConcurrentDictionary<Type, Byte> HiddenTemplateTypes = new();

        /// <summary>
        /// True if this chat can't use a template of the AI service (it was removed from the chat)
        /// </summary>
        /// <param name="entry">The template of the AI service</param>
        internal bool IsHidden(AiAgentTemplates.Entry entry)
            => HiddenTemplateIds.ContainsKey(entry.Template.Id) || HiddenTemplateTypes.ContainsKey(entry.Type);

        /// <summary>
        /// The open agents that this chat created
        /// </summary>
        internal readonly AiAgentList Agents = new AiAgentList();

        /// <summary>
        /// The chats of the agents that work on a query now, those of agents of agents too, with the ids of their chats (<see cref="AiAgentRun.ChatId"/>)
        /// </summary>
        /// <returns>The chat id and the chat of each</returns>
        public IEnumerable<(String ChatId, AiChatSessionBase Chat)> GetWorkingAgents()
            => Agents.All.Where(x => x.IsRunning).SelectMany(x => x.Session.GetWorkingAgents().Prepend((x.ChatId, x.Session)));

        /// <summary>
        /// How many more agents the chat can have open at the same time (<see cref="AiServiceParams.MaxAgentsPerChat"/>)
        /// </summary>
        public int FreeAgents => Math.Max(0, (OwnerService?.MaxAgentsPerChat ?? 0) - Agents.Count);

        /// <summary>
        /// Have a new agent of the chat answer one query, without the chat's AI (<see cref="AiServiceBase.AskNewAgent"/>)
        /// </summary>
        /// <param name="options">The agent</param>
        /// <param name="query">The query (its AgentId and Wait aren't used)</param>
        /// <param name="request">A request of the user</param>
        /// <returns>The answer</returns>
        public Task<AiAgentResponse> AskNewAgent(AiAgentOptions options, AiAgentQuery query, HttpServerRequest request)
            => (OwnerService ?? throw new InvalidOperationException("The chat has no AI service")).AskNewAgent(this, options, query, request);

        /// <summary>
        /// 0 for a chat, 1 for the chat of an agent, 2 for the chat of an agent created by an agent ...
        /// </summary>
        public int AgentDepth { get; internal set; }

        /// <summary>
        /// The chat whose agent this chat is (the chat that created the agent), null for a chat that isn't an agent's
        /// </summary>
        public AiChatSessionBase ParentChat { get; internal set; }

        /// <summary>
        /// How long a request of this chat, its agents and its tools may wait for the AI provider (a usage limit, no credit, no connection ...), null for
        /// the patience of the AI service (<see cref="AiServiceParams.LimitPatienceSeconds"/>). For work that goes on without the user, see <see cref="AiBackoff"/>.
        /// </summary>
        public TimeSpan? LimitPatience { get; set; }

        /// <summary>
        /// The <see cref="LimitPatience"/> of this chat, else of the nearest chat above it that has one
        /// </summary>
        internal TimeSpan? EffectiveLimitPatience
        {
            get
            {
                for (var c = this; c != null; c = c.ParentChat)
                    if (c.LimitPatience is { } p)
                        return p;
                return null;
            }
        }

        /// <summary>
        /// The debug information that the next answer of this chat fills, null for a new one: an agent query sets it, so that the agent's calls
        /// are shown under the call that queried it (<see cref="AiDebugAgentQuery"/>)
        /// </summary>
        internal AiDebugMessage NextTurnDebug;

        /// <summary>
        /// Take the debug information for an answer that starts: the one set for it (<see cref="NextTurnDebug"/>) or a new one
        /// </summary>
        /// <returns>The debug information</returns>
        internal AiDebugMessage TakeTurnDebug()
            => Interlocked.Exchange(ref NextTurnDebug, null) ?? new AiDebugMessage();

        /// <summary>
        /// The AI service that created the session, null if unknown
        /// </summary>
        internal AiServiceBase OwnerService;

        /// <summary>
        /// The reasoning effort that the session was created with (or that a user selected), null for the default of its AI service
        /// </summary>
        public AiReasoning? Reasoning;

        long UsedInput;
        long UsedCachedInput;
        long UsedOutput;

        /// <summary>
        /// Count the tokens used by an answer of the chat
        /// </summary>
        /// <param name="input">Input tokens (including the cached ones)</param>
        /// <param name="cachedInput">Cached input tokens</param>
        /// <param name="output">Output tokens</param>
        internal void AddUsage(long input, long cachedInput, long output)
        {
            Interlocked.Add(ref UsedInput, input);
            Interlocked.Add(ref UsedCachedInput, cachedInput);
            Interlocked.Add(ref UsedOutput, output);
        }

        /// <summary>
        /// The tokens used by the answers of the chat
        /// </summary>
        internal (long Input, long CachedInput, long Output) Usage
            => (Interlocked.Read(ref UsedInput), Interlocked.Read(ref UsedCachedInput), Interlocked.Read(ref UsedOutput));

        /// <inheritdoc />
        public bool AddAgentTemplate<T>(AiAgentTemplate template, String agentMemoryName = null) where T : BaseAiAgent, new()
            => AgentTemplates.Add<T>(template?.WithMemory(agentMemoryName));

        /// <inheritdoc />
        public bool RemoveAgentTemplate<T>() where T : BaseAiAgent, new()
            => AgentTemplates.Remove(typeof(T)) | HiddenTemplateTypes.TryAdd(typeof(T), 0);

        /// <inheritdoc />
        public bool RemoveAgentTemplate(String id)
        {
            if (String.IsNullOrWhiteSpace(id))
                return false;
            id = id.Trim();
            return AgentTemplates.Remove(id) | HiddenTemplateIds.TryAdd(id, 0);
        }

        /// <inheritdoc />
        public void CloseAgents()
            => Agents.CloseAll();

        /// <inheritdoc />
        public void StopAgents()
            => Agents.StopAll();

        #endregion//Agents

        #region File store

        /// <summary>
        /// The file store that this chat made (the chat is the root of its agents), null if none was needed yet
        /// </summary>
        AiFileStore OwnFileStore;

        /// <summary>
        /// A store that the code that made this chat owns (<see cref="UseFileStore"/>), used instead of a store of the chat's own
        /// </summary>
        AiFileStore ExternalFileStore;

        readonly Object FileStoreLock = new Object();

        /// <summary>
        /// The limits of the store of this chat (from the AI service parameters and the session parameters), null for the defaults
        /// </summary>
        internal AiFileStoreLimits FileStoreLimits;

        /// <summary>
        /// Let this chat (and its agents) keep their temporary files in a store that the caller owns, ex: to read the files after the chat is
        /// disposed, or to share a store between chats. The store isn't cleared or disposed by the chat. Call it before the chat makes any file.
        /// </summary>
        /// <param name="store">The store, null to let the chat make its own</param>
        public void UseFileStore(AiFileStore store)
        {
            lock (FileStoreLock)
                ExternalFileStore = store;
        }

        /// <summary>
        /// Get the temporary file store of this chat: the store of the chat that its agents belong to (the root chat), made the first time it's
        /// needed. It's cleared when the root chat is cleared and disposed with it (or when the http session closes).
        /// </summary>
        /// <param name="session">The http session of the chat (its files can only be read over http by this session), null to use the session that
        /// the chat is stored in</param>
        /// <returns>The store, null if the AI service has no file stores (it isn't registered in a service manager) or the chat is disposed</returns>
        public AiFileStore GetFileStore(HttpSession session)
        {
            var root = this;
            while ((root.ExternalFileStore == null) && (root.ParentChat != null))
                root = root.ParentChat;
            var ext = root.ExternalFileStore;
            if (ext != null)
                return ext.IsDisposed ? null : ext;
            var have = Volatile.Read(ref root.OwnFileStore);
            if (have != null)
                return have.IsDisposed ? null : have;
            var service = AiFileStoreService.Get(root.OwnerService?.OwnerManager);
            if (service == null)
                return null;
            lock (root.FileStoreLock)
            {
                if (root.Disposed)
                    return null;
                have = root.OwnFileStore;
                if (have != null)
                    return have.IsDisposed ? null : have;
                var s = service.CreateChatStore(root.ChatId, session ?? root.HttpSessionOwner?.HttpSession, root.FileStoreLimits ?? root.OwnerService?.FileStoreLimits ?? new AiFileStoreLimits());
                Volatile.Write(ref root.OwnFileStore, s);
                return s;
            }
        }

        /// <summary>
        /// Remove the files of the store that this chat made (when it's cleared)
        /// </summary>
        void ClearFileStore()
            => Volatile.Read(ref OwnFileStore)?.Clear();

        /// <summary>
        /// Take the file store that another chat made, ex: when this chat replaces it (another AI model) and keeps its messages: the urls of the
        /// files stay valid. The other chat no longer clears or disposes it. Call it before this chat makes any file.
        /// </summary>
        /// <param name="from">The chat whose store to take, null does nothing</param>
        /// <returns>True if a store was taken</returns>
        public bool TakeFileStore(AiChatSessionBase from)
        {
            if ((from == null) || (from == this))
                return false;
            var s = Interlocked.Exchange(ref from.OwnFileStore, null);
            if ((s == null) || s.IsDisposed)
                return false;
            lock (FileStoreLock)
            {
                if (!Disposed && (OwnFileStore == null))
                {
                    Volatile.Write(ref OwnFileStore, s);
                    return true;
                }
            }
            //  (this chat has a store of its own already: the other one goes)
            s.Dispose();
            return false;
        }

        #endregion//File store

        #region Document types

        /// <summary>
        /// A document type of the chat
        /// </summary>
        sealed record ChatDocumentType(String Pattern, AiDocumentType Type);

        /// <summary>
        /// The document types of the chat (copy on write)
        /// </summary>
        ChatDocumentType[] DocumentTypes = [];

        /// <inheritdoc />
        public void AddDocumentType(String namePattern, AiDocumentType type)
        {
            ArgumentNullException.ThrowIfNull(type);
            if (String.IsNullOrWhiteSpace(namePattern))
                throw new ArgumentException("A name pattern is needed, ex: \"*.paint.json\"", nameof(namePattern));
            var p = namePattern.Trim().ToLowerInvariant();
            lock (ValidatorLock)
                DocumentTypes = [new ChatDocumentType(p, type), .. DocumentTypes.Where(x => x.Pattern != p)];
        }

        /// <inheritdoc />
        public bool RemoveDocumentType(AiDocumentType type)
        {
            lock (ValidatorLock)
            {
                var v = DocumentTypes;
                var n = v.Where(x => x.Type != type).ToArray();
                if (n.Length == v.Length)
                    return false;
                DocumentTypes = n;
                return true;
            }
        }

        /// <summary>
        /// Get the document type of a new document: the latest added type of this chat whose pattern matches, else of the chats it is an agent of
        /// </summary>
        /// <param name="name">The file name</param>
        /// <returns>The type, null if none matches</returns>
        internal AiDocumentType GetDocumentType(String name)
        {
            var lower = (name ?? "").ToLowerInvariant();
            for (var c = this; c != null; c = c.ParentChat)
                foreach (var x in Volatile.Read(ref c.DocumentTypes))
                    if (AiFileStore.Glob(lower, x.Pattern))
                        return x.Type;
            return null;
        }

        #endregion//Document types

        #region Validators

        /// <summary>
        /// A validator of the chat
        /// </summary>
        sealed record ChatValidator(IValidator Validator, String Pattern, bool Replace);

        /// <summary>
        /// The validators of the chat (copy on write)
        /// </summary>
        ChatValidator[] Validators = [];

        readonly Object ValidatorLock = new Object();

        /// <inheritdoc />
        public void AddValidator(IValidator validator, String namePattern = null, bool replace = false)
        {
            ArgumentNullException.ThrowIfNull(validator);
            var p = String.IsNullOrWhiteSpace(namePattern) ? null : namePattern.Trim().ToLowerInvariant();
            lock (ValidatorLock)
                Validators = [.. Validators.Where(x => x.Validator != validator), new ChatValidator(validator, p, replace)];
        }

        /// <inheritdoc />
        public bool RemoveValidator(IValidator validator)
        {
            lock (ValidatorLock)
            {
                var v = Validators;
                var n = v.Where(x => x.Validator != validator).ToArray();
                if (n.Length == v.Length)
                    return false;
                Validators = n;
                return true;
            }
        }

        /// <summary>
        /// Get the validators of this chat and of the chats it is an agent of that check a file
        /// </summary>
        /// <param name="name">The file name</param>
        /// <param name="replace">True if one of them replaces the validators of the service manager</param>
        /// <returns>The validators (this chat's first), empty if none</returns>
        internal List<IValidator> GetValidators(String name, out bool replace)
        {
            replace = false;
            var res = new List<IValidator>();
            var replacing = new List<IValidator>();
            var lower = (name ?? "").ToLowerInvariant();
            var ext = System.IO.Path.GetExtension(lower).TrimStart('.');
            for (var c = this; c != null; c = c.ParentChat)
            {
                foreach (var x in Volatile.Read(ref c.Validators))
                {
                    var match = x.Pattern != null
                        ? AiFileStore.Glob(lower, x.Pattern)
                        : (x.Validator.Extensions?.Any(e => String.Equals(e?.TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase)) ?? false);
                    if (!match || res.Contains(x.Validator) || replacing.Contains(x.Validator))
                        continue;
                    (x.Replace ? replacing : res).Add(x.Validator);
                }
            }
            replace = replacing.Count > 0;
            res.AddRange(replacing);
            return res;
        }

        #endregion//Validators

        #region Dispose

        int IsDisposed;

        /// <summary>
        /// True once the session is disposed
        /// </summary>
        public bool Disposed => Volatile.Read(ref IsDisposed) != 0;

        /// <summary>
        /// Dispose the session: the running answer is stopped and the agents are closed (only the first call does anything).
        /// Override <see cref="OnDispose"/> to release resources of a derived session.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref IsDisposed, 1) != 0)
                return;
            DropPendingInput();
            CancelTurn();
            CloseAgents();
            Interlocked.Exchange(ref HttpSessionOwner, null)?.Unhook();
            AiFileStore store;
            lock (FileStoreLock)
            {
                store = OwnFileStore;
                OwnFileStore = null;
            }
            store?.Dispose();
            OnDispose();
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Called once when the session is disposed (after its agents are closed), release resources of a derived session here
        /// </summary>
        protected virtual void OnDispose()
        {
        }

        /// <summary>
        /// Disposes a chat stored in an http session when that http session closes
        /// </summary>
        internal sealed class HttpSessionLink
        {
            public HttpSessionLink(AiChatSessionBase chat, HttpSession session)
            {
                Chat = chat;
                Session = session;
                session.OnClose += OnClose;
            }

            readonly AiChatSessionBase Chat;
            readonly HttpSession Session;

            /// <summary>
            /// The http session
            /// </summary>
            public HttpSession HttpSession => Session;

            void OnClose(HttpSession s) => Chat.Dispose();

            public void Unhook() => Session.OnClose -= OnClose;
        }

        /// <summary>
        /// The http session that the chat is stored in (it is disposed when the http session closes), null if none
        /// </summary>
        internal HttpSessionLink HttpSessionOwner;

        /// <summary>
        /// The http session of the chat: the one it is stored in, else (an agent's chat) the one of the chat it is an agent of; null if none
        /// </summary>
        public HttpSession HttpSession
        {
            get
            {
                for (var c = this; c != null; c = c.ParentChat)
                {
                    var s = c.HttpSessionOwner?.HttpSession;
                    if (s != null)
                        return s;
                }
                return null;
            }
        }

        #endregion//Dispose

        #region IAiChatSession (internal members)

        String IAiChatSession.ChatId { get => ChatId; set => ChatId = value; }
        void IAiChatSession.InvokeOnUserMessageBegin(String body, HttpServerRequest request) => InvokeOnUserMessageBegin(body, request);
        void IAiChatSession.InvokeAiResponseCompleted(String body, HttpServerRequest request) => InvokeAiResponseCompleted(body, request);
        void IAiChatSession.InvokeCleared(HttpServerRequest request) => InvokeCleared(request);
        IDisposable IAiChatSession.BeginTurn() => BeginTurn();
        bool IAiChatSession.QueueOrStartAnswer(AiPendingUserMessage message) => QueueOrStartAnswer(message);
        void IAiChatSession.BeginAnswerTurn(Object owner, Action<IReadOnlyList<AiPendingUserMessage>, String, String> taken) => BeginAnswerTurn(owner, taken);
        void IAiChatSession.EndAnswerTurn() => EndAnswerTurn();
        void IAiChatSession.DropPendingInput() => DropPendingInput();
        ConcurrentDictionary<String, AiCommand> IAiChatSession.Commands => Commands;
        Task<String> IAiChatSession.BuildSystemPrompt(HttpSession s) => BuildSystemPrompt(s);
        void IAiChatSession.WriteConversation(Utf8JsonWriter writer) => WriteConversation(writer);
        void IAiChatSession.SetProperty<T>(String key, T value) => SetProperty(key, value);
        bool IAiChatSession.TryGetProperty<T>(String key, out T value) => TryGetProperty(key, out value);
        bool IAiChatSession.TryRemoveProperty<T>(String key, out T value) => TryRemoveProperty(key, out value);

        #endregion//IAiChatSession (internal members)
    }

}
