using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Chat;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The agent templates of an AI service or of a chat session, by id (case is ignored)
    /// </summary>
    internal sealed class AiAgentTemplates
    {
        /// <summary>
        /// A template and the agent type that it creates
        /// </summary>
        internal sealed class Entry
        {
            public Entry(AiAgentTemplate template, Type type, Func<BaseAiAgent> create, String where, AiAgentTemplateRegistry.Stats stats)
            {
                Template = template;
                Type = type;
                Create = create;
                Where = where;
                Stats = stats;
            }

            /// <summary>
            /// Where the template was added: the name of the AI service, or "chat" for the template of a chat
            /// </summary>
            public readonly String Where;

            /// <summary>
            /// The statistics of the template in the process wide registry
            /// </summary>
            internal readonly AiAgentTemplateRegistry.Stats Stats;

            /// <summary>
            /// The template (a copy, never changed)
            /// </summary>
            public readonly AiAgentTemplate Template;

            /// <summary>
            /// The agent type
            /// </summary>
            public readonly Type Type;

            /// <summary>
            /// Creates an agent
            /// </summary>
            public readonly Func<BaseAiAgent> Create;
        }

        readonly ConcurrentDictionary<String, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Add a template
        /// </summary>
        /// <typeparam name="T">The agent type</typeparam>
        /// <param name="template">The template (copied)</param>
        /// <returns>False if a template with the same id exists</returns>
        /// <exception cref="ArgumentException">The template has no id</exception>
        /// <param name="where">The name of the AI service that the templates belong to, "chat" for the templates of a chat</param>
        public bool Add<T>(AiAgentTemplate template, String where = ChatWhere) where T : BaseAiAgent, new()
        {
            ArgumentNullException.ThrowIfNull(template);
            if (String.IsNullOrWhiteSpace(template.Id))
                throw new ArgumentException("An agent template must have an id", nameof(template));
            var t = template.Clone();
            t.Id = t.Id.Trim();
            return Entries.TryAdd(t.Id, new Entry(t, typeof(T), () => new T(), where, AiAgentTemplateRegistry.Register(t, typeof(T), where)));
        }

        /// <summary>
        /// Add the template of a sub agent (<see cref="AiAgentTemplate.SubAgents"/>)
        /// </summary>
        /// <param name="sub">The sub agent</param>
        /// <returns>False if a template with the same id exists</returns>
        /// <exception cref="ArgumentException">The template has no id</exception>
        public bool Add(AiSubAgent sub)
        {
            ArgumentNullException.ThrowIfNull(sub?.Template);
            if (String.IsNullOrWhiteSpace(sub.Template.Id))
                throw new ArgumentException("An agent template must have an id", nameof(sub));
            var t = sub.Template.Clone();
            t.Id = t.Id.Trim();
            return Entries.TryAdd(t.Id, new Entry(t, sub.AgentType, sub.Create, ChatWhere, AiAgentTemplateRegistry.Register(t, sub.AgentType, ChatWhere)));
        }

        /// <summary>
        /// The "where" of the templates of a chat
        /// </summary>
        public const String ChatWhere = "chat";

        /// <summary>
        /// Remove every template of an agent type
        /// </summary>
        /// <param name="type">The agent type</param>
        /// <returns>True if any template was removed</returns>
        public bool Remove(Type type)
        {
            bool removed = false;
            foreach (var x in Entries)
                if (x.Value.Type == type)
                    removed |= Entries.TryRemove(x.Key, out var _);
            return removed;
        }

        /// <summary>
        /// Remove a template
        /// </summary>
        /// <param name="id">The template id</param>
        /// <returns>True if it was removed</returns>
        public bool Remove(String id)
            => (id != null) && Entries.TryRemove(id, out var _);

        /// <summary>
        /// Find a template
        /// </summary>
        /// <param name="id">The template id</param>
        /// <param name="entry">The template</param>
        /// <returns>True if found</returns>
        public bool TryGet(String id, out Entry entry)
        {
            if (id != null)
                return Entries.TryGetValue(id.Trim(), out entry);
            entry = null;
            return false;
        }

        /// <summary>
        /// The templates, ordered by id
        /// </summary>
        public IEnumerable<Entry> All => Entries.Values.OrderBy(x => x.Template.Id, StringComparer.OrdinalIgnoreCase);
    }


    /// <summary>
    /// Every agent template that has been registered in this process (service and chat templates, also removed ones), with counters.
    /// Shown by the "AI agent templates" table (<see cref="AiModelsService.GetAgentTemplateTable"/>).
    /// </summary>
    internal static class AiAgentTemplateRegistry
    {
        /// <summary>
        /// The statistics of one template (id, agent type and where)
        /// </summary>
        internal sealed class Stats
        {
            internal Stats(AiAgentTemplate template, Type type, String where, DateTime now)
            {
                Template = template;
                Type = type;
                Where = where;
                FirstRegistered = now;
                LastRegistered = now;
            }

            /// <summary>
            /// The template of the last registration
            /// </summary>
            public volatile AiAgentTemplate Template;

            /// <summary>
            /// The agent type
            /// </summary>
            public readonly Type Type;

            /// <summary>
            /// The AI service name or "chat"
            /// </summary>
            public readonly String Where;

            /// <summary>
            /// When it was first registered (UTC)
            /// </summary>
            public readonly DateTime FirstRegistered;

            /// <summary>
            /// When it was last registered (UTC)
            /// </summary>
            public DateTime LastRegistered;

            internal int RegistrationCount;
            internal int CreatedCount;
            internal int OpenCount;

            /// <summary>
            /// How many times the template was registered
            /// </summary>
            public int Registrations => Volatile.Read(ref RegistrationCount);

            /// <summary>
            /// How many agents were created from it
            /// </summary>
            public int Created => Volatile.Read(ref CreatedCount);

            /// <summary>
            /// How many of those agents are open now
            /// </summary>
            public int Open => Volatile.Read(ref OpenCount);

            /// <summary>
            /// An agent was created from the template (it is open until <see cref="Closed"/>)
            /// </summary>
            public void Opened()
            {
                Interlocked.Increment(ref CreatedCount);
                Interlocked.Increment(ref OpenCount);
            }

            /// <summary>
            /// An agent of the template was closed
            /// </summary>
            public void Closed()
                => Interlocked.Decrement(ref OpenCount);
        }

        static readonly ConcurrentDictionary<(String Id, Type Type, String Where), Stats> All = new();

        /// <summary>
        /// Register a template
        /// </summary>
        /// <param name="template">The template</param>
        /// <param name="type">The agent type</param>
        /// <param name="where">The AI service name or "chat"</param>
        /// <returns>The statistics of the template</returns>
        public static Stats Register(AiAgentTemplate template, Type type, String where)
        {
            var now = DateTime.UtcNow;
            var s = All.GetOrAdd((template.Id.ToLowerInvariant(), type, where ?? ""), k => new Stats(template, type, where ?? "", now));
            s.Template = template;
            s.LastRegistered = now;
            Interlocked.Increment(ref s.RegistrationCount);
            return s;
        }

        /// <summary>
        /// All registered templates
        /// </summary>
        public static IEnumerable<Stats> Items => All.Values;
    }


    /// <summary>
    /// The open agents of a chat session
    /// </summary>
    internal sealed class AiAgentList
    {
        readonly ConcurrentDictionary<String, AiAgentInstance> Agents = new(StringComparer.OrdinalIgnoreCase);

        int Counter;

        /// <summary>
        /// A new agent id: the template id and a number, ex: "researcher-2"
        /// </summary>
        /// <param name="templateId">The template id</param>
        /// <returns>The id</returns>
        public String NextId(String templateId)
            => String.Concat(templateId, "-", Interlocked.Increment(ref Counter).ToString());

        /// <summary>
        /// The number of open agents
        /// </summary>
        public int Count => Agents.Count;

        /// <summary>
        /// The open agents
        /// </summary>
        public IEnumerable<AiAgentInstance> All => Agents.Values;

        public bool TryAdd(AiAgentInstance agent) => Agents.TryAdd(agent.Id, agent);

        public bool TryGet(String id, out AiAgentInstance agent)
        {
            if (id != null)
                return Agents.TryGetValue(id.Trim(), out agent);
            agent = null;
            return false;
        }

        /// <summary>
        /// Close an agent
        /// </summary>
        /// <param name="id">The agent id</param>
        /// <returns>True if it was open</returns>
        public bool Close(String id)
        {
            if ((id == null) || !Agents.TryRemove(id.Trim(), out var a))
                return false;
            a.Close();
            return true;
        }

        /// <summary>
        /// Close an agent (if it is still in the list)
        /// </summary>
        /// <param name="agent">The agent</param>
        public void Close(AiAgentInstance agent)
        {
            if (Agents.TryRemove(new KeyValuePair<String, AiAgentInstance>(agent.Id, agent)))
                agent.Close();
        }

        /// <summary>
        /// Close all agents
        /// </summary>
        public void CloseAll()
        {
            foreach (var x in Agents.Keys.ToArray())
                Close(x);
        }

        /// <summary>
        /// Stop the running queries of all agents (and of their agents)
        /// </summary>
        public void StopAll()
        {
            foreach (var x in Agents.Values)
                x.Stop();
        }
    }


    /// <summary>
    /// An open agent: its chat session (registered in the http session of the user that created it), the agent object and its query
    /// </summary>
    internal sealed class AiAgentInstance
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Id, " (", Template.Id, ')');

        /// <summary>
        /// Create an agent instance (not started)
        /// </summary>
        /// <param name="id">The agent id</param>
        /// <param name="chatId">The id of the agent's chat (in the user's http session)</param>
        /// <param name="template">The template</param>
        /// <param name="options">The options that the agent was created with (the model, provider and reasoning effort that it got)</param>
        /// <param name="service">The AI service of the agent's chat session</param>
        /// <param name="session">The agent's chat session</param>
        /// <param name="owner">The agents of the chat that created the agent</param>
        /// <param name="request">The request that created the agent (the user, site and http session that the agent runs as)</param>
        public AiAgentInstance(String id, String chatId, AiAgentTemplate template, AiAgentOptions options, AiServiceBase service, AiChatSessionBase session, AiAgentList owner, HttpServerRequest request)
        {
            Id = id;
            ChatId = chatId;
            Template = template;
            Options = options;
            Service = service;
            Session = session;
            Owner = owner;
            User = request.Session;
            Detach = ManualHttpServerRequest.Detacher(request);
            OnUserClose = s => Owner.Close(this);
        }

        public readonly String Id;
        public readonly String ChatId;
        public readonly AiAgentTemplate Template;
        public readonly AiAgentOptions Options;
        public readonly DateTime Created = DateTime.UtcNow;
        public readonly AiServiceBase Service;
        public readonly AiChatSessionBase Session;
        readonly AiAgentList Owner;
        readonly HttpSession User;
        readonly Func<ManualHttpServerRequest> Detach;
        readonly Action<HttpSession> OnUserClose;

        /// <summary>
        /// The agent object, null until it is initialized
        /// </summary>
        public BaseAiAgent Agent;

        /// <summary>
        /// The statistics of the template that the agent was created from (counted as open until the agent is closed), null if none
        /// </summary>
        internal AiAgentTemplateRegistry.Stats Stats
        {
            get => TemplateStats;
            set
            {
                TemplateStats = value;
                value?.Opened();
            }
        }

        AiAgentTemplateRegistry.Stats TemplateStats;

        readonly Object Lock = new Object();
        bool Closed;
        bool Registered;
        int Queries;

        /// <summary>
        /// The running query, null if none ran since the last response was taken
        /// </summary>
        Task<AiAgentResponse> Running;

        /// <summary>
        /// The response that wasn't taken yet
        /// </summary>
        AiAgentResponse Ready;

        /// <summary>
        /// A request as the user that created the agent (a detached copy of the creating request: the same site, client address and http session)
        /// </summary>
        /// <returns>A new request, dispose it when done</returns>
        public ManualHttpServerRequest CreateRequest()
            => Detach();

        /// <summary>
        /// Register the agent's chat in the user's http session (the chat page can show it, the queries run through it), the agent is closed when the
        /// http session closes
        /// </summary>
        /// <param name="request">The request that creates the agent</param>
        public void Register(HttpServerRequest request)
        {
            if (!Service.AddChatSession(Session, ChatId, request, false))
                throw new Exception("An agent chat with the id " + ChatId.ToQuoted() + " already exists");
            Registered = true;
            User.OnClose += OnUserClose;
        }

        /// <summary>
        /// Close the agent: stop its query, close its agents, dispose the agent (if disposable) and then its chat session, remove its chat from the
        /// user's http session
        /// </summary>
        public void Close()
        {
            lock (Lock)
            {
                if (Closed)
                    return;
                Closed = true;
                Ready = null;
            }
            TemplateStats?.Closed();
            User.OnClose -= OnUserClose;
            var s = Session;
            s.CancelTurn();
            s.CloseAgents();
            if (Agent is IDisposable d)
            {
                try
                {
                    d.Dispose();
                }
                catch
                {
                }
            }
            if (Registered)
            {
                try
                {
                    using var r = CreateRequest();
                    Service.RemoveChatSession(ChatId, r);
                }
                catch
                {
                }
            }
            s.Dispose();
        }

        /// <summary>
        /// Stop the running query (and the queries of the agent's agents), the response is the answer so far (marked as stopped)
        /// </summary>
        public void Stop()
        {
            Session.CancelTurn();
            Session.StopAgents();
        }

        /// <summary>
        /// What the agent does now, for the one that waits for it: the tool that runs, in it or in one of its agents. Null when no tool runs
        /// </summary>
        public String Doing => Busy(out _);

        /// <summary>
        /// The tool that runs, in the agent or in one of its agents
        /// </summary>
        /// <param name="time">For how long it has been running</param>
        /// <returns>What it is, null when no tool runs</returns>
        String Busy(out TimeSpan time)
        {
            time = default;
            if (!IsRunning)
                return null;
            //  (an agent that waits for its own agent: what that one does)
            foreach (var a in Session.Agents.All)
            {
                var d = a.Busy(out time);
                if (d != null)
                    return "its agent " + a.Id + ": " + d;
            }
            if (!Session.TryGetRunningTool(out var name, out time))
                return null;
            return name + " has been running for " + (time.TotalMinutes >= 2 ? (int)time.TotalMinutes + " minutes" : (int)time.TotalSeconds + " seconds");
        }

        /// <summary>A tool that runs longer than this hangs: the agent can be stopped</summary>
        static readonly TimeSpan LongestTool = TimeSpan.FromHours(2);

        /// <summary>True when somebody was told that the agent is at work</summary>
        bool StopAsked;

        /// <summary>When the running query was started</summary>
        DateTime Asked;

        /// <summary>
        /// Why the agent isn't stopped now: a tool of it runs. An AI takes long for stuck and would lose what is nearly done, however often it asks. It can stop the agent when no tool runs, when one has been running for
        /// hours, or, asked twice, when the user has written since the agent got its query (the user may want it stopped)
        /// </summary>
        /// <param name="chat">The chat that wants to stop it</param>
        /// <returns>What to tell the one that wants to stop it, null to stop it</returns>
        public String KeepRunning(AiChatSessionBase chat)
        {
            var doing = Busy(out var time);
            bool wished = (chat != null) && (chat.AgentDepth == 0);
            lock (Lock)
            {
                wished &= chat?.LastUserMessage > Asked;
                if ((doing == null) || (time > LongestTool) || (wished && StopAsked))
                    return null;
                StopAsked = true;
            }
            return "Not stopped, the agent " + Id.ToQuoted() + " is at work: " + doing + ". It isn't stuck: long jobs (painting, cutting, rendering) take many minutes, and wait for their turn when others use the same machine, an hour in a busy time. "
                + "What it has done would be lost, and another agent would wait just as long. Wait on with GetAgentResponse, or do something else meanwhile; don't make its work in another way"
                + (wished ? ". Stop it again only if the user wants it stopped" : "");
        }

        /// <summary>
        /// True while a query runs
        /// </summary>
        public bool IsRunning
        {
            get
            {
                lock (Lock)
                    return (Running != null) && (!Running.IsCompleted);
            }
        }

        /// <summary>
        /// The running query, null if none
        /// </summary>
        public Task<AiAgentResponse> RunningTask
        {
            get
            {
                lock (Lock)
                    return (Running != null) && (!Running.IsCompleted) ? Running : null;
            }
        }

        /// <summary>
        /// Take the response of the last query (once)
        /// </summary>
        /// <returns>The response, null if there is none</returns>
        public AiAgentResponse TakeResponse()
        {
            lock (Lock)
            {
                var r = Ready;
                if (r == null)
                    return null;
                Ready = null;
                Running = null;
                return r;
            }
        }

        /// <summary>
        /// True if the agent has a query running or a response that wasn't taken
        /// </summary>
        public bool HasWork
        {
            get
            {
                lock (Lock)
                    return (Ready != null) || ((Running != null) && (!Running.IsCompleted));
            }
        }

        /// <summary>
        /// Start a query
        /// </summary>
        /// <param name="query">The query</param>
        /// <returns>null if started, else the reason why it couldn't start</returns>
        public String Start(AiAgentQuery query)
        {
            lock (Lock)
            {
                if (Closed)
                    return "The agent " + Id.ToQuoted() + " is closed";
                if ((Running != null) && (!Running.IsCompleted))
                    return "The agent " + Id.ToQuoted() + " is busy with a query: wait for its response (GetAgentResponse) before querying it again";
                if (Ready != null)
                    return "The agent " + Id.ToQuoted() + " has a response that wasn't read: get it (GetAgentResponse) before querying it again";
            }
            var text = query.Query?.Trim() ?? "";
            if (text.Length <= 0)
                return "The query is empty";
            //  (a chat treats a message that starts with "/" as a command and one that starts with "-" as a message without a response)
            if ((text[0] == '/') || (text[0] == '-'))
                text = "\\" + text;
            //  The files go by url only: the agent reads or looks at one with its tools when it needs to (an image in the message would be sent
            //  again with every request of the agent)
            var urls = query.Files?.Where(x => !String.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.Ordinal).ToArray();
            if (urls?.Length > 0)
                text = String.Concat(text, "\n\nFiles:\n- ", String.Join("\n- ", urls));
            var body = new ChatMessageBody
            {
                Text = text,
                Format = ChatMessageFormats.MarkDown,
            };
            lock (Lock)
            {
                if (Closed)
                    return "The agent " + Id.ToQuoted() + " is closed";
                if (((Running != null) && (!Running.IsCompleted)) || (Ready != null))
                    return "The agent " + Id.ToQuoted() + " is busy with a query: wait for its response (GetAgentResponse) before querying it again";
                //  The debug information of the agent's answer, shown under the call that queried it
                var debug = new AiDebugMessage();
                Session.NextTurnDebug = debug;
                AiCallInstance.RecordAgentQuery(new AiDebugAgentQuery(Agent?.GetType().Name ?? Template.Id, Id, debug));
                ++Queries;
                (StopAsked, Asked) = (false, DateTime.UtcNow);
                var run = new AiAgentRun
                {
                    AgentId = Id,
                    ChatId = ChatId,
                    Depth = Session.AgentDepth,
                    TypeId = Template.Id,
                    Enhancer = Session.Enhancer?.Id,
                    AgentOptions = Options.AgentOptions,
                    Provider = Service.Name,
                    Model = Session.Model,
                    ReasoningLevel = Options.ReasoningLevel,
                    Turn = Queries,
                    Query = query.Query.Trim(),
                    Files = urls?.Length > 0 ? urls : null,
                    Started = DateTime.UtcNow,
                };
                Running = Task.Run(() => Run(body, run));
            }
            return null;
        }

        /// <summary>
        /// What the agent is, what it is doing and what it has used
        /// </summary>
        public AiAgentInfo GetInfo()
        {
            AiAgentStates state;
            int queries;
            lock (Lock)
            {
                queries = Queries;
                state = Closed ? AiAgentStates.Closed
                    : Ready != null ? AiAgentStates.ResponseReady
                    : (Running != null) && (!Running.IsCompleted) ? AiAgentStates.Working
                    : AiAgentStates.Idle;
            }
            var s = Session;
            var (input, cached, output) = s.Usage;
            cached = Math.Clamp(cached, 0, input);
            var agents = s.Agents.All.Select(x => x.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            return new AiAgentInfo
            {
                AgentId = Id,
                TypeId = Template.Id,
                Provider = Service.Name,
                Model = s.Model,
                ReasoningLevel = Options.ReasoningLevel,
                AgentOptions = Options.AgentOptions,
                Enhancer = s.Enhancer?.Id,
                State = state,
                Doing = Doing,
                Created = Created,
                Queries = queries,
                InputTokens = input,
                CachedInputTokens = cached,
                OutputTokens = output,
                Cost = AiModelCatalog.Get(s.Model)?.EstimateCost(input - cached, output, cached),
                Agents = agents.Length > 0 ? agents : null,
            };
        }

        async Task<AiAgentResponse> Run(ChatMessageBody body, AiAgentRun run)
        {
            var s = Session;
            await Report(run).ConfigureAwait(false);
            var used = s.Usage;
            var before = s.MsgId;
            AiAgentResponse res;
            try
            {
                using var r = CreateRequest();
                await Service.UserMessage(ChatId, r, body).ConfigureAwait(false);
                res = GetAnswer(before);
            }
            catch (Exception ex)
            {
                res = new AiAgentResponse
                {
                    AgentId = Id,
                    Response = "The agent failed: " + ex.SafeMessage(),
                };
            }
            var (input, cached, output) = s.Usage;
            run.InputTokens = Math.Max(0, input - used.Input);
            run.CachedInputTokens = Math.Clamp(cached - used.CachedInput, 0, run.InputTokens);
            run.OutputTokens = Math.Max(0, output - used.Output);
            run.Cost = AiModelCatalog.Get(s.Model)?.EstimateCost(run.InputTokens - run.CachedInputTokens, run.OutputTokens, run.CachedInputTokens);
            run.Response = res.Response;
            run.Ended = DateTime.UtcNow;
            await Report(run).ConfigureAwait(false);
            lock (Lock)
            {
                if (!Closed)
                    Ready = res;
            }
            return res;
        }

        /// <summary>
        /// Tell the chats above the agent about a query (<see cref="AiChatSessionBase.OnAgentRun"/>)
        /// </summary>
        async Task Report(AiAgentRun run)
        {
            for (var c = Session.ParentChat; c != null; c = c.ParentChat)
            {
                if (c.OnAgentRun is not { } on)
                    continue;
                try
                {
                    using var r = CreateRequest();
                    await on(run, r).ConfigureAwait(false);
                }
                catch
                {
                    //  (a record that can't be kept must not stop the work)
                }
            }
        }

        /// <summary>
        /// The answer of the agent to the last query: the last AI message after it (the message that the chat shows), minimized when the template
        /// says so (<see cref="AiAgentTemplate.MinimizeResponse"/>)
        /// </summary>
        AiAgentResponse GetAnswer(long before)
        {
            var s = Session;
            Chat.ChatMessage answer = null;
            lock (s.Messages)
            {
                var m = s.Messages;
                for (int i = m.Count - 1; i >= 0; --i)
                {
                    var x = m[i];
                    if (x.Id <= before)
                        break;
                    if ((x.Flags & ChatMessageFlags.IsWorking) != 0)
                        continue;
                    if (String.Equals(x.From, s.AgentName, StringComparison.Ordinal) || String.Equals(x.From, s.ErrorName, StringComparison.Ordinal))
                    {
                        answer = x;
                        break;
                    }
                }
            }
            if (answer == null)
                return new AiAgentResponse
                {
                    AgentId = Id,
                    Response = "The agent gave no answer (its chat was cleared or closed)",
                };
            var files = answer.Data?.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            return new AiAgentResponse
            {
                AgentId = Id,
                Response = Template.MinimizeResponse ? AiTools.MinimizePrompt(answer.Text) : answer.Text,
                Files = (files?.Length ?? 0) > 0 ? files : null,
            };
        }
    }
}
