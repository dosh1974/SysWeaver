using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Chat;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// Gives every logged in user a private AI chat: when a user logs in, a chat session is created in the http session of the user
    /// (with the tools of the configured services), and removed when the user logs out.
    /// </summary>
    [WebMenuEmbedded(null, "AiChat", "AI chat", "chat/Chat.html?id=Ai.AiChat", "Your private chat with the AI", "IconChat", 1, "")]
    [WebMenuEmbedded(null, "MyFiles", "My files", "userStorage/index.html", "Your stored files and links (created by the AI tools, shared, exported etc)", "IconFolderShared", 8, "", false, nameof(HaveUserStorage))]
    public sealed class UserAiChatService : IDisposable
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat("Chat ", ChatName.ToQuoted(), ", model: ", (Params.Model ?? "default").ToQuoted());

        /// <summary>
        /// Create the service.
        /// </summary>
        /// <param name="manager">The service manager, must contain an AI service (<see cref="IAiService"/>)</param>
        /// <param name="p">The parameters, null to use the defaults</param>
        public UserAiChatService(ServiceManager manager, UserAiChatParams p = null)
        {
            ArgumentNullException.ThrowIfNull(manager);
            p = p ?? new UserAiChatParams();
            Params = p;
            Manager = manager;
            ChatName = String.IsNullOrEmpty(p.ChatName) ? "AiChat" : p.ChatName;
            Ai = String.IsNullOrEmpty(p.AiInstance) ? manager.Get<IAiService>() : manager.Get<IAiService>(p.AiInstance);
            Memory = manager.TryGet<IAiMemory>();
            UserStorage = manager.TryGet<IUserStorageService>();
            var ts = p.ToolServices;
            ToolServices = ts == null ? null : ReadOnlyData.Set(StringComparer.Ordinal, ts);
            manager.OnServiceAdded += Manager_OnServiceAdded;
            manager.OnServiceRemoved += Manager_OnServiceRemoved;
            SetHttpServer(manager.TryGet<HttpServerBase>());
        }

        /// <summary>
        /// Stop creating chats.
        /// </summary>
        public void Dispose()
        {
            Manager.OnServiceAdded -= Manager_OnServiceAdded;
            Manager.OnServiceRemoved -= Manager_OnServiceRemoved;
            SetHttpServer(null);
        }

        readonly UserAiChatParams Params;
        readonly ServiceManager Manager;
        readonly IAiService Ai;
        readonly IAiMemory Memory;
        IUserStorageService UserStorage;
        HttpServerBase HttpServer;

        /// <summary>
        /// The type names of the services whose tools are added, null for all
        /// </summary>
        readonly IReadOnlySet<String> ToolServices;

        /// <summary>
        /// The name of the chat in the http session of a user
        /// </summary>
        public readonly String ChatName;

        Task<bool> HaveUserStorage(HttpServerRequest context) => Task.FromResult(Volatile.Read(ref UserStorage) != null);

        void Manager_OnServiceAdded(Object instance, ServiceInfo info)
        {
            if (instance is HttpServerBase h)
                SetHttpServer(h, true);
            if (instance is IUserStorageService us)
                Interlocked.CompareExchange(ref UserStorage, us, null);
        }

        void Manager_OnServiceRemoved(Object instance, ServiceInfo info)
        {
            if ((instance is HttpServerBase h) && ReferenceEquals(h, HttpServer))
                SetHttpServer(Manager.TryGet<HttpServerBase>());
            if (instance is IUserStorageService us)
                Interlocked.CompareExchange(ref UserStorage, Manager.TryGet<IUserStorageService>(), us);
        }

        void SetHttpServer(HttpServerBase h, bool onlyIfNone = false)
        {
            lock (Params)
            {
                var prev = HttpServer;
                if (onlyIfNone && (prev != null))
                    return;
                if (ReferenceEquals(prev, h))
                    return;
                if (prev != null)
                {
                    prev.OnLogin -= HttpServer_OnLogin;
                    prev.OnLogout -= HttpServer_OnLogout;
                }
                HttpServer = h;
                if (h != null)
                {
                    h.OnLogin += HttpServer_OnLogin;
                    h.OnLogout += HttpServer_OnLogout;
                }
            }
        }

        void HttpServer_OnLogout(HttpServerRequest request)
            => Ai.RemoveChatSession(ChatName, request);

        void HttpServer_OnLogin(HttpSession session)
        {
            try
            {
                var request = new CustomHttpServerRequest();
                request.Init(session);
                var s = CreateChat();
                Ai.AddChatSession(s, ChatName, request);
                var w = Params.Welcome;
                if (String.IsNullOrEmpty(w))
                    return;
                var user = "**" + AiTools.MdEscape(ChatTools.GetUsername(session)) + "**";
                Ai.SendMessageAs(ChatName, request, new ChatMessageBody
                {
                    Text = w.Replace("${User}", user, StringComparison.OrdinalIgnoreCase),
                    Format = ChatMessageFormats.MarkDown,
                }, s.AgentName, s.AgentImageUrl, session.Auth?.Guid);
            }
            catch (Exception ex)
            {
                Manager.AddMessage("UserAiChat: failed to create the chat of " + session?.Auth?.Username.ToQuoted(), ex, MessageLevels.Warning);
            }
        }

        /// <summary>
        /// Create a chat session with the configured settings and tools.
        /// </summary>
        IAiChatSession CreateChat()
        {
            var p = Params;
            var c = Ai.CreateChatSession(true, new AiSessionParams
            {
                Model = String.IsNullOrEmpty(p.Model) ? null : p.Model,
                Reasoning = p.Reasoning,
            }, "", "", p.DefaultTools, Memory);
            if (p.Temperature >= 0)
                c.Temperature = Math.Min(2.0f, p.Temperature);
            if (!String.IsNullOrEmpty(p.SystemPrompt))
                c.SystemPrompt = p.SystemPrompt;
            if (!String.IsNullOrEmpty(p.AgentName))
                c.AgentName = p.AgentName;
            if (!String.IsNullOrEmpty(p.AgentImageUrl))
                c.AgentImageUrl = p.AgentImageUrl;
            if (p.ModelMenu || p.ReasoningMenu || p.StatusLine)
                c.ModelOptions = new AiChatModelOptions
                {
                    ModelMenu = p.ModelMenu,
                    ReasoningMenu = p.ReasoningMenu,
                    StatusLine = p.StatusLine,
                    MaxReferenceCost = p.MaxUserReferenceCost,
                };
            AddTools(c);
            if (p.LookTool)
                c.AddTool(this, Method_LookAtImage, nameof(LookAtImage));
            return c;
        }

        static readonly MethodInfo Method_LookAtImage = typeof(UserAiChatService).GetMethod(nameof(LookAtImage), BindingFlags.NonPublic | BindingFlags.Instance);

        /// <summary>
        /// Look at an image and get an answer to a question about it: a render, a drawing or a generated image of another tool (to check it before
        /// you show it), or an image that the user names by its url.
        /// </summary>
        /// <param name="args">The image and the question.</param>
        /// <param name="request"></param>
        /// <returns>What is seen.</returns>
        [AiTool("👀")]
        async Task<String> LookAtImage(LookAtImageArgs args, HttpServerRequest request)
        {
            if (String.IsNullOrWhiteSpace(args?.Url))
                throw new ArgumentException("No image url");
            var f = await AiImageTools.LoadImage(args.Url.Trim(), request).ConfigureAwait(false);
            var chat = (request?.Properties != null && request.Properties.TryGetValue(AiServiceBase.RequestAiToolContext, out var o) ? o as AiToolContext : null)?.Session as AiChatSessionBase;
            //  (the service of the chat's model: the user may have selected a model of another AI service)
            return await AgentLook.Ask(chat?.ModelAiService ?? Ai, chat?.Model, f.Data, AiImageTools.GetImageMime(f.Data) ?? f.Mime, null, args.Question, request).ConfigureAwait(false);
        }

        /// <summary>
        /// Add the tools of the configured services to a chat session.
        /// </summary>
        void AddTools(IAiChatSession c)
        {
            var filter = ToolServices;
            if ((filter != null) && (filter.Count <= 0))
                return;
            foreach (var x in Manager.UniqueInstances)
            {
                //  AI services register their own tools (the default tools)
                if ((x is not IHaveAiTools) || (x is IAiService))
                    continue;
                var t = x.GetType();
                if ((filter != null) && !filter.Contains(t.Name) && !filter.Contains(t.FullName))
                    continue;
                foreach (var m in AiTool.GetToolMethods(t))
                {
                    try
                    {
                        c.AddTool(x, m);
                    }
                    catch (Exception ex)
                    {
                        Manager.AddMessage(String.Concat("UserAiChat: failed to add the tool ", t.Name, ".", m.Name), ex, MessageLevels.Warning);
                    }
                }
            }
        }

    }
}
