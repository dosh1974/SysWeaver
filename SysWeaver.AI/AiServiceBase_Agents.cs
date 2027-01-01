using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Chat;
using SysWeaver.Data;
using SysWeaver.Auth;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    public abstract partial class AiServiceBase
    {
        #region Agent templates

        /// <summary>
        /// The agent templates that every chat of this service can create agents from (with the agent tools, <see cref="AddTool_AddAgentSupport"/>)
        /// </summary>
        readonly AiAgentTemplates AgentTemplates = new AiAgentTemplates();

        /// <summary>
        /// The most agents that a chat may have open at a time (<see cref="AiServiceParams.MaxAgentsPerChat"/>)
        /// </summary>
        public int MaxAgentsPerChat { get; }

        /// <summary>
        /// How deep agents may create agents (<see cref="AiServiceParams.MaxAgentDepth"/>)
        /// </summary>
        public int MaxAgentDepth { get; }

        /// <summary>
        /// Add an agent template that every chat of this service with the agent tools (<see cref="AddTool_AddAgentSupport"/>) can create agents from.
        /// A chat can have templates of its own (<see cref="IAiChatSession.AddAgentTemplate{T}"/>), they replace the ones here with the same id.
        /// </summary>
        /// <typeparam name="T">The agent type, created for each agent</typeparam>
        /// <param name="template">The template (copied)</param>
        /// <param name="agentMemoryName">The name of the memory that the agents of this template build up over their tasks (<see cref="AiAgentTemplate.AgentMemoryName"/>), null for the one of the
        /// template</param>
        /// <returns>False if a template with the same id exists</returns>
        public bool AddAgentTemplate<T>(AiAgentTemplate template, String agentMemoryName = null) where T : BaseAiAgent, new()
            => AgentTemplates.Add<T>(template?.WithMemory(agentMemoryName), Name);

        /// <summary>
        /// Remove the agent templates of an agent type (open agents stay open)
        /// </summary>
        /// <typeparam name="T">The agent type</typeparam>
        /// <returns>True if any template was removed</returns>
        public bool RemoveAgentTemplate<T>() where T : BaseAiAgent, new()
            => AgentTemplates.Remove(typeof(T));

        /// <summary>
        /// Remove an agent template (open agents stay open)
        /// </summary>
        /// <param name="id">The template id</param>
        /// <returns>True if it was removed</returns>
        public bool RemoveAgentTemplate(String id)
            => AgentTemplates.Remove(id);

        /// <summary>
        /// The templates that a chat can use: its own, then the ones of this service that it doesn't replace
        /// </summary>
        /// <param name="s">The chat</param>
        /// <param name="user">The session of the user: only the templates that it may use (<see cref="AiAgentTemplate.Auth"/>), null for all</param>
        IEnumerable<AiAgentTemplates.Entry> GetAgentTemplates(AiChatSessionBase s, HttpSession user)
        {
            HashSet<String> ids = new(StringComparer.OrdinalIgnoreCase);
            foreach (var x in s.AgentTemplates.All)
            {
                ids.Add(x.Template.Id);
                if (CanUse(x.Template, user))
                    yield return x;
            }
            foreach (var x in AgentTemplates.All)
                if (!ids.Contains(x.Template.Id) && !s.IsHidden(x) && CanUse(x.Template, user))
                    yield return x;
        }

        /// <summary>
        /// True if a template is available and a user may use it
        /// </summary>
        bool CanUse(AiAgentTemplate t, HttpSession user)
            => ((user == null) || user.IsValid(Authorization.GetRequiredTokens(t.Auth))) && t.IsAvailable(this);

        bool TryGetAgentTemplate(AiChatSessionBase s, HttpSession user, String id, out AiAgentTemplates.Entry entry)
        {
            if (s.AgentTemplates.TryGet(id, out entry))
                return CanUse(entry.Template, user);
            if (AgentTemplates.TryGet(id, out entry) && !s.IsHidden(entry) && CanUse(entry.Template, user))
                return true;
            entry = null;
            return false;
        }

        /// <summary>
        /// The AI service that runs the models of a provider: this service if it matches (or if no provider is given), else another AI service
        /// of the same service manager
        /// </summary>
        /// <param name="provider">The name of an AI service or a catalog provider (<see cref="AiModelProviders"/>), null for this service</param>
        /// <returns>The service, null if none is found</returns>
        public AiServiceBase FindAgentService(String provider)
        {
            static bool matches(AiServiceBase x, String p)
                => String.Equals(x.Name, p, StringComparison.OrdinalIgnoreCase) || String.Equals(x.ModelCatalogProvider, p, StringComparison.OrdinalIgnoreCase);
            if (String.IsNullOrWhiteSpace(provider))
                return this;
            provider = provider.Trim();
            if (matches(this, provider))
                return this;
            return AiModelsService.GetServices(Manager).FirstOrDefault(x => matches(x, provider));
        }

        /// <summary>
        /// The model of an agent and the AI service that runs it
        /// </summary>
        /// <param name="s">The chat that creates the agent</param>
        /// <param name="t">The template</param>
        /// <param name="o">The options: <see cref="AiAgentOptions.ModelId"/> null for the agent's default model (an agent of an agent: the creating agent's when the template lists none), "" for the model of the creating chat
        /// (if the agent can use it, else the default), else a model id</param>
        /// <returns>The service, the model (null for the default model of the service) and the reasoning effort</returns>
        /// <exception cref="Exception">The provider isn't found or the model can't be used</exception>
        (AiServiceBase Service, String Model, AiReasoning? Reasoning) GetAgentModel(AiChatSessionBase s, AiAgentTemplate t, AiAgentOptions o)
        {
            var reasoning = o.ReasoningLevel;
            AiServiceBase provider = null;
            if (!String.IsNullOrWhiteSpace(o.Provider))
                provider = FindAgentService(o.Provider) ?? throw new Exception("There is no AI provider " + o.Provider.ToQuoted() + ", leave the provider out to use any");
            var models = t.Models;
            var hasList = (models != null) && (models.Length > 0);
            AiAgentModel[] usable = null;
            if (hasList)
            {
                usable = models.Where(x => IsUsable(x) && ((provider == null) || (FindAgentService(x.Provider) == provider))).ToArray();
                if (usable.Length <= 0)
                    throw new Exception(provider == null
                        ? "None of the models of the agent " + t.Id.ToQuoted() + " is available"
                        : "The agent " + t.Id.ToQuoted() + " can't use a model of the provider " + o.Provider.ToQuoted());
            }
            var modelId = o.ModelId?.Trim();
            //  (the model that was chosen for an agent is the one of its agents too, not the default of the AI service)
            if ((modelId == null) && (!hasList) && (provider == null) && (s.AgentDepth > 0))
                modelId = "";
            if (modelId?.Length == 0)
            {
                //  The model of the creating chat, if the agent can use it
                var cs = s.ModelService ?? this;
                var cm = s.Model;
                bool ok;
                if (String.IsNullOrEmpty(cm))
                    ok = false;
                else if (hasList)
                    ok = usable.Any(x => String.Equals(x.Id, cm, StringComparison.OrdinalIgnoreCase) && (FindAgentService(x.Provider) == cs));
                else
                    ok = ((provider == null) || (provider == cs)) && cs.IsModelAllowed(cm);
                if (ok)
                    return (cs, cm, (hasList ? usable.First(x => String.Equals(x.Id, cm, StringComparison.OrdinalIgnoreCase)).Reasoning : null) ?? reasoning ?? s.Reasoning);
                modelId = null;
            }
            if (modelId == null)
            {
                if (!hasList)
                    return (provider ?? this, null, reasoning);
                var d = usable[0];
                return (FindAgentService(d.Provider), d.Id, d.Reasoning ?? reasoning);
            }
            if (!hasList)
            {
                var svc = provider ?? this;
                if (!svc.IsModelAllowed(modelId))
                    throw new Exception("The model " + modelId.ToQuoted() + " isn't allowed, leave the model out (null) to use the default model");
                return (svc, modelId, reasoning);
            }
            var m = usable.FirstOrDefault(x => String.Equals(x.Id, modelId, StringComparison.OrdinalIgnoreCase));
            if (m == null)
                throw new Exception("The agent " + t.Id.ToQuoted() + " can't use the model " + modelId.ToQuoted() + ", it can use: " + String.Join(", ", usable.Select(x => x.Id.ToQuoted())));
            return (FindAgentService(m.Provider), m.Id, m.Reasoning ?? reasoning);
        }

        /// <summary>
        /// Make the chat session of an agent (not registered anywhere): the model of the template, the join and clear auth and AI memory of the
        /// creating chat, the file tools (and the document tools when the template edits documents)
        /// </summary>
        /// <param name="s">The chat that creates the agent</param>
        /// <param name="entry">The template</param>
        /// <param name="options">The agent options</param>
        /// <returns>The AI service, the new chat session (dispose it when done) and the options with the model, provider and reasoning effort that the agent got</returns>
        /// <exception cref="Exception">The model or the AI service isn't available</exception>
        (AiServiceBase Service, AiChatSessionBase Chat, AiAgentOptions Options) NewAgentChat(AiChatSessionBase s, AiAgentTemplates.Entry entry, AiAgentOptions options)
        {
            var t = entry.Template;
            var (service, model, reasoning) = GetAgentModel(s, t, options);
            if (service == null)
                throw new Exception("The AI service of the model isn't available");
            if (service.ChatController == null)
                throw new Exception("Agents need the AI service " + service.Name.ToQuoted() + " to be registered with a chat service");

            var join = s.JoinAuth;
            var clear = s.ClearAuth;
            var chat = service.NewChatSession(true, new AiSessionParams
            {
                Model = model,
                Reasoning = reasoning,
            }, join == null ? null : String.Join(',', join), clear == null ? null : String.Join(',', clear), false, s.AiMemory, false) as AiChatSessionBase;
            if (chat == null)
                throw new Exception("The AI service " + service.Name.ToQuoted() + " can't create agent chats");
            chat.AgentDepth = s.AgentDepth + 1;
            chat.ParentChat = s;
            chat.AgentName = t.Id;
            chat.AgentMemoryName = t.AgentMemoryName;
            chat.AgentMemoryFor = s.AgentMemoryFor;
            //  The agents share the file store of the root chat: their files go there (not to the user's storage), the creating chat saves what
            //  the user keeps
            if (t.EditsDocuments)
                service.AddTool_AddDocumentEditing(chat);
            service.AddTool_AddFileSupport(chat);
            var opts = options.Clone();
            opts.ModelId = chat.Model;
            opts.Provider = service.Name;
            opts.ReasoningLevel = reasoning;
            return (service, chat, opts);
        }

        /// <summary>
        /// Create the agent object of a template and initialize it on its chat session: it adds its tools and sets the system prompt
        /// (the template's role, then the agent's own prompt)
        /// </summary>
        /// <param name="entry">The template</param>
        /// <param name="id">The agent id</param>
        /// <param name="service">The AI service of the agent's chat</param>
        /// <param name="chat">The agent's chat session</param>
        /// <param name="opts">The options (<see cref="NewAgentChat"/>)</param>
        /// <param name="created">Called with the agent object before it is initialized, null if not needed</param>
        /// <returns>The agent object</returns>
        /// <exception cref="Exception">The agent couldn't be initialized</exception>
        static BaseAiAgent InitAgent(AiAgentTemplates.Entry entry, String id, AiServiceBase service, AiChatSessionBase chat, AiAgentOptions opts, Action<BaseAiAgent> created)
        {
            var t = entry.Template;
            var a = entry.Create();
            a.Id = id;
            a.Template = t;
            created?.Invoke(a);
            if (!a.Init(t, service, chat, opts.Clone()))
                throw new Exception("The agent " + t.Id.ToQuoted() + " couldn't be created");
            chat.AgentMemoryName ??= chat.AgentMemoryFor?.Invoke(t);
            //  An agent answers urls, the chat that queried it decides what to show (an agent's own messages are never seen by the user)
            chat.RemoveTool(GetToolName(Method_DisplayUrl));
            //  The agents it can create: its sub agents and the AI service's templates (the generic agent), less the ones it opts out of
            if (t.RemovedAgents != null)
                foreach (var x in t.RemovedAgents)
                    chat.RemoveAgentTemplate(x);
            if (chat.AgentDepth < service.MaxAgentDepth)
            {
                var subs = t.SubAgents?.Where(x => x?.Template != null).ToList();
                if (subs != null)
                    foreach (var x in subs)
                        chat.AgentTemplates.Add(x);
                if (service.GetAgentTemplates(chat, null).Any())
                    service.AddTool_AddAgentSupport(chat);
            }
            //  Every agent is told that it is one (the template's role), before its own system prompt
            var role = String.IsNullOrEmpty(t.Role) ? null : AiTools.MinimizePrompt(t.Role);
            chat.GetSystemPrompt = role == null ? a.GetSystemPrompt : hs => String.Concat(role, "\n\n", a.GetSystemPrompt(hs));
            return a;
        }

        /// <summary>
        /// True if a model of a template can be used: its AI service is found and allows it
        /// </summary>
        bool IsUsable(AiAgentModel m)
        {
            if ((m == null) || String.IsNullOrWhiteSpace(m.Id))
                return false;
            var s = FindAgentService(m.Provider);
            return (s != null) && s.IsModelAllowed(m.Id);
        }

        #endregion//Agent templates

        #region Agent tools

        /// <summary>
        /// The chat session of a tool call
        /// </summary>
        static AiChatSessionBase GetAgentChat(HttpServerRequest request)
        {
            if ((request?.Properties[RequestAiToolContext] is AiToolContext c) && (c.Session is AiChatSessionBase s))
                return s;
            throw new Exception("Agents are only available in an AI chat");
        }

        /// <summary>
        /// List the agents that you can create (with CreateAgent): what each does, its options and the models it can use (the default model first).
        /// An agent is an AI with its own conversation and tools: give it a task (QueryAgent) and get its response (GetAgentResponse) when it's done.
        /// The AGENTS section of your instructions has their ids and summaries: ask only for the ones whose details you need.
        /// </summary>
        /// <param name="ids">The ids of the agents, comma separated, ex: "html,svg"; empty for all</param>
        /// <param name="request"></param>
        /// <returns>The agent templates</returns>
        [AiTool("🤖📋")]
        [AiHideMcp]
        AiAgentTemplateInfo[] ListAgentTemplates(String ids, HttpServerRequest request)
        {
            var all = GetUsableAgentTemplates(GetAgentChat(request), request.Session, true);
            var get = (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (get.Length <= 0)
                return all.ToArray();
            var res = all.Where(x => get.Contains(x.Id, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (res.Length <= 0)
                throw new Exception("There is no agent " + ids.ToQuoted() + ": " + String.Join(", ", all.Select(x => x.Id)));
            return res;
        }

        /// <summary>
        /// The agent templates that a chat can create agents from (the ones with at least one usable model)
        /// </summary>
        /// <param name="s">The chat</param>
        /// <param name="user">The session of the user, null for all templates</param>
        /// <param name="models">True to include the usable models (filled from the catalog), false for none</param>
        /// <returns>The templates: the chat's own first, then the ones of this service</returns>
        List<AiAgentTemplateInfo> GetUsableAgentTemplates(AiChatSessionBase s, HttpSession user, bool models)
        {
            var res = new List<AiAgentTemplateInfo>();
            foreach (var x in GetAgentTemplates(s, user))
            {
                var t = x.Template;
                var usable = t.Models;
                if ((usable != null) && (usable.Length > 0))
                {
                    usable = usable.Where(IsUsable).ToArray();
                    if (usable.Length <= 0)
                        continue;
                    if (models)
                    {
                        //  Copies: the catalog values are filled in, the template stays as it is
                        usable = usable.Select(m => m.Clone()).ToArray();
                        foreach (var m in usable)
                            FillFromCatalog(m);
                    }
                }
                res.Add(new AiAgentTemplateInfo { Id = t.Id, Summary = t.GetSummary(), Description = t.Description, Models = models ? usable : null, Enhancers = EnhancersOf(t) });
            }
            return res;
        }

        /// <summary>
        /// The prompt enhancers of a template as the tools show them, null if it has none
        /// </summary>
        static AiPromptEnhancerInfo[] EnhancersOf(AiAgentTemplate t)
        {
            var e = t.Enhancers?.Where(x => x != null).Select(x => new AiPromptEnhancerInfo { Id = x.Id, Description = x.Description }).ToArray();
            return e == null || e.Length <= 0 ? null : e;
        }

        /// <summary>
        /// The AGENTS section of the system prompt of a chat that can create agents (it has the ListAgentTemplates tool): one line per agent
        /// template (id, summary and the ids of its prompt enhancers), so the model knows what to delegate without listing the templates first
        /// </summary>
        /// <param name="s">The chat</param>
        /// <param name="user">The session of the user, null for all templates</param>
        /// <returns>The section, null if the chat can't create agents</returns>
        internal String GetAgentsPrompt(AiChatSessionBase s, HttpSession user)
        {
            if (!s.Tools.ContainsKey(GetToolName(Method_ListAgentTemplates)))
                return null;
            var templates = GetUsableAgentTemplates(s, user, false);
            if (templates.Count <= 0)
                return null;
            var sb = new StringBuilder(AgentsPromptHeader);
            if (templates.Any(x => x.Enhancers != null))
                sb.Append(EnhancersPromptHeader);
            foreach (var t in templates)
            {
                sb.Append("\n- ").Append(t.Id);
                if (!String.IsNullOrEmpty(t.Summary))
                    sb.Append(": ").Append(t.Summary);
                if (t.Enhancers != null)
                    sb.Append(" Enhancers: ").Append(String.Join(", ", t.Enhancers.Select(x => x.Id))).Append('.');
            }
            return sb.ToString();
        }

        const String AgentsPromptHeader =
            "### AGENTS\n" +
            "These are the agents you can create (id: what it does).\n" +
            "When a task, or a part of it, is what an agent does (ex: an html page, a chart, a document, an image), create that agent with CreateAgent (TypeId = the id) and give it the task with QueryAgent, instead of doing it yourself.\n" +
            "For the details of an agent (its options and models) call ListAgentTemplates with its id.\n" +
            "When you wait for one agent only, give QueryAgent a Wait: its response comes with that call. Every call sends this whole conversation again: tell the agent everything at once (sizes, colours, file name, what must be transparent) instead of correcting it step by step.\n" +
            "An agent checks its own work: don't open or read the files it answers (that fills your context), show them with DisplayUrl, once each. " +
            "Its urls are temporary (gone when the chat closes), a stored link is permanent: to save a file (StoreLink), store it FIRST, then display only the link it answers (the same file), never the temporary url.";

        const String EnhancersPromptHeader =
            "\nAn agent's enhancers make it a specialist of one kind of result: when the task is of that kind, give its id as the Enhancer of CreateAgent " +
            "(ListAgentTemplates tells what each is for). One agent with an enhancer makes many results of its kind, a query each.";

        static void FillFromCatalog(AiAgentModel m)
        {
            var i = AiModelCatalog.Get(m.Id);
            if (i == null)
                return;
            m.Features ??= i.Features;
            m.ReasoningEfforts ??= i.ReasoningEfforts;
            m.CanReason ??= i.Has(AiModelFeatures.Reasoning);
            m.ReferenceCost ??= i.ReferenceCost;
        }

        /// <summary>
        /// Create an agent from a template (see ListAgentTemplates).
        /// The agent starts without knowing anything about this conversation: tell it what it needs in each query (QueryAgent).
        /// It shares your AI memory and stored files (when you have them).
        /// Close the agent (CloseAgent) when it isn't needed any more.
        /// </summary>
        /// <param name="options">The agent to create: ModelId null for the agent's default model, "" for your own model and reasoning effort</param>
        /// <param name="request"></param>
        /// <returns>The id of the new agent (used by QueryAgent, GetAgentResponse and CloseAgent)</returns>
        [AiTool("🤖✨")]
        [AiHideMcp]
        String CreateAgent(AiAgentOptions options, HttpServerRequest request)
            => NewAgent(GetAgentChat(request), options, request).Id;

        /// <summary>
        /// Have a new agent of a chat answer one query, without the chat's AI: the same agent, tools and instructions as when the AI had created it.
        /// It is closed when it has answered.
        /// </summary>
        /// <param name="chat">The chat whose agent it is</param>
        /// <param name="options">The agent</param>
        /// <param name="query">The query (its AgentId and Wait aren't used)</param>
        /// <param name="request">A request of the user</param>
        /// <returns>The answer</returns>
        public async Task<AiAgentResponse> AskNewAgent(AiChatSessionBase chat, AiAgentOptions options, AiAgentQuery query, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(chat);
            ArgumentNullException.ThrowIfNull(query);
            var agent = NewAgent(chat, options, request);
            try
            {
                if (agent.Start(query) is { } error)
                    throw new Exception(error);
                return await (agent.RunningTask ?? Task.FromResult(agent.TakeResponse())).ConfigureAwait(false);
            }
            finally
            {
                chat.Agents.Close(agent.Id);
            }
        }

        /// <summary>
        /// Create an agent of a chat
        /// </summary>
        AiAgentInstance NewAgent(AiChatSessionBase s, AiAgentOptions options, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (request.Session == null)
                throw new Exception("Agents need a user session");
            if (s.AgentDepth >= MaxAgentDepth)
                throw new Exception(MaxAgentDepth <= 0 ? "Agents aren't allowed" : "This agent may not create agents (at most " + MaxAgentDepth + " levels of agents)");
            if (s.Agents.Count >= MaxAgentsPerChat)
                throw new Exception("At most " + MaxAgentsPerChat + " agents can be open at a time: close one (CloseAgent) first");
            if (!TryGetAgentTemplate(s, request.Session, options.TypeId, out var entry))
                throw new Exception("There is no agent template " + options.TypeId.ToQuoted() + ", use one listed by ListAgentTemplates");
            var t = entry.Template;
            //  (an unknown enhancer is refused before anything is made)
            var enhancer = AiPromptEnhancer.FindAll(t.Enhancers, options.Enhancer);
            var (service, chat, opts) = NewAgentChat(s, entry, options);
            chat.Enhancer = enhancer;

            var id = s.Agents.NextId(t.Id);
            var chatId = String.Concat(String.IsNullOrEmpty(s.ChatId) ? "Chat" : s.ChatId, "/", id);
            var agent = new AiAgentInstance(id, chatId, t, opts, service, chat, s.Agents, request);
            agent.Stats = entry.Stats;
            try
            {
                agent.Register(request);
                InitAgent(entry, id, service, chat, opts, a => agent.Agent = a);
                if (!s.Agents.TryAdd(agent))
                    throw new Exception("An agent with the id " + id.ToQuoted() + " already exists");
            }
            catch
            {
                agent.Close();
                throw;
            }
            return agent;
        }

        /// <summary>
        /// Give an agent a task. With Wait its response is the answer of this call (one call instead of two: use it when you have nothing else to do meanwhile).
        /// Without it the query runs in the background, get the response with GetAgentResponse. An agent runs one query at a time.
        /// </summary>
        /// <param name="query">The agent and the query</param>
        /// <param name="request"></param>
        /// <returns>The response, null (nothing) when the query only started; without an AgentId: why there is none (ex: the agent is busy with a query)</returns>
        [AiTool("🤖💬")]
        [AiHideMcp]
        async Task<AiAgentResponse> QueryAgent(AiAgentQuery query, HttpServerRequest request)
        {
            var s = GetAgentChat(request);
            ArgumentNullException.ThrowIfNull(query);
            if (!s.Agents.TryGet(query.AgentId, out var agent))
                return new AiAgentResponse { Response = "There is no agent " + query.AgentId.ToQuoted() + " (create one with CreateAgent)" };
            var error = (s.CheckAgentQuery is { } check ? await check(agent.Template.Id, agent.Session.Enhancer?.Id, query, request).ConfigureAwait(false) : null) ?? agent.Start(query);
            if (error != null)
                return new AiAgentResponse { Response = error };
            return query.Wait > 0 ? await WaitForResponse(s, [agent], query.Wait).ConfigureAwait(false) : null;
        }

        /// <summary>
        /// The longest time GetAgentResponse waits
        /// </summary>
        const int MaxAgentWaitSeconds = 300;

        /// <summary>
        /// Get the response of an agent to its query (see QueryAgent), each response is returned once.
        /// With several agents, the first response that is ready is returned: call again for the others.
        /// </summary>
        /// <param name="agents">The agents to get a response from, and how long to wait</param>
        /// <param name="request"></param>
        /// <returns>The response, AgentId is null if there is none (the reason is in Response, ex: none was ready in time)</returns>
        [AiTool("🤖📥")]
        [AiHideMcp]
        async Task<AiAgentResponse> GetAgentResponse(AiAgentGetResponse agents, HttpServerRequest request)
        {
            var s = GetAgentChat(request);
            var list = s.Agents;
            var get = agents;
            List<AiAgentInstance> found;
            var ids = get?.AgentIds?.Where(x => !String.IsNullOrWhiteSpace(x)).ToArray();
            if ((ids == null) || (ids.Length <= 0))
            {
                found = list.All.ToList();
            }
            else
            {
                found = new List<AiAgentInstance>(ids.Length);
                List<String> unknown = null;
                foreach (var x in ids)
                {
                    if (list.TryGet(x, out var a))
                        found.Add(a);
                    else
                        (unknown ??= new()).Add(x);
                }
                if (unknown != null)
                    return new AiAgentResponse { Response = "There is no agent " + String.Join(", ", unknown.Select(x => x.ToQuoted())) };
            }
            found = found.Where(x => x.HasWork).ToList();
            if (found.Count <= 0)
                return new AiAgentResponse { Response = "None of the agents has a query running or a response waiting (query an agent with QueryAgent first)" };
            return await WaitForResponse(s, found, get?.Wait ?? 0).ConfigureAwait(false);
        }

        /// <summary>
        /// Wait for the first response of some agents (stopped by the chat's stop and by a user message)
        /// </summary>
        static async Task<AiAgentResponse> WaitForResponse(AiChatSessionBase s, List<AiAgentInstance> found, int seconds)
        {
            var wait = Math.Min(seconds, MaxAgentWaitSeconds);
            var end = DateTime.UtcNow.AddSeconds(Math.Max(0, wait));
            //  (the answer of the chat that waits is stopped: stop waiting too)
            var cancel = s.TurnCancel;
            //  (a user message waits for the answer: stop waiting, so that the model gets it with this result)
            var userInput = s.UserInputPending;
            for (; ; )
            {
                foreach (var a in found)
                {
                    var r = a.TakeResponse();
                    if (r != null)
                        return r;
                }
                if (userInput.IsCompleted)
                    break;
                var left = end - DateTime.UtcNow;
                var running = found.Select(x => x.RunningTask).Where(x => x != null).ToArray();
                if ((left <= TimeSpan.Zero) || (running.Length <= 0))
                    break;
                try
                {
                    await Task.WhenAny(Task.WhenAny(running), Task.Delay(left, cancel), userInput).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                if (cancel.IsCancellationRequested)
                    return new AiAgentResponse { Response = "Stopped" };
            }
            var busy = found.Where(x => x.IsRunning).Select(x => x.Doing is { } d ? x.Id.ToQuoted() + " (" + d + ")" : x.Id.ToQuoted()).ToArray();
            if (busy.Length <= 0)
                return new AiAgentResponse { Response = "No response" };
            return new AiAgentResponse
            {
                Response = userInput.IsCompleted
                    ? "No response yet, still working: " + String.Join(", ", busy) + " (stopped waiting: the user sent a message, read it first, then get the response)"
                    : "No response yet, still working: " + String.Join(", ", busy) + " (at work, not stuck: long jobs wait for their turn. Get the response later, don't stop it)",
            };
        }

        /// <summary>
        /// Close an agent that isn't needed any more: a running query is stopped and its response is lost (not for one that only takes long)
        /// </summary>
        /// <param name="agentId">The id of the agent</param>
        /// <param name="request"></param>
        /// <returns>True if the agent was closed, false if there is no such agent</returns>
        [AiTool("🤖🛑")]
        [AiHideMcp]
        bool CloseAgent(String agentId, HttpServerRequest request)
        {
            var chat = GetAgentChat(request);
            var list = chat.Agents;
            if (list.TryGet(agentId, out var a) && (a.KeepRunning(chat) is { } keep))
                throw new Exception(keep);
            return list.Close(agentId);
        }

        /// <summary>
        /// Get what an agent is (its template, provider, model and options), what it is doing and what it has used (tokens and their estimated cost)
        /// </summary>
        /// <param name="agentId">The id of the agent</param>
        /// <param name="request"></param>
        /// <returns>The agent info</returns>
        [AiTool("🤖ℹ️")]
        [AiHideMcp]
        AiAgentInfo GetAgentInfo(String agentId, HttpServerRequest request)
        {
            if (!GetAgentChat(request).Agents.TryGet(agentId, out var a))
                throw new Exception("There is no agent " + agentId.ToQuoted());
            return a.GetInfo();
        }

        /// <summary>
        /// Stop what an agent is doing: its running query is aborted (and the queries of the agents it created).
        /// The agent stays open; its response is what it had answered so far (get it with GetAgentResponse).
        /// Only for work that isn't wanted any more: an agent that takes long is at work, or waits for its turn at a machine that others use too.
        /// </summary>
        /// <param name="agentId">The id of the agent</param>
        /// <param name="request"></param>
        /// <returns>True if a query was running and was stopped, false if the agent wasn't doing anything</returns>
        [AiTool("🤖⏹️")]
        [AiHideMcp]
        bool StopAgent(String agentId, HttpServerRequest request)
        {
            var chat = GetAgentChat(request);
            if (!chat.Agents.TryGet(agentId, out var a))
                throw new Exception("There is no agent " + agentId.ToQuoted());
            var running = a.IsRunning;
            if (a.KeepRunning(chat) is { } keep)
                throw new Exception(keep);
            a.Stop();
            return running;
        }

        static readonly MethodInfo Method_StopAgent = typeof(AiServiceBase).GetMethod(nameof(StopAgent), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_GetAgentInfo = typeof(AiServiceBase).GetMethod(nameof(GetAgentInfo), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_ListAgentTemplates = typeof(AiServiceBase).GetMethod(nameof(ListAgentTemplates), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_CreateAgent = typeof(AiServiceBase).GetMethod(nameof(CreateAgent), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_QueryAgent = typeof(AiServiceBase).GetMethod(nameof(QueryAgent), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_GetAgentResponse = typeof(AiServiceBase).GetMethod(nameof(GetAgentResponse), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_CloseAgent = typeof(AiServiceBase).GetMethod(nameof(CloseAgent), BindingFlags.NonPublic | BindingFlags.Instance);

        /// <summary>
        /// Add the agent tools to a chat session: ListAgentTemplates, CreateAgent, QueryAgent, GetAgentResponse, GetAgentInfo, StopAgent and CloseAgent.
        /// The chat can then create agents from the templates of this service (<see cref="AddAgentTemplate{T}"/>) and of the chat
        /// (<see cref="IAiChatSession.AddAgentTemplate{T}"/>). An agent adds them to its own chat session to create agents of its own
        /// (up to <see cref="MaxAgentDepth"/> levels).
        /// </summary>
        /// <param name="s">The chat session</param>
        public void AddTool_AddAgentSupport(IAiChatSession s)
        {
            s.AddTool(this, Method_ListAgentTemplates, null, PerfMon);
            s.AddTool(this, Method_CreateAgent, null, PerfMon);
            s.AddTool(this, Method_QueryAgent, null, PerfMon);
            s.AddTool(this, Method_GetAgentResponse, null, PerfMon);
            s.AddTool(this, Method_GetAgentInfo, null, PerfMon);
            s.AddTool(this, Method_StopAgent, null, PerfMon);
            s.AddTool(this, Method_CloseAgent, null, PerfMon);
        }

        #endregion//Agent tools
    }
}
