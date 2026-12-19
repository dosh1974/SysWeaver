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
            public Entry(AiAgentTemplate template, Type type, Func<BaseAiAgent> create)
            {
                Template = template;
                Type = type;
                Create = create;
            }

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
        public bool Add<T>(AiAgentTemplate template) where T : BaseAiAgent, new()
        {
            ArgumentNullException.ThrowIfNull(template);
            if (String.IsNullOrWhiteSpace(template.Id))
                throw new ArgumentException("An agent template must have an id", nameof(template));
            var t = template.Clone();
            t.Id = t.Id.Trim();
            return Entries.TryAdd(t.Id, new Entry(t, typeof(T), () => new T()));
        }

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
        /// <param name="storage">The user storage, null if none (files of a query)</param>
        public AiAgentInstance(String id, String chatId, AiAgentTemplate template, AiAgentOptions options, AiServiceBase service, AiChatSessionBase session, AiAgentList owner, HttpServerRequest request, IUserStorageService storage)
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
            Storage = storage;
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
        readonly IUserStorageService Storage;
        readonly Action<HttpSession> OnUserClose;

        /// <summary>
        /// The agent object, null until it is initialized
        /// </summary>
        public BaseAiAgent Agent;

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
        public async Task<String> Start(AiAgentQuery query)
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
            //  The files are stored before the query starts: a failure is reported to the caller
            var data = await GetFileUrls(query.Files).ConfigureAwait(false);
            var text = query.Query?.Trim() ?? "";
            if (text.Length <= 0)
                return "The query is empty";
            //  (a chat treats a message that starts with "/" as a command and one that starts with "-" as a message without a response)
            if ((text[0] == '/') || (text[0] == '-'))
                text = "\\" + text;
            var body = new ChatMessageBody
            {
                Text = text,
                Format = ChatMessageFormats.MarkDown,
                Data = data,
            };
            lock (Lock)
            {
                if (Closed)
                    return "The agent " + Id.ToQuoted() + " is closed";
                if (((Running != null) && (!Running.IsCompleted)) || (Ready != null))
                    return "The agent " + Id.ToQuoted() + " is busy with a query: wait for its response (GetAgentResponse) before querying it again";
                Running = Task.Run(() => Run(body));
                ++Queries;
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
                State = state,
                Created = Created,
                Queries = queries,
                InputTokens = input,
                CachedInputTokens = cached,
                OutputTokens = output,
                Cost = AiModelCatalog.Get(s.Model)?.EstimateCost(input - cached, output, cached),
                Agents = agents.Length > 0 ? agents : null,
            };
        }

        async Task<String> GetFileUrls(MemoryFile[] files)
        {
            if ((files == null) || (files.Length <= 0))
                return null;
            var urls = new List<String>(files.Length);
            foreach (var f in files)
            {
                if (f == null)
                    continue;
                if ((f.Data == null) && (f.Mime == null))
                {
                    if (!String.IsNullOrWhiteSpace(f.Name))
                        urls.Add(f.Name.Trim());
                    continue;
                }
                var st = Storage;
                if (st == null)
                    throw new Exception("Files can only be given to an agent by url (there is no user storage for the file content)");
                using var r = CreateRequest();
                var name = String.IsNullOrWhiteSpace(f.Name) ? "File" : f.Name.Trim();
                urls.Add("../" + await st.StorePrivateFile(r, name, f.Data ?? []).ConfigureAwait(false));
            }
            return urls.Count <= 0 ? null : String.Join(';', urls);
        }

        async Task<AiAgentResponse> Run(ChatMessageBody body)
        {
            var s = Session;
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
            lock (Lock)
            {
                if (!Closed)
                    Ready = res;
            }
            return res;
        }

        /// <summary>
        /// The answer of the agent to the last query: the last AI message after it (the message that the chat shows)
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
            var files = answer.Data?.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(x => new MemoryFile { Name = x })
                .ToArray();
            return new AiAgentResponse
            {
                AgentId = Id,
                Response = answer.Text,
                Files = (files?.Length ?? 0) > 0 ? files : null,
            };
        }
    }
}
