using System;
using System.Reflection;
using System.Threading.Tasks;
using SysWeaver.Chat;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{

    /// <summary>
    /// API agnostic base class for AI services.
    /// Implements the chat provider, the tool cache, commands, default tools etc.
    /// Derived classes implements the creation of sessions (and other API specific functionality).
    /// Note: WebApi methods must be declared in the derived classes (the url is based on the declaring type).
    /// The model pages of all AI services are served by <see cref="AiModelsService"/>, registered with the first AI service of a service manager.
    /// </summary>
    [AiToolPrefix("")]
    public abstract partial class AiServiceBase : IAiService, IDisposable
    {


        /// <inheritdoc />
        public override string ToString() => String.Concat("Chat name: ", Name.ToQuoted(), ", Default chat model: ", DefaultChatModel.ToQuoted());

        /// <summary>
        /// The message host used to report messages
        /// </summary>
        protected readonly IMessageHost Msg;

        /// <summary>
        /// Create an AI service
        /// </summary>
        /// <param name="sm">The service manager</param>
        /// <param name="p">The parameters (must be non-null)</param>
        /// <param name="msg">Message host (if null the service manager is used)</param>
        /// <param name="defaultName">The name of the chat provider if not specified in the parameters</param>
        /// <param name="defaultChatModel">The default chat model if not specified in the parameters</param>
        /// <param name="defaultImageModel">The default image model (text to image) if not specified in the parameters</param>
        /// <param name="defaultImageEditModel">The default image edit model (image to image) if not specified in the parameters, null to use the default image model</param>
        protected AiServiceBase(ServiceManager sm, AiServiceParams p, IMessageHost msg, String defaultName, String defaultChatModel, String defaultImageModel, String defaultImageEditModel = null)
        {
            msg = msg ?? sm;
            Msg = msg;
            Manager = sm;
            PerfMon = new PerfMonitor(defaultName);
            ConfiguredChatModel = String.IsNullOrWhiteSpace(p.DefaultChatModel) ? null : p.DefaultChatModel.Trim();
            FallbackChatModel = defaultChatModel;
            DefaultModelMinCost = p.DefaultModelMinCost;
            DefaultModelMaxCost = p.DefaultModelMaxCost;
            DefaultModelMaxMonths = p.DefaultModelMaxMonths;
            var n = p.ChatName;
            if (String.IsNullOrEmpty(n))
                n = defaultName;
            QrCode = sm?.TryGet<IQrCodeService>();
            Name = n;
            SessionChatPrefix = n + ".ChatSession.";
            DefaultReasoning = p.DefaultReasoning;
            OptimizePrompt = p.OptimizePrompt;
            MaxAgentsPerChat = p.MaxAgentsPerChat;
            Backoff = new AiBackoff(n, TimeSpan.FromSeconds(Math.Max(0, p.LimitPatienceSeconds)), GetLimit, msg);
            MaxAgentDepth = p.MaxAgentDepth;
            if (p.GenericAgent)
                AddAgentTemplate<GenericAgent>(new GenericAgentTemplate());
            SearchParams = p;
            if (p.WebSearch)
                AddAgentTemplate<WebSearchAgent>(new WebSearchAgentTemplate { Auth = p.WebSearchAuth });
            FileStoreParams = p;
            FileStoreLimits = AiFileStoreLimits.From(p, null);

            var m = p.DefaultImageModel;
            if (String.IsNullOrEmpty(m))
                m = defaultImageModel;
            DefaultImageModel = m;

            m = p.DefaultImageEditModel;
            if (String.IsNullOrEmpty(m))
                m = defaultImageEditModel;
            if (String.IsNullOrEmpty(m))
                m = DefaultImageModel;
            DefaultImageEditModel = m;
            DefaultImageWidth = p.DefaultImageWidth > 0 ? p.DefaultImageWidth : 1280;
            DefaultImageHeight = p.DefaultImageHeight > 0 ? p.DefaultImageHeight : 720;

            ImageGenLock = p.MaxConcurrentImages > 0 ? new AsyncLock(p.MaxConcurrentImages) : null;
            ChatLock = p.MaxConcurrentChats > 0 ? new AsyncLock(p.MaxConcurrentChats) : null;

            ModelFilter = new AiModelFilter(p.AllowedModels, p.BlockedModels, p.MaxReferenceCost, p.AllowUnknownCost);
            ImageModelFilter = new AiModelFilter(p.AllowedImageModels, p.BlockedImageModels);
            if ((ConfiguredChatModel != null) && !ModelFilter.IsAllowed(ConfiguredChatModel))
                Msg?.AddMessage(MessageLevels.Warning, $"{Name}: The default chat model {ConfiguredChatModel.ToQuoted()} isn't allowed (MaxReferenceCost / AllowUnknownCost / AllowedModels / BlockedModels), a model must be given for every session");

            Api = sm?.TryGet<ApiHttpServerModule>();

            AddCommand("help", CmdHelp, null, "Show all available commands");
            AddCommand("commands", CmdHelp, null, "Show all available commands");
            AddCommand("save", CmdSaveConversation, null, "Save the current conversation for training", ["debug"]);
            AddCommand("prompt", CmdShowPrompt, null, "Show the current system prompt", ["debug"]);
            AddCommand("clear", CmdClear, null, "Clear the current chat");
            AddAgentCommands();
            UserStorage = sm?.TryGet<IUserStorageService>();
            if (sm != null)
            {
                foreach (var x in sm.UniqueInstances)
                {
                    AddTools(x as IHaveAiTools);
                }
                sm.OnServiceAdded += Sm_OnServiceAdded;
                sm.OnServiceRemoved += Sm_OnServiceRemoved;
            }
            StartCatalogUpdates(p);
        }

        /// <summary>
        /// The model used when not supplying a model in a session: the configured one (<see cref="AiServiceParams.DefaultChatModel"/>), else the latest one in a cost range
        /// (it can change while the service runs, when a new model is found)
        /// </summary>
        public String DefaultChatModel => ConfiguredChatModel ?? SelectDefaultChatModel();

        /// <summary>
        /// The reasoning effort used when not supplying a reasoning effort in a session (can be configured)
        /// </summary>
        public AiReasoning DefaultReasoning { get; }

        /// <summary>
        /// If true, the chat sessions minimize the users' messages by default (<see cref="AiServiceParams.OptimizePrompt"/>)
        /// </summary>
        public bool OptimizePrompt { get; }

        /// <summary>
        /// The model used for image generation (text to image) when supplying an empty model (can be configured)
        /// </summary>
        public String DefaultImageModel { get; }

        /// <summary>
        /// The model used for image editing (image to image) when supplying an empty model (can be configured)
        /// </summary>
        public String DefaultImageEditModel { get; }

        /// <summary>
        /// The width in pixels of a generated image when no width is specified (can be configured)
        /// </summary>
        public int DefaultImageWidth { get; }

        /// <summary>
        /// The height in pixels of a generated image when no height is specified (can be configured)
        /// </summary>
        public int DefaultImageHeight { get; }

        /// <summary>
        /// Optional lock used to limit the number of concurrent chat requests
        /// </summary>
        protected readonly AsyncLock ChatLock;

        /// <summary>
        /// Optional lock used to limit the number of concurrent image generations
        /// </summary>
        protected readonly AsyncLock ImageGenLock;

        /// <summary>
        /// The user storage service, null if not available
        /// </summary>
        protected readonly IUserStorageService UserStorage;

        /// <summary>
        /// The service manager, null if the service wasn't created by a service manager
        /// </summary>
        protected readonly ServiceManager Manager;

        /// <summary>
        /// The service manager of the service, null if it wasn't created by one: what its chats and agents use (format converters, validators,
        /// other services)
        /// </summary>
        public ServiceManager OwnerManager => Manager;

        /// <summary>
        /// The QR code service, null if not available
        /// </summary>
        protected readonly IQrCodeService QrCode;

        /// <summary>
        /// The API http server module, null if not available
        /// </summary>
        protected readonly ApiHttpServerModule Api;

        /// <inheritdoc />
        public PerfMonitor PerfMon { get; }

        /// <summary>
        /// Release all resources of the service
        /// </summary>
        public virtual void Dispose()
        {
            StopCatalogUpdates();
            var sm = Manager;
            if (sm != null)
            {
                sm.OnServiceRemoved -= Sm_OnServiceRemoved;
                sm.OnServiceAdded -= Sm_OnServiceAdded;
                AiModelsService.Remove(sm, this);
                AiFileStoreService.Remove(sm, this);
            }
        }

        void Sm_OnServiceAdded(object arg1, ServiceInfo arg2)
        {
            AddTools(arg1 as IHaveAiTools);
            if (arg1 == this)
            {
                AiModelsService.Add(Manager, this);
                AiFileStoreService.Add(Manager, this);
            }
        }

        void Sm_OnServiceRemoved(object arg1, ServiceInfo arg2)
        {
            RemoveTools(arg1 as IHaveAiTools);
            if (arg1 == this)
            {
                AiModelsService.Remove(Manager, this);
                AiFileStoreService.Remove(Manager, this);
            }
        }


        /// <summary>
        /// Register tools from an instance (tools still have to be added to a session)
        /// </summary>
        /// <param name="a"></param>
        public void AddTools(IHaveAiTools a)
        {
            if (a == null)
                return;
            var t = a.GetType();
            var perfMonitor = PerfMon;
            var api = Api;
            foreach (var mm in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (mm.GetCustomAttribute<AiToolAttribute>() == null)
                    if (!(mm.GetCustomAttribute<AiUseAttribute>()?.Use ?? false))
                        continue;
                if (api.TryGetApi(mm, out var url))
                {
                    GetTool(url);
                    continue;
                }
                var fn = GetToolName(mm);
                var endPoint = ApiHttpEntry.Create(IoParams, a, mm, fn, perfMonitor, ApiHttpEntry.DefaultAuth, ApiHttpEntry.DefaultCachedCompression, ApiHttpEntry.DefaultCompression, ApiHttpEntry.DefaultLocationPrefix);
                GetTool(fn, endPoint, false);
            }
        }

        /// <summary>
        /// The API serialization parameters used by tools (json in and out)
        /// </summary>
        public static readonly ApiIoParams IoParams = AiTool.IoParams;

        /// <summary>
        /// Unregister tools from an instance
        /// </summary>
        /// <param name="a"></param>
        public void RemoveTools(IHaveAiTools a)
        {
            if (a == null)
                return;
            var t = a.GetType();
            var cache = ApiTools;
            foreach (var mm in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (mm.GetCustomAttribute<AiToolAttribute>() == null)
                    if (!(mm.GetCustomAttribute<AiUseAttribute>()?.Use ?? false))
                        continue;
                var fn = GetToolName(mm);
                cache.TryRemove(fn, out var _);
            }
        }

        #region Sessions

        /// <summary>
        /// Create a chat session (API specific).
        /// </summary>
        /// <param name="isPrivate">If true, this chat is user only</param>
        /// <param name="p">Optional parameters for this session, if null, the default will be used (can be a derived API specific type)</param>
        /// <param name="joinAuth">Optional comma separated list of required auth tokens</param>
        /// <param name="clearAuth">Auth required to clear the chat session</param>
        /// <param name="defaultTools">true to add some default tools for the AI to use (call AddDefaultTools)</param>
        /// <param name="memory">An optional memory implementation </param>
        /// <param name="optimizePrompt">True to minimize the users' messages sent to the model, false not to, null for <see cref="OptimizePrompt"/></param>
        /// <returns>A new chat session</returns>
        protected abstract IAiChatSession CreateAiChatSession(bool isPrivate, AiSessionParams p, String joinAuth, String clearAuth, bool defaultTools, IAiMemory memory, bool? optimizePrompt);

        /// <summary>
        /// Create a query session (API specific).
        /// </summary>
        /// <param name="p">Optional parameters for this session, if null, the default will be used (can be a derived API specific type)</param>
        /// <returns>A new query session</returns>
        protected abstract IAiQuerySession CreateAiQuerySession(AiSessionParams p);

        IAiChatSession IAiService.CreateChatSession(bool isPrivate, AiSessionParams p, String joinAuth, String clearAuth, bool defaultTools, IAiMemory memory, bool? optimizePrompt)
            => NewChatSession(isPrivate, p, joinAuth, clearAuth, defaultTools, memory, optimizePrompt);

        /// <summary>
        /// Create a chat session (<see cref="CreateAiChatSession"/>) that records its usage and knows this service and its reasoning effort (used by agents)
        /// </summary>
        internal IAiChatSession NewChatSession(bool isPrivate, AiSessionParams p, String joinAuth, String clearAuth, bool defaultTools, IAiMemory memory, bool? optimizePrompt)
        {
            var s = RecordUsage(CreateAiChatSession(isPrivate, p, joinAuth, clearAuth, defaultTools, memory, optimizePrompt));
            if (s is AiChatSessionBase b)
            {
                b.OwnerService = this;
                b.Reasoning = p?.Reasoning;
                b.FileStoreLimits = AiFileStoreLimits.From(FileStoreParams, p);
            }
            return s;
        }

        /// <summary>
        /// The parameters that the limits of the chat file stores are made from
        /// </summary>
        readonly AiServiceParams FileStoreParams;

        /// <summary>
        /// The limits of the file store of a chat of this service that has no session parameters (<see cref="AiServiceParams.FileStoreMemoryMB"/> ...)
        /// </summary>
        internal readonly AiFileStoreLimits FileStoreLimits;

        IAiQuerySession IAiService.CreateQuerySession(AiSessionParams p)
            => RecordUsage(CreateAiQuerySession(p));

        IAiQuerySession IAiService.CreateQuerySession(String model)
            => RecordUsage(CreateAiQuerySession(new AiSessionParams { Model = model }));

        /// <summary>
        /// Have the queries of a session recorded in the usage statistics of this service (<see cref="AiModelUsage"/>).
        /// Every query session a service gives out is recorded: a provider's own CreateQuerySession methods return them through this.
        /// </summary>
        /// <param name="session">The session</param>
        /// <returns>The session</returns>
        protected T RecordUsage<T>(T session) where T : class, IAiQuerySession
        {
            if (session is AiQuerySessionBase b)
            {
                b.UsageService = Name;
                b.Backoff = Backoff;
            }
            return session;
        }

        /// <summary>
        /// Sends the requests of this service: one that the provider refuses for now is sent again later
        /// </summary>
        protected readonly AiBackoff Backoff;

        /// <summary>
        /// Read an exception of a request to the provider: can it be sent again later (<see cref="AiBackoff"/>)? Override it to read the exceptions of the provider's library.
        /// </summary>
        /// <param name="ex">The exception</param>
        /// <returns>Null if sending it again doesn't help</returns>
        protected virtual AiLimit GetLimit(Exception ex) => (ex as AiLimitException)?.Limit ?? AiLimit.FromConnection(ex);

        /// <summary>
        /// Record generated or edited images in the usage statistics of this service (<see cref="AiModelUsage"/>)
        /// </summary>
        /// <param name="model">The model id</param>
        /// <param name="request">The request that the images were made for, null if none (the user of the current <see cref="AiUsageScope"/> is used)</param>
        /// <param name="count">The number of images</param>
        protected void RecordImageUse(String model, HttpServerRequest request = null, int count = 1)
            => AiModelUsage.RecordImages(Name, model, count, request?.Session?.Auth?.Username);

        /// <summary>
        /// Add the default tools to a chat session, override to add API specific tools (call the base).
        /// </summary>
        /// <param name="s">The chat session</param>
        protected virtual void AddDefaultTools(IAiChatSession s)
        {
            AddTool_GetPredefinedImage(s);
            AddTool_GetFileExtensionIcon(s);
            AddTool_GetCountryFlagIcon(s);
            //AddTool_BuildLogo(s);
            AddTool_BuildQrCode(s);
            AddTool_BuildTable(s);
            AddTool_BuildData(s);

            AddTool_DisplayUrl(s);
            AddTool_AddDocumentSupport(s);
            //  (the agents of the service: at least the generic one)
            if (MaxAgentDepth > 0 && MaxAgentsPerChat > 0)
                AddTool_AddAgentSupport(s);
            AddTool_WebSearch(s);
            AddTool_Calculate(s);
            AddTool_ElapsedTime(s);
            //AddTool_DisplayData(s);
            //AddTool_DisplayTable(s);

            AddTool_BuildGraph(s);

            AddTool_BuildMap(s);
            AddTool_Store(s);

            AddTool_ValidateRestApiCall(s);

            //AddTool_DisplayGraph(s);
        }

        /// <summary>
        /// Chat session for debugging, only use to test server connection etc (should be exposed as a WebApi by the derived class).
        /// </summary>
        /// <param name="prompt">Some prompt</param>
        /// <param name="context">The request</param>
        /// <returns>Some response</returns>
        protected Task<String> InternalChatSession(String prompt, HttpServerRequest context)
        {
            var key = Name + "DebugSession";
            if (!context.Session.TryGet<IAiChatSession>(key, out var s))
            {
                s = CreateAiChatSession(true, null, "Debug", "Debug", true, null, null);
                s.ChatId = key;
                context.Session.TryAdd(key, s);
            }
            return s.Complete(prompt, context);
        }

        #endregion//Sessions

        #region Images

        /// <summary>
        /// Store a generated image (in the file store of the chat, else in the user storage if available, else as message data) and return an url to it.
        /// Typically used by image generation tools.
        /// </summary>
        /// <param name="c">The tool context</param>
        /// <param name="request">The request</param>
        /// <param name="png">The png image data</param>
        /// <param name="title">The title of the image (used as the filename)</param>
        /// <returns>An url to the image</returns>
        protected async Task<String> StoreGeneratedImage(IAiToolContext c, HttpServerRequest request, ReadOnlyMemory<Byte> png, String title)
        {
            var us = UserStorage;
            var filename = title ?? "Image";
            //  Outside of an AI chat (ex: over MCP) there is no chat session, the image is attached to the tool result
            if (c is not AiToolContext ac)
                return c.AddMessageFile("image/png", png, filename);
            //  In a chat with other users the image goes to the copies that every user of the chat can read
            if (ac.FileStore is AiFileStore store)
            {
                var s0 = ac.Session;
                var target = s0.IsPrivate ? store : store.GetSharedCopies(s0.JoinAuth ?? []);
                return await target.AddFile(filename + ".png", "image/png", png, false, CreatedBy(ac)).ConfigureAwait(false);
            }
            if (us == null)
            {
                var data = "data:image/png;base64," + Convert.ToBase64String(png.Span);
                return c.AddMessageFile("image/png", data, filename);
            }
            var s = ac.Session;
            if (s.IsPrivate)
                return "../" + await us.StorePrivateFile(request, filename + ".png", png).ConfigureAwait(false);
            return "../" + await us.StorePublicFile(request, filename + ".png", png, String.Join(',', s.JoinAuth)).ConfigureAwait(false);
        }

        #endregion//Images

    }


}
