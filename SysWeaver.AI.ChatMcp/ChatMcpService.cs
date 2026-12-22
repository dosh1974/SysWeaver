using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Data;
using SysWeaver.MicroService;

namespace SysWeaver.AI
{
    /// <summary>
    /// Lets MCP clients use the large language models of all registered AI services (<see cref="IAiService"/>):
    /// list the models (<see cref="GetLlmModels"/>) and complete a single prompt (<see cref="Complete"/>).
    /// The two methods are registered as tools ("ChatMcpGetLlmModels" and "ChatMcpComplete") of a <see cref="McpService"/> (<see cref="ChatMcpParams.McpInstance"/>),
    /// also when that service is registered after this one. They are not web API's.
    /// The model list (and the lookup used to find the service of a model) is updated periodically and when an AI service is registered or unregistered.
    /// The auth of both tools is <see cref="ChatMcpParams.Auth"/>.
    /// </summary>
    [WebApiUrl("ChatMcp")]
    public sealed class ChatMcpService : IDisposable
    {
        /// <inheritdoc/>
        public override string ToString() => "Provides the language models of all AI services as MCP tools";

        /// <summary>
        /// Create the service
        /// </summary>
        /// <param name="manager">The service manager, used to find the AI services</param>
        /// <param name="p">The parameters</param>
        public ChatMcpService(ServiceManager manager, ChatMcpParams p = null)
        {
            ArgumentNullException.ThrowIfNull(manager);
            p = p ?? new ChatMcpParams();
            Manager = manager;
            McpInstance = String.IsNullOrEmpty(p.McpInstance) ? null : p.McpInstance;
            Auth = AuthTools.GetList(p.Auth);
            manager.OnServiceAdded += OnServiceAdded;
            manager.OnServiceRemoved += OnServiceRemoved;
            var mcp = manager.TryGet<McpService>(McpInstance);
            if (mcp != null)
                RegisterTools(mcp);
            else
                manager.AddMessage(String.Concat("No McpService ", (McpInstance == null ? "" : McpInstance.ToQuoted() + " "), "is registered yet, the tools are added when it is"), MessageLevels.Debug);
            White = GetSet(p.ModelWhiteList);
            Black = GetSet(p.ModelBlackList);
            var refreshMs = Math.Max(10, p.RefreshSeconds) * 1000;
            Updater = new PeriodicTask((Func<Task<bool>>)PeriodicUpdate, refreshMs, true, true, false);
        }

        static IReadOnlySet<String> GetSet(String[] t)
        {
            if (t == null)
                return null;
            var d = new HashSet<String>(StringComparer.Ordinal);
            foreach (var x in t)
            {
                var k = x.FastTrimToLower();
                if (k.Length != 0)
                    d.Add(k);
            }
            return d.Count <= 0 ? null : d.Freeze();
        }

        readonly IReadOnlySet<String> White;
        readonly IReadOnlySet<String> Black;
        readonly IReadOnlyList<String> Auth;

        /// <inheritdoc/>
        public void Dispose()
        {
            var m = Manager;
            m.OnServiceAdded -= OnServiceAdded;
            m.OnServiceRemoved -= OnServiceRemoved;
            UnregisterTools(null);
            Updater.Dispose();
        }

        readonly ServiceManager Manager;
        readonly PeriodicTask Updater;

        #region Tool registration

        /// <summary>
        /// The instance name of the McpService to register the tools with, null for any
        /// </summary>
        readonly String McpInstance;

        /// <summary>
        /// The McpService that the tools are registered with, null if none
        /// </summary>
        McpService Mcp;

        /// <summary>
        /// The names of the methods that are registered as tools
        /// </summary>
        static readonly String[] ToolMethods = [nameof(GetLlmModels), nameof(Complete)];

        readonly Lock ToolLock = new Lock();

        /// <summary>
        /// Register the tools with a McpService (if they aren't registered with one already)
        /// </summary>
        void RegisterTools(McpService mcp)
        {
            lock (ToolLock)
            {
                if (Mcp != null)
                    return;
                Mcp = mcp;
                var type = GetType();
                foreach (var name in ToolMethods)
                {
                    var method = type.GetMethod(name);
                    if (!mcp.AddTool(this, method, null, Auth))
                        Manager.AddMessage(String.Concat("Failed to add the MCP tool ", AiTool.GetToolName(method).ToQuoted()), MessageLevels.Warning);
                }
            }
        }

        /// <summary>
        /// Unregister the tools
        /// </summary>
        /// <param name="mcp">Only unregister if the tools are registered with this McpService, null to always unregister</param>
        /// <returns>True if the tools were unregistered</returns>
        bool UnregisterTools(McpService mcp)
        {
            lock (ToolLock)
            {
                var current = Mcp;
                if (current == null)
                    return false;
                if ((mcp != null) && !ReferenceEquals(current, mcp))
                    return false;
                Mcp = null;
                var type = GetType();
                foreach (var name in ToolMethods)
                    current.RemoveTool(AiTool.GetToolName(type.GetMethod(name)));
                return true;
            }
        }

        bool IsMcpMatch(ServiceInfo info)
            => (McpInstance == null) || String.Equals(McpInstance, info.Name, StringComparison.Ordinal);

        void OnServiceAdded(Object instance, ServiceInfo info)
        {
            if (instance is IAiService)
                Update().RunAsync();
            if ((instance is McpService mcp) && IsMcpMatch(info))
                RegisterTools(mcp);
        }

        void OnServiceRemoved(Object instance, ServiceInfo info)
        {
            if (instance is IAiService)
                Update().RunAsync();
            //  Move the tools to another matching McpService (if any)
            if ((instance is McpService mcp) && UnregisterTools(mcp))
            {
                var next = Manager.GetAllInfo<McpService>(ServiceInstanceTypes.LocalOnly, ServiceInstanceOrders.Newest)
                    .FirstOrDefault(x => !ReferenceEquals(x.Key, mcp) && IsMcpMatch(x.Value)).Key;
                if (next != null)
                    RegisterTools(next);
            }
        }

        #endregion//Tool registration

        #region Model lookup

        /// <summary>
        /// A model and the service that provides it
        /// </summary>
        sealed class ModelEntry
        {
            public ModelEntry(ChatMcpLlmModel model, IAiService service)
            {
                Model = model;
                Service = service;
            }

            public readonly ChatMcpLlmModel Model;
            public readonly IAiService Service;
        }

        /// <summary>
        /// The result of an update (never changed once published)
        /// </summary>
        sealed class ModelData
        {
            /// <summary>
            /// The models of all services, without the deprecated ones
            /// </summary>
            public ChatMcpLlmModel[] Models;

            /// <summary>
            /// Key = <see cref="GetKey"/> of (Provider, Instance, Model), (null, Instance, Model), (Provider, null, Model) and (null, null, Model)
            /// </summary>
            public Dictionary<String, ModelEntry> Lookup;

            /// <summary>
            /// Key = <see cref="GetKey"/> of (Provider, Instance, null), (null, Instance, null), (Provider, null, null) and (null, null, null), used when no model is requested
            /// </summary>
            public Dictionary<String, IAiService> Services;
        }

        /// <summary>
        /// The latest model data, null until the first update has completed
        /// </summary>
        volatile ModelData Data;

        /// <summary>
        /// Completed when the first update has completed
        /// </summary>
        readonly TaskCompletionSource FirstUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Prevents concurrent updates
        /// </summary>
        readonly SemaphoreSlim UpdateLock = new SemaphoreSlim(1, 1);

        /// <summary>
        /// Separates the parts of a lookup key (a char that isn't used in type names, instance names or model ids)
        /// </summary>
        const Char KeySeparator = '\u001F';

        /// <summary>
        /// Get the lookup key of a provider (the type name of the AI service), instance name and model id: "Provider_Instance_Model", where a null or empty part matches any value.
        /// The lookup is case insensitive.
        /// </summary>
        /// <param name="provider">The type name of the AI service, null or empty for any</param>
        /// <param name="instance">The instance name of the AI service, null or empty for any</param>
        /// <param name="model">The model id, null or empty for no model (the service lookup)</param>
        /// <returns>The key</returns>
        static String GetKey(String provider, String instance, String model)
            => String.Concat(provider, KeySeparator.ToString(), instance, KeySeparator.ToString(), model);

        async Task<bool> PeriodicUpdate()
        {
            await Update().ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Get the models of all registered (local) AI services and build the lookups.
        /// If a key is shared by models of several services, the newest service wins (same as the service manager).
        /// </summary>
        async Task Update()
        {
            await UpdateLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var services = Manager.GetAllInfo<IAiService>(ServiceInstanceTypes.LocalOnly, ServiceInstanceOrders.Newest).ToArray();
                var modelLists = await Task.WhenAll(services.Select(x => GetModels(x.Key, x.Value))).ConfigureAwait(false);
                var models = new List<ChatMcpLlmModel>();
                var lookup = new Dictionary<String, ModelEntry>(StringComparer.OrdinalIgnoreCase);
                var serviceLookup = new Dictionary<String, IAiService>(StringComparer.OrdinalIgnoreCase);
                var count = services.Length;

                var white = White;
                var black = Black;
                for (int i = 0; i < count; ++i)
                {
                    var service = services[i].Key;
                    var provider = service.GetType().Name;
                    var instance = services[i].Value.Name;
                    serviceLookup.TryAdd(GetKey(provider, instance, null), service);
                    serviceLookup.TryAdd(GetKey(provider, null, null), service);
                    serviceLookup.TryAdd(GetKey(null, instance, null), service);
                    serviceLookup.TryAdd(GetKey(null, null, null), service);
                    foreach (var m in modelLists[i])
                    {
                        var id = m?.Id;
                        if (String.IsNullOrEmpty(id))
                            continue;
                        if (white != null)
                        {
                            if (!white.Contains(id.FastTrimToLower()))
                                continue;
                        }else
                        {
                            if (black != null)
                                if (black.Contains(id.FastTrimToLower()))
                                    continue;
                        }
                        var model = ChatMcpLlmModel.From(m, provider, instance);
                        //  A deprecated model isn't listed, but can still be asked for by id
                        if (!AiModelFeatures.IsDeprecated(m.Features))
                            models.Add(model);
                        var e = new ModelEntry(model, service);
                        lookup.TryAdd(GetKey(provider, instance, id), e);
                        lookup.TryAdd(GetKey(provider, null, id), e);
                        lookup.TryAdd(GetKey(null, instance, id), e);
                        lookup.TryAdd(GetKey(null, null, id), e);
                    }
                }
                Data = new ModelData
                {
                    Models = models.ToArray(),
                    Lookup = lookup,
                    Services = serviceLookup,
                };
            }
            catch (Exception ex)
            {
                Manager.AddMessage("Failed to update the AI models", ex, MessageLevels.Warning);
                //  Callers waiting for the first update get an empty list instead of waiting for the next update
                if (Data == null)
                    Data = new ModelData
                    {
                        Models = [],
                        Lookup = new Dictionary<String, ModelEntry>(StringComparer.OrdinalIgnoreCase),
                        Services = new Dictionary<String, IAiService>(StringComparer.OrdinalIgnoreCase),
                    };
            }
            finally
            {
                FirstUpdate.TrySetResult();
                UpdateLock.Release();
            }
        }

        /// <summary>
        /// Get the models of a service, an empty list if that fails (the failure is logged)
        /// </summary>
        async Task<AiLlmModel[]> GetModels(IAiService service, ServiceInfo info)
        {
            try
            {
                return (await service.GetLlmModels().ConfigureAwait(false)) ?? [];
            }
            catch (Exception ex)
            {
                Manager.AddMessage(String.Concat("Failed to get the models of the AI service ", info.GetUniqueName()), ex, MessageLevels.Warning);
                return [];
            }
        }

        /// <summary>
        /// Get the latest model data (waits for the first update)
        /// </summary>
        async Task<ModelData> GetData()
        {
            var d = Data;
            if (d != null)
                return d;
            await FirstUpdate.Task.ConfigureAwait(false);
            return Data;
        }

        #endregion//Model lookup

        /// <summary>
        /// List the large language models (chat / text generation) of all registered AI services.
        /// Use the Provider, Instance and Id of a model as the Provider, Instance and Model of a <see cref="Complete"/> request.
        /// Models that their provider has deprecated aren't listed.
        /// The list is updated periodically (and when an AI service is registered or unregistered).
        /// </summary>
        /// <returns>All models, ordered by service (newest first)</returns>
        public async Task<ChatMcpLlmModel[]> GetLlmModels()
            => (await GetData().ConfigureAwait(false)).Models;



        /// <summary>
        /// Get a table with all available LLM models
        /// </summary>
        /// <param name="req"></param>
        /// <returns></returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        public async Task<TypedTableData<ChatMcpLlmModel>> GetLlmModelTable(TableDataRequest req)
            => TableDataTools.GetTyped(req, await GetLlmModels().ConfigureAwait(false), "Chat Mcp LLM models");


        /// <summary>
        /// Complete a single prompt (with an optional system prompt and attached files) using one of the models listed by <see cref="GetLlmModels"/>.
        /// The model is found by Provider, Instance and Model, where an empty Provider or Instance matches any service that has the model.
        /// Without a Model the default chat model of the service selected by Provider and / or Instance is used.
        /// A model that isn't listed is still passed to the service if Provider or Instance selects a service.
        /// </summary>
        /// <param name="request">The request, ex: { "Model": "gpt-4.1", "Prompt": "Write a haiku about the sea" }</param>
        /// <returns>The response text, or an error text</returns>
        [WebApi]
        [WebApiAuth(Roles.Debug)]
        public async Task<ChatMcpResponse> Complete(ChatMcpRequest request)
        {
            try
            {
                if (request == null)
                    return Error("No request supplied!");
                if (String.IsNullOrWhiteSpace(request.Prompt) && ((request.Files?.Length ?? 0) <= 0))
                    return Error("No prompt or files supplied!");
                var provider = request.Provider?.Trim();
                var instance = request.Instance?.Trim();
                var model = request.Model?.Trim();
                var data = await GetData().ConfigureAwait(false);
                IAiService service;
                if (String.IsNullOrEmpty(model))
                {
                    if (!data.Services.TryGetValue(GetKey(provider, instance, null), out service))
                        return Error(String.Concat("No AI service found for provider ", (provider ?? "").ToQuoted(), " and instance ", (instance ?? "").ToQuoted(), '!'));
                    model = null;
                }
                else
                {
                    if (data.Lookup.TryGetValue(GetKey(provider, instance, model), out var e))
                    {
                        service = e.Service;
                        model = e.Model.Id;
                    }
                    else
                    {
                        var anyService = String.IsNullOrEmpty(provider) && String.IsNullOrEmpty(instance);
                        if (anyService || !data.Services.TryGetValue(GetKey(provider, instance, null), out service))
                            return Error(String.Concat("No model named ", model.ToQuoted(), " found for provider ", (provider ?? "").ToQuoted(), " and instance ", (instance ?? "").ToQuoted(), ", use GetLlmModels to list the models!"));
                    }
                }
                var message = new AiCompletionMessage
                {
                    Role = AiCompletionRoles.User,
                    Text = request.Prompt ?? "",
                    Parts = ToParts(request.Files),
                };
                var completion = new AiCompletionRequest
                {
                    Model = model,
                    SystemPrompt = String.IsNullOrWhiteSpace(request.SystemPrompt) ? null : request.SystemPrompt,
                    Temperature = request.Temperature,
                    MaxTokens = request.MaxTokens,
                    Reasoning = request.Reasoning,
                    ToolChoice = AiCompletionToolChoices.None,
                };
                completion.Messages.Add(message);
                var result = await service.Complete(completion).ConfigureAwait(false);
                return new ChatMcpResponse
                {
                    Response = result.Text ?? "",
                };
            }
            catch (Exception ex)
            {
                return Error(ex.Message);
            }
        }

        static ChatMcpResponse Error(String text)
            => new ChatMcpResponse
            {
                ErrorText = text,
            };

        #region File conversion

        /// <summary>
        /// The mime type used for data without a mime type or a known file extension
        /// </summary>
        const String DefaultMime = "application/octet-stream";

        static bool IsImage(String mime) => mime?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ?? false;

        static bool IsText(String mime) => mime?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ?? false;

        /// <summary>
        /// Convert attached files to completion message parts
        /// </summary>
        /// <param name="files">The files, can be null</param>
        /// <returns>The parts, null if there are no files</returns>
        static List<AiContentPart> ToParts(MemoryFile[] files)
        {
            var l = files?.Length ?? 0;
            if (l <= 0)
                return null;
            var parts = new List<AiContentPart>(l);
            for (int i = 0; i < l; ++i)
            {
                var f = files[i];
                if (f == null)
                    continue;
                parts.Add(ToPart(f));
            }
            return parts.Count > 0 ? parts : null;
        }

        /// <summary>
        /// Convert a file (or a link) to a completion message part: images become image parts, text files text parts and other files file parts.
        /// </summary>
        /// <param name="f">The file</param>
        /// <returns>The part</returns>
        /// <exception cref="Exception">The file has neither data nor a valid url</exception>
        static AiContentPart ToPart(MemoryFile f)
        {
            var name = f.Name;
            var data = f.Data;
            var mime = f.Mime;
            if (data == null)
            {
                if (String.IsNullOrWhiteSpace(name))
                    throw new Exception("A file has neither data nor an url!");
                name = name.Trim();
                if (name.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var d = MemoryFile.FromDataUri(name);
                    name = d.Name;
                    data = d.Data;
                    mime = d.Mime;
                }
                else
                {
                    if (!Uri.TryCreate(name, UriKind.Absolute, out var uri))
                        throw new Exception(String.Concat("The file link ", name.ToQuoted(), " isn't an absolute url!"));
                    if (String.IsNullOrEmpty(mime))
                        mime = MimeTypeMap.GetMimeFromUrl(name, false).Item1;
                    return IsImage(mime) ? AiContentPart.CreateImagePart(uri) : AiContentPart.CreateFilePart(uri, mime);
                }
            }
            if (String.IsNullOrEmpty(mime))
                mime = String.IsNullOrEmpty(name) ? DefaultMime : MimeTypeMap.GetMimeFromUrl(name, false).Item1;
            if (IsImage(mime))
                return AiContentPart.CreateImagePart(BinaryData.FromBytes(data), mime);
            if (IsText(mime))
            {
                var text = Encoding.UTF8.GetString(data);
                return AiContentPart.CreateTextPart(String.IsNullOrEmpty(name) ? text : String.Concat("File ", name.ToQuoted(), ":\n", text));
            }
            return AiContentPart.CreateFilePart(BinaryData.FromBytes(data), mime, String.IsNullOrEmpty(name) ? "file" : name);
        }

        #endregion//File conversion
    }
}
