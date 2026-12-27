using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The model pages of all AI services (one "LLM models" table, one "Image models" table and the model catalog) and the model catalog download.
    /// There is one instance per service manager: the first <see cref="AiServiceBase"/> that is registered registers it, it is unregistered when the
    /// last one is unregistered (reference counted). The api's are at "Api/aimodels/...".
    /// </summary>
    [WebApiUrl("aimodels")]
    [WebMenuPath(null, "Data/AiModels", "AI models", "The models of the AI services, their features, costs and usage", "icons/brain.svg", 40)]
    [WebMenuEmbedded(null, "Data/AiModels/Llm", "LLM models", "ai/models.html?table=llm", "The language models of all AI services: features, costs and usage", "IconTable", 1, Roles.DevAdminOps)]
    [WebMenuEmbedded(null, "Data/AiModels/Catalog", "Model catalog", "ai/models.html?table=catalog", "The features, limits and costs of the models of all AI providers (the AI model catalog)", "IconTable", 3, Roles.AdminOps)]
    [WebMenuEmbedded(null, "Data/AiModels/AgentMemory", "AI agent memory", "ai/agentMemory.html", "What the AI agents have learned about their work, by the name of their memory: look at it, download it, merge a file into it", "IconTable", 5, Roles.DevAdminOps)]
    public sealed partial class AiModelsService
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat("The models of ", Services.Length, " AI services");

        AiModelsService()
        {
        }

        #region Instances

        /// <summary>
        /// The instance of every service manager that has AI services
        /// </summary>
        static readonly Dictionary<ServiceManager, AiModelsService> Instances = new Dictionary<ServiceManager, AiModelsService>();

        /// <summary>
        /// The AI services of this instance (copy on write)
        /// </summary>
        volatile AiServiceBase[] Services = [];

        /// <summary>
        /// Add an AI service, the instance is created and registered with the first one
        /// </summary>
        /// <param name="sm">The service manager that the AI service is registered in</param>
        /// <param name="service">The AI service</param>
        internal static void Add(ServiceManager sm, AiServiceBase service)
        {
            if ((sm == null) || (service == null))
                return;
            lock (Instances)
            {
                bool isNew = !Instances.TryGetValue(sm, out var i);
                if (isNew)
                {
                    i = new AiModelsService();
                    Instances.Add(sm, i);
                }
                var s = i.Services;
                if (Array.IndexOf(s, service) >= 0)
                    return;
                i.Services = [.. s, service];
                if (isNew)
                    sm.Register(i, null, false);
            }
        }

        /// <summary>
        /// Remove an AI service, the instance is unregistered with the last one
        /// </summary>
        /// <param name="sm">The service manager that the AI service was registered in</param>
        /// <param name="service">The AI service</param>
        internal static void Remove(ServiceManager sm, AiServiceBase service)
        {
            if ((sm == null) || (service == null))
                return;
            lock (Instances)
            {
                if (!Instances.TryGetValue(sm, out var i))
                    return;
                var s = i.Services;
                if (Array.IndexOf(s, service) < 0)
                    return;
                s = s.Where(x => x != service).ToArray();
                i.Services = s;
                if (s.Length > 0)
                    return;
                Instances.Remove(sm);
                try
                {
                    sm.Unregister(i);
                }
                catch
                {
                    //  The service manager unregisters everything when it's disposed, it may have done so already
                }
            }
        }

        /// <summary>
        /// The AI services of a service manager
        /// </summary>
        /// <param name="sm">The service manager, null for none</param>
        /// <returns>The services (empty if none)</returns>
        internal static AiServiceBase[] GetServices(ServiceManager sm)
        {
            if (sm == null)
                return [];
            lock (Instances)
                return Instances.TryGetValue(sm, out var i) ? i.Services : [];
        }

        #endregion//Instances

        #region Tables

        /// <summary>
        /// Get a table with the large language models of all AI services: their features, reasoning efforts, limits and costs (from the
        /// <see cref="AiModelCatalog"/>) and their usage since the service started (<see cref="AiModelUsage"/>).
        /// A model that has been used is marked.
        /// </summary>
        /// <param name="req">The table request</param>
        /// <returns>The table</returns>
        [WebApi]
        [WebApiAuth(Roles.DevAdminOps)]
        public async Task<TypedTableData<AiLlmModelEntry>> GetLlmModelTable(TableDataRequest req)
        {
            var services = Services;
            var lists = await Task.WhenAll(services.Select(async s =>
            {
                try
                {
                    return await s.GetAllLlmModels().ConfigureAwait(false);
                }
                catch
                {
                    //  A service that can't list its models (ex: no connection) shows the models it has used
                    return [];
                }
            })).ConfigureAwait(false);
            var rows = new List<AiLlmModelEntry>();
            for (int i = 0; i < services.Length; ++i)
            {
                var service = services[i].Name;
                var icon = services[i].IconUrl;
                var seen = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in lists[i])
                {
                    if (String.IsNullOrEmpty(m?.Id) || !seen.Add(m.Id))
                        continue;
                    rows.Add(AiLlmModelEntry.From(service, icon, m, !services[i].IsModelAllowed(m.Id), AiModelUsage.Get(service, m.Id)));
                }
                //  Models that were used but aren't listed (ex: a snapshot id, or the list couldn't be fetched)
                foreach (var u in AiModelUsage.GetAll(service))
                {
                    if ((u.InputTokens + u.OutputTokens) <= 0 || !seen.Add(u.Model))
                        continue;
                    var m = new AiLlmModel { Id = u.Model };
                    AiServiceBase.AddCatalogInfo([m]);
                    rows.Add(AiLlmModelEntry.From(service, icon, m, !services[i].IsModelAllowed(m.Id), u));
                }
            }
            return TableDataTools.GetTyped(req, rows, "LLM models");
        }

        /// <summary>
        /// Get a table with the image models of all AI services and their usage since the service started (<see cref="AiModelUsage"/>).
        /// A model that has been used is marked. Models that the <see cref="AiModelCatalog"/> marks as deprecated aren't included.
        /// </summary>
        /// <param name="req">The table request</param>
        /// <returns>The table</returns>
        [WebApi]
        [WebApiAuth(Roles.DevAdminOps)]
        [WebMenuTable(null, "Data/AiModels/Image", "Image models", "The image models of all AI services and their usage", null, 2)]
        public async Task<TypedTableData<AiImageModelEntry>> GetImageModelTable(TableDataRequest req)
        {
            var services = Services;
            var lists = await Task.WhenAll(services.Select(async s =>
            {
                try
                {
                    var models = await s.GetAllImageModels().ConfigureAwait(false);
                    return (models, edit: new HashSet<String>(models.Where(x => s.CanEditImages(x?.Id)).Select(x => x.Id), StringComparer.OrdinalIgnoreCase));
                }
                catch
                {
                    return (models: Array.Empty<AiImageModel>(), edit: new HashSet<String>());
                }
            })).ConfigureAwait(false);
            var rows = new List<AiImageModelEntry>();
            for (int i = 0; i < services.Length; ++i)
            {
                var service = services[i].Name;
                var icon = services[i].IconUrl;
                var (models, edit) = lists[i];
                var seen = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in models)
                {
                    if (String.IsNullOrEmpty(m?.Id) || !seen.Add(m.Id) || IsDeprecated(m.Id))
                        continue;
                    rows.Add(AiImageModelEntry.From(service, icon, m, edit.Contains(m.Id), !services[i].IsImageModelAllowed(m.Id), AiModelUsage.Get(service, m.Id)));
                }
                foreach (var u in AiModelUsage.GetAll(service))
                {
                    if ((u.Images <= 0) || !seen.Add(u.Model) || IsDeprecated(u.Model))
                        continue;
                    rows.Add(AiImageModelEntry.From(service, icon, new AiImageModel { Id = u.Model }, edit.Contains(u.Model), !services[i].IsImageModelAllowed(u.Model), u));
                }
            }
            return TableDataTools.GetTyped(req, rows, "Image models");
        }

        /// <summary>
        /// True if the catalog marks a model as deprecated
        /// </summary>
        static bool IsDeprecated(String model) => AiModelFeatures.IsDeprecated(AiModelCatalog.Get(model)?.Features);

        /// <summary>
        /// Get a table with the AI model catalog: the features, reasoning efforts, limits and costs of the models of all providers
        /// (the compiled list, updated in memory by the AI services). A model that an AI service of its provider doesn't allow is marked as blocked.
        /// </summary>
        /// <param name="req">The table request</param>
        /// <returns>The table</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        public TypedTableData<AiModelCatalogEntry> GetModelCatalogTable(TableDataRequest req)
        {
            var services = Services;
            var rows = AiModelCatalog.GetAll().Select(x =>
            {
                var blockedBy = services
                    .Where(s => String.Equals(s.ModelCatalogProvider, x.Provider, StringComparison.OrdinalIgnoreCase) && !s.IsModelAllowed(x.Id))
                    .Select(s => s.Name)
                    .ToArray();
                return AiModelCatalogEntry.From(x, blockedBy.Length > 0 ? String.Join(", ", blockedBy) : null);
            }).ToList();
            return TableDataTools.GetTyped(req, rows, "AI model catalog");
        }

        /// <summary>
        /// Get a table with every agent template that has been registered in this process (by an AI service or by a chat): the agent type,
        /// where it was added, its models, how many agents were created from it and how many are open now.
        /// </summary>
        /// <param name="req">The table request</param>
        /// <returns>The table</returns>
        [WebApi]
        [WebApiAuth(Roles.DevAdminOps)]
        [WebMenuTable(null, "Data/AiModels/Agents", "AI agent templates", "The agent templates that have been registered by the AI services and chats, and how many agents were created from them", null, 4)]
        public Task<TypedTableData<AiAgentTemplateEntry>> GetAgentTemplateTable(TableDataRequest req)
        {
            var rows = AiAgentTemplateRegistry.Items.Select(AiAgentTemplateEntry.From).ToList();
            return Task.FromResult(TableDataTools.GetTyped(req, rows, "AI agent templates"));
        }

        /// <summary>
        /// Get a table with everything the agents have stored in their own memories (<see cref="AiAgentMemory"/>)
        /// </summary>
        /// <param name="req">The table request</param>
        /// <returns>The table</returns>
        [WebApi]
        [WebApiAuth(Roles.DevAdminOps)]
        public async Task<TypedTableData<AiAgentMemoryRow>> GetAgentMemoryTable(TableDataRequest req)
        {
            var rows = new List<AiAgentMemoryRow>();
            foreach (var name in AiAgentMemory.Names)
                foreach (var x in await AiAgentMemory.Get(name).GetEntries().ConfigureAwait(false))
                    rows.Add(new AiAgentMemoryRow { Agent = name, Key = x.H.Key, Updated = new DateTime(x.H.Last, DateTimeKind.Utc), Desc = x.H.Desc, Value = x.V });
            return TableDataTools.GetTyped(req, rows, "AI agent memory");
        }

        #endregion//Tables

        #region Chats

        /// <summary>
        /// Get the AI service of a chat
        /// </summary>
        /// <param name="chatId">The chat id, ex: "Ai.AiChat"</param>
        /// <param name="providerChatId">The id of the chat in the service, ex: "AiChat"</param>
        /// <exception cref="ArgumentException">The chat isn't an AI chat</exception>
        AiServiceBase GetChatService(String chatId, out String providerChatId)
        {
            var i = chatId?.IndexOf('.') ?? -1;
            var service = i <= 0 ? null : Services.FirstOrDefault(x => String.Equals(x.Name, chatId.Substring(0, i), StringComparison.OrdinalIgnoreCase));
            if (service == null)
                throw new ArgumentException("Unknown AI chat id!", nameof(chatId));
            providerChatId = chatId.Substring(i + 1);
            return service;
        }

        /// <summary>
        /// Get the models that the user can select in an AI chat: the models that the AI services allow (their allow and block lists and cost limits),
        /// within the cost limit of the chat, that can call tools. The models that can't be selected now are marked with the reason:
        /// a conversation can't be moved to another provider, and the model must understand what the conversation contains (ex: images).
        /// </summary>
        /// <param name="chatId">The chat id, ex: "Ai.AiChat"</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>The models and the current reasoning effort</returns>
        /// <exception cref="HttpResponseException">409: the model of the chat can't be changed (by this user)</exception>
        [WebApi]
        public Task<AiChatModels> GetAiChatModels(String chatId, HttpServerRequest context)
            => GetChatService(chatId, out var id).GetChatModels(id, context);

        /// <summary>
        /// Get what the status line of an AI chat shows: its model, the reasoning effort and the estimated cost of the conversation.
        /// The push message "chat.aistatus" tells the clients that the cost changed, "chat.menus" that the model or the effort did.
        /// </summary>
        /// <param name="chatId">The chat id, ex: "Ai.AiChat"</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>The status, null if the chat doesn't show it (<see cref="AiChatModelOptions.StatusLine"/>)</returns>
        [WebApi]
        public AiChatStatus GetAiChatStatus(String chatId, HttpServerRequest context)
            => GetChatService(chatId, out var id).GetChatStatus(id, context);

        /// <summary>
        /// Change the model and / or the reasoning effort of an AI chat (validated: only what <see cref="GetAiChatModels"/> offers), the next user message uses it.
        /// </summary>
        /// <param name="request">The chat, the model and the reasoning effort</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>True when the chat uses it, false if it was ignored (only with <see cref="AiChatModelRequest.Restore"/>, else failures throw)</returns>
        /// <exception cref="HttpResponseException">409 with the reason: the model isn't available or can't continue the conversation, or an answer runs</exception>
        [WebApi]
        public async Task<bool> SetAiChatModel(AiChatModelRequest request, HttpServerRequest context)
        {
            ArgumentNullException.ThrowIfNull(request);
            var service = GetChatService(request.ChatId, out var id);
            if (request.Restore)
                return await service.RestoreChatModel(id, request, context).ConfigureAwait(false);
            await service.SetChatModel(id, request, context).ConfigureAwait(false);
            return true;
        }

        #endregion//Chats

        #region Catalog

        /// <summary>
        /// Download the compiled AI model catalog (the features and costs of the models of all providers) as json, made from the in memory catalog.
        /// Replace SysWeaver.AI/srcData/AiModels.json with it when a warning says that the embedded list is out of date.
        /// </summary>
        /// <param name="update">True to update the catalog from all AI services (their API's and the documentation pages) first</param>
        /// <returns>The json file</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiRaw]
        public async Task<MemoryFile> GetModelCatalogJson(bool update = false)
        {
            if (update)
                await Task.WhenAll(Services.Select(x => x.UpdateModelCatalog())).ConfigureAwait(false);
            return new MemoryFile(AiModelCatalog.FileName, HttpServerTools.JsonMime, AiModelCatalog.GetCompiledJson());
        }

        #endregion//Catalog
    }
}
