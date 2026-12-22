using CommunityToolkit.HighPerformance;
using HtmlAgilityPack;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using SysWeaver;
using SysWeaver.AI;
using SysWeaver.Compression;
using SysWeaver.Data;
using SysWeaver.MicroService;
using SysWeaver.Net;
using SysWeaver.Translation;

namespace SysWeaver.Chat
{

    /// <summary>
    /// A service that handles the sync/coms between the chat client and server.
    /// Multiple chat providers may be registered.
    /// Services in the ServiceManager that implements the IChatProvider will be registered automatically.
    /// </summary>
    [IsMicroService]
    [OptionalDep<IChatProvider>]
    [OptionalDep<HttpServerBase>]
    [OptionalDep<IUserStorageService>]
    //[WebMenuEmbedded(null, "Debug/ChatTest", "Chat test", "chat/ChatTest.html", "Test the chat service: chat with the registered chat providers", "icons/chat.svg", 21, Roles.Dev)]
    [WebApiUrl("../chat")]
    [AiToolPrefix("")]
    public sealed class ChatService : IDisposable, IHttpServerModule, IHaveAiTools
    {
        /// <inheritdoc/>
        public override string ToString() => "Providers: " + String.Join(", ", Providers.Values.Select(x => x.Provider.Name));

        #region IHttpServerModule

        /// <inheritdoc/>
        public String[] OnlyForPrefixes { get; } = ["chat/file/"];

        /// <inheritdoc/>
        public Func<HttpServerRequest, ValueTask<IHttpRequestHandler>> AsyncHandler { get; init; }

        async ValueTask<IHttpRequestHandler> GetChatFile(String l, HttpServerRequest context)
        {
            var t = l.Split('/');
            var tl = t.Length;
            if (tl < 6)
                return null;
            if (!long.TryParse(t[4], out var msgId))
                return null;
            var providerName = t[2];
            var providerChatId = t[3];
            var name = t[5];
            if (!TryGetController(String.Join('.', providerName, providerChatId), out var c, out var pid))
                return null;
            var msg = await c.Provider.GetChatMessage(pid, msgId, context).ConfigureAwait(false);
            if (msg == null)
                return null;
            var to = msg.To;
            if (to != null)
                if (to != (context.Session?.Auth?.Guid))
                    return null;
            var h = msg.GetData(name) as IHttpRequestHandler;
            //  (a page of a message, ex: one an AI made, is a single file: its scripts are inline)
            if ((h != null) && IsDocumentUrl(l))
                context.AllowInlineScripts();
            return h;
        }

        /// <summary>
        /// Test if the url of a message file is of a document that can run scripts (html, xhtml, svg, xml): the url ends with the file name
        /// ("chat/file/&lt;provider&gt;/&lt;chat&gt;/&lt;message id&gt;/&lt;file id&gt;/&lt;file name&gt;")
        /// </summary>
        static bool IsDocumentUrl(String localUrl)
        {
            var name = localUrl.Substring(localUrl.LastIndexOf('/') + 1);
            var i = name.LastIndexOf('.');
            if (i < 0)
                return false;
            var ext = name.AsSpan(i + 1);
            return ext.Equals("html", StringComparison.OrdinalIgnoreCase) || ext.Equals("htm", StringComparison.OrdinalIgnoreCase)
                || ext.Equals("xhtml", StringComparison.OrdinalIgnoreCase) || ext.Equals("svg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals("xml", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Enumerate all enpoints
        /// </summary>
        /// <param name="root">If null all endpoints are returned (recursively)</param>
        /// <returns>End point information</returns>
        public IEnumerable<IHttpServerEndPoint> EnumEndPoints(String root = null) => HttpServerTools.NoEndPoints;

        #endregion//IHttpServerModule


        /// <summary>
        /// Create the chat service, all chat providers and link handlers in the service manager are registered (also those added later).
        /// </summary>
        /// <param name="manager">The service manager to find providers in</param>
        /// <param name="p">Parameters, null uses the defaults</param>
        public ChatService(ServiceManager manager, ChatServiceParams p = null)
        {
            p = p ?? new ChatServiceParams();
            InputLanguages = HttpServerBase.ValidateLanguageList(p.InputLanguages);
            AllowPublicStore = p.AllowPublicStore;
            AsyncHandler = c => GetChatFile(c.LocalUrl, c);
            Manager = manager;
            var server = manager.TryGet<HttpServerBase>();
            foreach (var x in manager.UniqueInstances)
            {
                AddChatProvider(x as IChatProvider);
                AddLinkHandler(x as IChatStoreLinkHandler);
                AddContentStore(x as IChatContentStore);
            }
            UserStore = manager.TryGet<IUserStorageService>();
            manager.OnServiceAdded += ServiceAdded;
            manager.OnServiceRemoved += ServiceRemoved;
            //  The AI tool that deletes stored items is a service of its own: AI chats and MCP only see it when it is registered
            if (p.AiCanDeleteStored && (UserStore != null))
            {
                DeleteTool = new ChatStorageDeleteTool(UserStore);
                manager.Register(DeleteTool, null, false);
            }
        }

        /// <summary>
        /// The AI tool that deletes stored files and links (null when <see cref="ChatServiceParams.AiCanDeleteStored"/> is false or there is no user storage)
        /// </summary>
        readonly ChatStorageDeleteTool DeleteTool;

        /// <summary>
        /// If true, the user can store files in chat in a way that anyone can look at them
        /// </summary>
        readonly bool AllowPublicStore;

        /// <summary>
        /// Add a handler for chat store links
        /// </summary>
        /// <param name="h">The handler (null is ignored)</param>
        /// <returns>True if added, false if null or already added</returns>
        public bool AddLinkHandler(IChatStoreLinkHandler h)
        {
            if (h == null)
                return false;
            return LinkHandlers.TryAdd(h, h);
        }

        /// <summary>
        /// Remove a handler for chat store links
        /// </summary>
        /// <param name="h">The handler (null is ignored)</param>
        /// <returns>True if removed, false if null or not added</returns>
        public bool RemoveLinkHandler(IChatStoreLinkHandler h)
        {
            if (h == null)
                return false;
            return LinkHandlers.TryRemove(h, out var _);
        }


        readonly ConcurrentDictionary<IChatStoreLinkHandler, IChatStoreLinkHandler> LinkHandlers = new ConcurrentDictionary<IChatStoreLinkHandler, IChatStoreLinkHandler>();

        /// <summary>
        /// Add a store of chat content (its files are copied when a link to them is stored)
        /// </summary>
        /// <param name="s">The store (null is ignored)</param>
        /// <returns>True if added, false if null or already added</returns>
        public bool AddContentStore(IChatContentStore s)
            => (s != null) && ContentStores.TryAdd(s, s);

        /// <summary>
        /// Remove a store of chat content
        /// </summary>
        /// <param name="s">The store (null is ignored)</param>
        /// <returns>True if removed, false if null or not added</returns>
        public bool RemoveContentStore(IChatContentStore s)
            => (s != null) && ContentStores.TryRemove(s, out var _);

        readonly ConcurrentDictionary<IChatContentStore, IChatContentStore> ContentStores = new ConcurrentDictionary<IChatContentStore, IChatContentStore>();

        /// <summary>
        /// True if a site root relative url is content of a store of chat content (see <see cref="IChatContentStore"/>)
        /// </summary>
        bool IsContentStoreUrl(String localUrl)
        {
            foreach (var x in ContentStores.Keys)
                foreach (var p in x.ChatContentPrefixes)
                    if (localUrl.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                        return true;
            return false;
        }



        readonly IUserStorageService UserStore;
        readonly ServiceManager Manager;

        /// <summary>
        /// Stop listening to services added to or removed from the service manager
        /// </summary>
        public void Dispose()
        {
            var m = Manager;
            m.OnServiceRemoved -= ServiceRemoved;
            m.OnServiceAdded -= ServiceAdded;
            if (DeleteTool != null)
                m.Unregister(DeleteTool);
        }

        void ServiceRemoved(object inst, ServiceInfo info)
        {
            RemoveLinkHandler(inst as IChatStoreLinkHandler);
            RemoveContentStore(inst as IChatContentStore);
            RemoveChatProvider(inst as IChatProvider);
            var s = inst as HttpServerBase;
            if (s == null)
                return;
            Server = null;

        }

        void ServiceAdded(object inst, ServiceInfo info)
        {
            AddChatProvider(inst as IChatProvider);
            AddLinkHandler(inst as IChatStoreLinkHandler);
            AddContentStore(inst as IChatContentStore);
            var s = inst as HttpServerBase;
            if (s == null)
                return;
            Server = s;
        }

        HttpServerBase Server;


        void PushMessage(PushMessage msg, HttpSession session, ChatScopes scope, String toUser = null)
        {
            var s = Server;
            if (s == null)
                return;
            if (!String.IsNullOrEmpty(toUser))
            {
                switch (scope)
                {
                    case ChatScopes.Global:
                        s.PushMessageUser(toUser, msg, false);
                        break;
                    case ChatScopes.Session:
                        if (session.Auth.Guid == toUser)
                            session.PushMessage(msg, false);
                        break;
                }
            }
            else
            {
                switch (scope)
                {
                    case ChatScopes.Global:
                        s.PushMessageAllSessions(msg, false);
                        break;
                    case ChatScopes.Session:
                        session.PushMessage(msg, false);
                        break;
                }

            }
        }

        #region Manually adding/removing providers

        /// <summary>
        /// Register a chat provider (providers in the service manager are registered automatically)
        /// </summary>
        /// <param name="chatProvider">The provider (null is ignored)</param>
        /// <returns>The controller the provider should use to push actions to clients, null if the provider was null</returns>
        /// <exception cref="Exception">The provider name is empty or the provider (name) is already registered</exception>
        public IChatController AddChatProvider(IChatProvider chatProvider)
        {
            if (chatProvider == null)
                return null;
            var name = chatProvider.Name.FastToLower();
            if (String.IsNullOrEmpty(name))
                throw new Exception("Invalid provider name!");
            var p = Providers;
            var c = new Controller(chatProvider, this);
            if (!p.TryAdd(name, c))
                throw new Exception("Can only add the chat provider once!");
            chatProvider.OnInit(c);
            return c;
        }

        /// <summary>
        /// Unregister a chat provider (its controller is reset by calling <see cref="IChatProvider.OnInit"/> with null)
        /// </summary>
        /// <param name="chatProvider">The provider (null is ignored)</param>
        /// <exception cref="Exception">The provider isn't registered</exception>
        public void RemoveChatProvider(IChatProvider chatProvider)
        {
            if (chatProvider == null)
                return;
            var name = chatProvider.Name.FastToLower();
            var p = Providers;
            if (!p.TryRemove(name, out var c))
                throw new Exception("Can't remove chat provider!");
            chatProvider.OnInit(null);
        }

        #endregion//Manually adding/removing providers

        sealed class Controller : IChatController
        {
            public readonly IChatProvider Provider;
            public readonly ChatService Service;

            public Controller(IChatProvider provider, ChatService service)
            {
                Provider = provider;
                Service = service;
            }

            String MessageName(String operation, String providerChatId) =>
                String.Join('.', "chat", operation, Provider.Name, providerChatId).FastToLower();

            public void ClearAllMessages(string providerChatId, HttpSession session, ChatScopes scope)
            {
                Service.PushMessage(new PushMessage(MessageName("Clear", providerChatId)), session, scope);
            }

            public void MenusChanged(string providerChatId, HttpSession session, ChatScopes scope)
            {
                Service.PushMessage(new PushMessage(MessageName("Menus", providerChatId)), session, scope);
            }

            public void Notify(string providerChatId, string type, HttpSession session, ChatScopes scope)
            {
                Service.PushMessage(new PushMessage(MessageName(type, providerChatId)), session, scope);
            }

            public void PostMessage(string providerChatId, ChatMessage message, HttpSession session, ChatScopes scope)
            {
                ChatDataViews.Fill(Service.Manager, message);
                message.Flags &= ~ChatMessageFlags.CanRemove;
                var to = message.GetTo();
                if (!String.IsNullOrEmpty(to))
                {
                    if (session.Auth?.Guid == to)
                        message.Flags |= ChatMessageFlags.CanRemove;
                }
                Service.PushMessage(new ChatPushMessage(MessageName("Post", providerChatId), message), session, scope, message.To);
            }

            public void RemoveMessage(string providerChatId, long messageId, HttpSession session, ChatScopes scope)
            {
                Service.PushMessage(new PushMessageIntValue(MessageName("Remove", providerChatId), messageId), session, scope);
            }

            public void ReplaceMessage(string providerChatId, ChatMessage message, HttpSession session, ChatScopes scope)
            {
                ChatDataViews.Fill(Service.Manager, message);
                message.Flags &= ~ChatMessageFlags.CanRemove;
                var to = message.GetTo();
                if (!String.IsNullOrEmpty(to))
                {
                    if (session.Auth?.Guid == to)
                        message.Flags |= ChatMessageFlags.CanRemove;
                }
                Service.PushMessage(new ChatPushMessage(MessageName("Replace", providerChatId), message), session, scope, message.To);
            }
        }


        readonly ConcurrentDictionary<String, Controller> Providers = new ConcurrentDictionary<string, Controller>(StringComparer.Ordinal);


        bool TryGetController(String chatId, out Controller controller, out String providerChatId)
        {
            var i = chatId.IndexOf('.');
            controller = null;
            providerChatId = null;
            if (i <= 0)
                return false;
            var pid = chatId.FastToLower(0, i);
            if (!Providers.TryGetValue(pid, out controller))
                return false;
            providerChatId = chatId.Substring(i + 1);
            return true;
        }

        /// <summary>
        /// Call to create a new chat session for the given chat provider and chat type.
        /// </summary>
        /// <param name="r">The parameters for the chat create request</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>A new chat id for the create chat session if succeeded, else null</returns>
        /// <exception cref="Exception"></exception>
        [WebApi]
        public async Task<String> CreateNewChat(ChatCreateRequest r, HttpServerRequest context)
        {
            var pname = r.Provider.FastToLower();
            if (!Providers.TryGetValue(pname, out var c))
                throw new Exception("Unknown chat provider " + r.Provider.ToQuoted());
            var p = c.Provider;
            var cid = await p.CreateNewChat(r.Type, context).ConfigureAwait(false);
            return String.Join('.', p.Name, cid);
        }

        /// <summary>
        /// Request that the specified chat session should be cleared (restarted)
        /// </summary>
        /// <param name="chatId">The unique id of the chat session, as returned by the CreateNewChat method (or any static chat "channels" available)</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>True when the chat was cleared (never false: failures throw)</returns>
        /// <exception cref="ArgumentException">Unknown chat id</exception>
        /// <exception cref="HttpResponseException">409 with the reason: the chat doesn't support being cleared</exception>
        [WebApi]
        public async Task<bool> ClearAllMessages(String chatId, HttpServerRequest context)
        {
            if (!TryGetController(chatId, out var c, out var pid))
                throw new ArgumentException("Unknown chat id!", nameof(chatId));
            if (!await c.Provider.Clear(pid, context).ConfigureAwait(false))
                throw HttpResponseException.Refused("Can't clear the chat " + chatId.ToQuoted() + ": it doesn't support being cleared");
            return true;
        }

        /// <summary>
        /// Stop the running response of the specified chat session, if any (ex: the answer of an AI).
        /// Only for a chat that joins with <see cref="ChatJoinResponse.CanStop"/> set.
        /// </summary>
        /// <param name="chatId">The unique id of the chat session, as returned by the CreateNewChat method (or any static chat "channels" available)</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>True if a running response was stopped, false if none was running</returns>
        /// <exception cref="ArgumentException">Unknown chat id</exception>
        /// <exception cref="HttpResponseException">409 with the reason: the chat doesn't support stopping a response</exception>
        [WebApi]
        public Task<bool> StopResponse(String chatId, HttpServerRequest context)
        {
            if (!TryGetController(chatId, out var c, out var pid))
                throw new ArgumentException("Unknown chat id!", nameof(chatId));
            return c.Provider.Stop(pid, context);
        }

        /// <summary>
        /// Remove a single message from a chat.
        /// </summary>
        /// <param name="msgRequest">The parameters for the post message request</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>True when the message was removed (never false: failures throw)</returns>
        /// <exception cref="ArgumentException">Unknown chat id</exception>
        /// <exception cref="HttpResponseException">409 with the reason: the message could not be removed</exception>
        [WebApi]
        public async Task<bool> RemoveMessage(ChatMessageIdRequest msgRequest, HttpServerRequest context)
        {
            if (!TryGetController(msgRequest.ChatId, out var c, out var pid))
                throw new ArgumentException("Unknown chat id!", nameof(msgRequest.ChatId));
            if (!await c.Provider.RemoveMessage(pid, msgRequest.MessageId, context).ConfigureAwait(false))
                throw HttpResponseException.Refused("Can't remove message #" + msgRequest.MessageId + " from the chat " + msgRequest.ChatId.ToQuoted() + ": the chat refused to remove it");
            return true;
        }



        /// <summary>
        /// Get the current message id for the specified chat session.
        /// </summary>
        /// <param name="chatId">The unique id of the chat session, as returned by the CreateNewChat method (or any static chat "channels" available)</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>The last message id in the chat session, or 0 if no messages are available</returns>
        /// <exception cref="ArgumentException"></exception>
        [WebApi]
        public Task<long> GetCurrentId(String chatId, HttpServerRequest context)
        {
            if (!TryGetController(chatId, out var c, out var pid))
                throw new ArgumentException("Unknown chat id!", nameof(chatId));
            return c.Provider.GetCurrentId(pid, context);
        }

        /// <summary>
        /// Get messages from the specified chat session.
        /// </summary>
        /// <param name="joinRequest">The parameters for the poll messages request</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>Array of messages, can be null or empty</returns>
        /// <exception cref="ArgumentException"></exception>
        [WebApi]
        public async Task<ChatJoinResponse> Join(ChatJoinRequest joinRequest, HttpServerRequest context)
        {
            if (!TryGetController(joinRequest.ChatId, out var c, out var pid))
                throw new ArgumentException("Unknown chat id!", nameof(joinRequest.ChatId));
            var from = joinRequest.FromId;
            var max = joinRequest.MaxCount;
            if (max < -200)
                max = -200;
            if (max == 0)
                max = 10;
            if (max > 200)
                max = 200;
            var res = await c.Provider.Join(pid, context, from, max).ConfigureAwait(false);
            FillDataViews(res?.Messages);
            var userGuid = context.Session.Auth?.Guid;
            var userStore = userGuid == null ? null : UserStore?.GetUserPath(userGuid);
            res.UserGuid = userGuid.ToHex();
            res.CanStore &= (UserStore != null);
            res.CanStore &= (userStore != null);
            res.CanTranslate &= (context.Translator != null);
            res.AllowPublicStore = AllowPublicStore;
            res.UserStore = userStore;
            JoinResponses[joinRequest.ChatId] = res;
            return res;
        }

        readonly ConcurrentDictionary<String, ChatJoinResponse> JoinResponses = new ConcurrentDictionary<string, ChatJoinResponse>(StringComparer.Ordinal);

        /// <summary>
        /// Fill the data views of messages (how their attachments are shown, see <see cref="ChatDataViews"/>).
        /// </summary>
        /// <param name="messages">The messages (may be null).</param>
        void FillDataViews(ChatMessage[] messages)
        {
            if (messages == null)
                return;
            var m = Manager;
            foreach (var x in messages)
                ChatDataViews.Fill(m, x);
        }



        /// <summary>
        /// Get messages from the specified chat session.
        /// </summary>
        /// <param name="msgRequest">The parameters for the poll messages request</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>Array of messages, can be null or empty</returns>
        /// <exception cref="ArgumentException"></exception>
        [WebApi]
        public async Task<ChatMessage[]> GetMessages(ChatJoinRequest msgRequest, HttpServerRequest context)
        {
            if (!TryGetController(msgRequest.ChatId, out var c, out var pid))
                throw new ArgumentException("Unknown chat id!", nameof(msgRequest.ChatId));
            var from = msgRequest.FromId;
            var max = msgRequest.MaxCount;
            if (max < -200)
                max = -200;
            if (max == 0)
                max = 10;
            if (max > 200)
                max = 200;
            var m = await c.Provider.GetMessages(pid, context, from, max).ConfigureAwait(false);
            if (m != null)
            {
                var l = m.Length;
                int o = 0;
                var u = context.Session?.Auth?.Guid;
                for (int i = 0; i < l; ++i)
                {
                    var mm = m[i];
                    var to = mm.To;
                    if (to != null)
                        if (u != to)
                            continue;
                    m[o] = mm;
                    ++o;
                }
                if (o != l)
                    Array.Resize(ref m, o);
            }
            FillDataViews(m);
            return m;
        }

        /// <summary>
        /// Translate a message to the users selected language
        /// </summary>
        /// <param name="translateRequest"></param>
        /// <param name="context"></param>
        /// <returns>The translated message</returns>
        /// <exception cref="ArgumentException"></exception>
        [WebApi]
        public async Task<String> Translate(ChatTranslateRequest translateRequest, HttpServerRequest context)
        {
            if (!JoinResponses.TryGetValue(translateRequest.ChatId, out var r))
                throw new ArgumentException("Unknown message id!", nameof(translateRequest.MessageId));
            if (!r.CanTranslate)
                throw new Exception("Not allowed to translate message in this chat");
            if (!TryGetController(translateRequest.ChatId, out var c, out var pid))
                throw new ArgumentException("Unknown chat id!", nameof(translateRequest.ChatId));
            var mid = translateRequest.MessageId;
            var m = await c.Provider.GetChatMessage(pid, mid, context).ConfigureAwait(false);
            //  A message to another user (an AI command result, a debug reply) is treated as unknown: the providers only check the room
            if ((m == null) || !m.IsFor(context.Session?.Auth?.Guid))
                throw new ArgumentException("Unknown message id!", nameof(translateRequest.MessageId));
            var to = context.Language;
            try
            {
                //  (the chat is part of the key: message ids are per chat, the same id in another chat is another message)
                return await TranslationCache.GetOrUpdateValueAsync(String.Join('\n', translateRequest.ChatId, mid, to), async key =>
                {
                    var translated = await context.Translator.TranslateOne(new TranslateRequest
                    {
                        From = m.Lang,
                        To = to,
                        Text = m.Text,
                        Context = TranslationContexts[(int)m.Format],
                        Effort = TranslationEffort.Low,
                        Retention = TranslationCacheRetention.Short,
                    }).ConfigureAwait(false);
                    //  No translation is a failure, not a result: thrown so that it isn't cached (the cache never stores an exception) and the next try asks again
                    if (translated == null)
                        throw new HttpResponseException(502, "The translator returned no translation");
                    return translated;
                });
            }
            catch (Exception ex) when (TranslatorUnavailable(ex, out var status))
            {
                //  The translator (ex: a remote translation service) failed: its status (ex: a 401 for wrong service credentials) must not reach the
                //  browser as is (a 401 reads as "you are not signed in"), the cause is logged for the admins instead
                Manager?.AddMessage(MessageLevels.Warning, $"Chat: translating message {mid} to \"{to}\" failed, the translator is unavailable", ex);
                throw new HttpResponseException(status, status == 503
                    ? "The translation service is busy or can't be reached right now, try again in a while"
                    : "The translation service isn't working right now, try again later");
            }
        }

        /// <summary>
        /// Test if an exception of the translator means that the translator itself is unavailable (not a mistake of the request, not a client that went away).
        /// </summary>
        /// <param name="ex">The exception</param>
        /// <param name="status">The status to answer: 503 if the translator is busy (429 / 503), unreachable or timed out, else 502 (it failed or refused,
        /// ex: rejected the credentials of this server)</param>
        /// <returns>True if the translator is unavailable</returns>
        static bool TranslatorUnavailable(Exception ex, out int status)
        {
            status = 502;
            if (HttpServerBase.IsClientGone(ex))
                return false;
            switch (ex)
            {
                case HttpResponseException re:
                    if ((re.ResponseCode == 429) || (re.ResponseCode == 503))
                        status = 503;
                    return true;
                case System.Net.Http.HttpRequestException:
                case TimeoutException:
                case OperationCanceledException when ex.InnerException is TimeoutException:
                    status = 503;
                    return true;
            }
            return false;
        }

        const String TranslationSourceDisclaimer = "The source language is a guestimate, only use as a tie breaker.";

        static readonly String[] TranslationContexts =
        [
            TranslationSourceDisclaimer,
            TranslationSourceDisclaimer + "\n" + TypeTranslator.MdContext,
            TranslationSourceDisclaimer + "\n" + TypeTranslator.HtmlContext,
        ];

        readonly FastMemCache<String, String> TranslationCache = new FastMemCache<string, string>(TimeSpan.FromMinutes(5), StringComparer.Ordinal);



        /// <summary>
        /// Post a message to the specified chat session
        /// </summary>
        /// <param name="msgRequest">The parameters for the post message request</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>True when the message was posted (never false: failures throw)</returns>
        /// <exception cref="ArgumentException">Unknown chat id</exception>
        /// <exception cref="HttpResponseException">400: the message format is not allowed; 409 with the reason: the chat refused the message</exception>
        [WebApi]
        public async Task<bool> UserMessage(ChatMessageRequest msgRequest, HttpServerRequest context)
        {
            if (!TryGetController(msgRequest.ChatId, out var c, out var pid))
                throw new ArgumentException("Unknown chat id!", nameof(msgRequest.ChatId));
            var body = msgRequest.Body;
            if (body == null)
                throw new ArgumentNullException("No message body supplied!", nameof(msgRequest.Body));
            //  Only the server application may send HTML (ex: using IChatController.PostMessage), a client may only send text or markdown.
            //  Refused with 400 (a client error, not a server error); unknown format values are refused too (a viewer could treat them as html).
            if (body.Format == ChatMessageFormats.HTML)
                throw new HttpResponseException(400, "Users may not send HTML messages");
            if ((body.Format != ChatMessageFormats.Text) && (body.Format != ChatMessageFormats.MarkDown))
                throw new HttpResponseException(400, "Unknown message format");
            if (!await c.Provider.UserMessage(pid, context, body).ConfigureAwait(false))
                throw HttpResponseException.Refused("Can't post the message to the chat " + msgRequest.ChatId.ToQuoted() + ": the chat refused it");
            return true;
        }


        /// <summary>
        /// Set a chat value
        /// </summary>
        /// <param name="request">The parameters for the request</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>True when the value was set (never false: failures throw)</returns>
        /// <exception cref="ArgumentException">Unknown chat id</exception>
        /// <exception cref="HttpResponseException">409 with the reason: the chat refused to set the value</exception>
        [WebApi]
        public async Task<bool> SetValue(ChatValueRequest request, HttpServerRequest context)
        {
            if (!TryGetController(request.ChatId, out var c, out var pid))
                throw new ArgumentException("Unknown chat id!", nameof(request.ChatId));
            var key = request.Key?.Trim();
            if (String.IsNullOrEmpty(key))
                throw new ArgumentNullException("No key supplied!", nameof(request.Key));
            if (!await c.Provider.SetValue(pid, context, request.Id, key, request.Value).ConfigureAwait(false))
                throw HttpResponseException.Refused("Can't set the value " + key.ToQuoted() + " in the chat " + request.ChatId.ToQuoted() + ": the chat refused it");
            return true;
        }


        /// <summary>
        /// Get the current chat menus of the user (what Join answers as Menus), ex: after the push message "chat.menus" told that they changed
        /// </summary>
        /// <param name="chatId">The unique id of the chat session, as returned by the CreateNewChat method (or any static chat "channels" available)</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>The menu items, null for none</returns>
        /// <exception cref="ArgumentException">Unknown chat id</exception>
        [WebApi]
        public Task<ChatMenuItem[]> GetMenus(String chatId, HttpServerRequest context)
        {
            if (!TryGetController(chatId, out var c, out var pid))
                throw new ArgumentException("Unknown chat id!", nameof(chatId));
            return c.Provider.GetMenus(pid, context);
        }


        /// <summary>
        /// Persist a file to the user's storage an return a link that can be shared.
        /// </summary>
        /// <param name="request">What and how to store</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>URL to the stored file, this linked can be shared</returns>
        [WebApi]
        [WebApiAuth]
        [AiTool("🛢️💾")]
        public async Task<String> StoreFile(ChatStore request, HttpServerRequest context)
        {

            var l = Uri.UnescapeDataString(request.Url);
            l = context.MakeRequestAbsolute(l);
            //  InternalRead doesn't run a handler that the session may not use (null is returned)
            var data = await context.Server.InternalRead(l, context.Session).ConfigureAwait(false);
            if (data == null)
                throw HttpResponseException.Refused("The url can't be read: it doesn't exist or you are not allowed to read it");
            if ((data.Item3 != null) && !context.Session.IsValid(data.Item3.Auth))
                throw new UserNotAllowedException();
            if (!AllowPublicStore)
                if (request.Scope == UserStorageScopes.Public)
                    throw new UserNotAllowedException();
            var filename = l.Substring(l.LastIndexOf('/') + 1);
            var mem = data.Item1;
            String url = null;
            switch (request.Scope)
            {
                case UserStorageScopes.Private:
                    url = await UserStore.StorePrivateFile(context, filename, mem).ConfigureAwait(false);
                    break;
                case UserStorageScopes.Protected:
                    url = await UserStore.StorePublicFile(context, filename, mem, "").ConfigureAwait(false);
                    break;
                case UserStorageScopes.Public:
                    url = await UserStore.StorePublicFile(context, filename, mem).ConfigureAwait(false);
                    break;
            }
            //  The storage url is relative to the root (prefix), independent of the folder of the request
            return context.Prefix + url;
        }


        /// <summary>
        /// Get all stored files
        /// </summary>
        /// <param name="r">Optional filters</param>
        /// <param name="context"></param>
        /// <returns></returns>
        /// <exception cref="NoUserLoggedInException"></exception>
        [WebApi]
        [WebApiAuth]
        [AiTool("🛢️📥")]
        public async Task<TypedTableData<StoredFileInfo>> GetStoredFiles(TableDataRequest r, HttpServerRequest context)
        {
            var us = UserStore;
            if (us == null)
                return null;
            var data = await us.GetAllStoredFiles(context).ConfigureAwait(false);
            foreach (var x in data)
                x.Url = "../" + x.Url;
            return ChatTools.TrimDataTable(TableDataTools.GetTyped(r, data , "Stored files"));
        }

        /// <summary>
        /// Get the local url (relative to the server prefix) of an absolute url on this server.
        /// The url may omit the port of the prefix (ex: "https://host/a" for the prefix "https://host:8443/").
        /// </summary>
        /// <param name="prefix">The server prefix (ex: "https://host:8443/")</param>
        /// <param name="url">An absolute url</param>
        /// <returns>The url relative to the prefix</returns>
        /// <exception cref="Exception">The url isn't on this server</exception>
        static String GetLocalUrl(String prefix, String url)
        {
            if (url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return url.Substring(prefix.Length);
            var i = prefix.IndexOf(':', prefix.IndexOf(':') + 1);
            if (i >= 0)
            {
                //  The prefix without the port
                var e = prefix.IndexOf('/', i);
                var rest = e < 0 ? ReadOnlySpan<char>.Empty : prefix.AsSpan(e);
                var us = url.AsSpan();
                if ((us.Length >= (i + rest.Length)) && us.StartsWith(prefix.AsSpan(0, i), StringComparison.OrdinalIgnoreCase) && us.Slice(i).StartsWith(rest, StringComparison.OrdinalIgnoreCase))
                    return url.Substring(i + rest.Length);
            }
            throw new Exception("The url \"" + url + "\" is not on this service");
        }

        /// <summary>
        /// Create a persistent link to some URL, save it and any files required to the user's storage.
        /// When a user want to store something, this is what you want unless the user explicitly instructs you to save it as a file.
        /// Store before you display: then display the link this answers (it is permanent), not the url you stored (a temporary url of the chat).
        /// </summary>
        /// <param name="request">What and how to store</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>A public URL that can be shared</returns>
        [WebApi]
        [WebApiAuth]
        [AiTool("🔗💾")]
        public async Task<String> StoreLink(ChatStore request, HttpServerRequest context)
        {
            const String localPrefix = "../";
            var us = UserStore;
            if (us == null)
                return null;
            var l = GetLocalUrl(context.Prefix, context.MakeRequestAbsolute(Uri.UnescapeDataString(request.Url)));
            foreach (var x in LinkHandlers)
            {
                var r = await x.Key.HandleLink(us, l, request.Scope, context).ConfigureAwait(false);
                if (r != null)
                    return localPrefix + r;
            }
            l = context.Prefix + l;
            //  InternalRead doesn't run a handler that the session may not use (null is returned)
            var data = await context.Server.InternalRead(l, context.Session).ConfigureAwait(false);
            if (data == null)
                throw HttpResponseException.Refused("The url can't be read: it doesn't exist or you are not allowed to read it");
            if ((data.Item3 != null) && !context.Session.IsValid(data.Item3.Auth))
                throw new UserNotAllowedException();
            if (!AllowPublicStore)
                if (request.Scope == UserStorageScopes.Public)
                    throw new UserNotAllowedException();
            List<String> files = new List<string>();
            Func<String, ReadOnlyMemory<Byte>, Task<String>> saveFile = null;
            Func<String, Task<String>> saveLink = null;
            var requestScope = request.Scope;
            switch (requestScope)
            {
                case UserStorageScopes.Private:
                    saveFile = (nn, mm) => us.StorePrivateFile(context, nn, mm, false);
                    saveLink = (nn) => us.StorePrivateLink(context, nn, files.ToArray());
                    break;
                case UserStorageScopes.Protected:
                    saveFile = (nn, mm) => us.StorePublicFile(context, nn, mm, "", false);
                    saveLink = (nn) => us.StorePublicLink(context, nn, "", files.ToArray());
                    break;
                case UserStorageScopes.Public:
                    saveFile = (nn, mm) => us.StorePublicFile(context, nn, mm, null, false);
                    saveLink = (nn) => us.StorePublicLink(context, nn, null, files.ToArray());
                    break;
            }

            var url = data.Item4.LocalUrl;
            var filename = url.Substring(url.LastIndexOf('/') + 1);
            var mem = data.Item1;
            const String chatPrefix = "chat/file/";
            //  Chat content (gone with the chat): the link needs a copy of the file
            bool needFile = url.StartsWith(chatPrefix) || IsContentStoreUrl(url);
            var storagePrefix = await us.GetBaseUrlPrefix().ConfigureAwait(false);
            if (!needFile)
            {
                if (url.StartsWith(storagePrefix))
                {
                    var linkScope = await us.GetScope(context, url).ConfigureAwait(false);
                    if (linkScope != null)
                        needFile = (linkScope ?? UserStorageScopes.Public) < requestScope;
                }
            }
            IUnmanagedReadOnlyMemory<Byte> sharedMem = null;
            if (data.Item4.GetResMime().FastStartsWith("text/html"))
            {
                var chatLinkPrefix = localPrefix + chatPrefix;
                var localStoragePrefix = localPrefix + storagePrefix;
                //  The page's url of a copied file: relative to the folder of the stored page (all stored files are at the same depth)
                static String FromStored(String stored) => String.Concat(String.Concat(Enumerable.Repeat(localPrefix, stored.Count(c => c == '/'))), stored);
                //  The site root relative url of an url of the page: "../x" is site root relative (as the urls the chat and the AI use), another
                //  relative url is relative to the page, null for an url of another site, a site absolute url or a fragment
                String PageLocal(String val)
                {
                    if (val.StartsWith(localPrefix, StringComparison.Ordinal) && IsContentStoreUrl(val.Substring(localPrefix.Length)))
                        return val.Substring(localPrefix.Length);
                    if ((val.Length == 0) || (val[0] == '/') || (val[0] == '#') || (val[0] == '?') || val.Contains(':'))
                        return null;
                    if (!Uri.TryCreate(new Uri("http://local/" + url), val, out var u))
                        return null;
                    return u.PathAndQuery.Substring(1);
                }
                async Task<bool> Change(HtmlNode node, String name)
                {
                    var val = node.GetAttributeValue(name, (String)null);
                    if (val == null)
                        return false;
                    //  Stored files (create copy in scope needs changing)
                    if (val.StartsWith(localStoragePrefix))
                    {
                        var localFile = val.Substring(localPrefix.Length);
                        var linkScope = await us.GetScope(context, localFile).ConfigureAwait(false);
                        if (linkScope != null)
                        {
                            if ((linkScope ?? UserStorageScopes.Public) < requestScope)
                            {
                                using var data = await us.ReadFile(context, localFile, false).ConfigureAwait(false);
                                if (data != null)
                                {
                                    var filename = localFile.Substring(localFile.LastIndexOf('/') + 1);
                                    var newName = await saveFile(filename, data.Memory).ConfigureAwait(false);
                                    files.Add(newName);
                                    node.SetAttributeValue(name, FromStored(newName));
                                    return true;
                                }
                            }
                            //  The same file, by an url that works from the folder of the stored page
                            node.SetAttributeValue(name, FromStored(localFile));
                            return true;
                        }
                    }
                    //  Chat files (in memory)
                    if (val.StartsWith(chatLinkPrefix))
                    {
                        var localFile = val.Substring(localPrefix.Length);
                        var d = await GetChatFile(localFile, context).ConfigureAwait(false);
                        if (d != null)
                        {
                            if (context.Session.IsValid(d.Auth))
                            {
                                var data = (d as StaticMemoryHttpRequestHandler)?.Data;
                                if (data != null)
                                {
                                    var filename = localFile.Substring(localFile.LastIndexOf('/') + 1);
                                    var newName = await saveFile(filename, data ?? throw new Exception("!")).ConfigureAwait(false);
                                    files.Add(newName);
                                    node.SetAttributeValue(name, FromStored(newName));
                                    return true;
                                }
                            }
                            return false;
                        }
                    }
                    //  Files of a store of chat content (ex: the files the AI made, also the ones next to the page)
                    var local = PageLocal(val);
                    if ((local != null) && IsContentStoreUrl(local))
                    {
                        //  InternalRead doesn't run a handler that the session may not use (null is returned)
                        var d = await context.Server.InternalRead(context.Prefix + local, context.Session).ConfigureAwait(false);
                        if ((d == null) || ((d.Item3 != null) && !context.Session.IsValid(d.Item3.Auth)))
                            return false;
                        var path = d.Item4.LocalUrl;
                        var newName = await saveFile(path.Substring(path.LastIndexOf('/') + 1), d.Item1).ConfigureAwait(false);
                        files.Add(newName);
                        node.SetAttributeValue(name, FromStored(newName));
                        return true;
                    }
                    return false;
                }
                var html = new HtmlDocument();
                using (var ms = mem.AsStream())
                    html.Load(ms);
                Dictionary<String, String> replacements = new Dictionary<string, string>(StringComparer.Ordinal);
                Stack<HtmlNode> nodes = new();
                nodes.Push(html.DocumentNode);
                bool changed = false;
                while (nodes.TryPop(out var node))
                {
                    foreach (var x in node.ChildNodes)
                        nodes.Push(x);
                    changed |= await Change(node, "href").ConfigureAwait(false);
                    changed |= await Change(node, "src").ConfigureAwait(false);
                }
                using (var ms = new ArrayPoolStream())
                {
                    html.Save(ms);
                    sharedMem = ms.GetMemory();
                    mem = sharedMem.Memory;
                }
            }
            using (sharedMem)
            {
                if (needFile)
                {
                    url = await saveFile(filename, mem).ConfigureAwait(false);
                    files.Add(url);
                }
                url = await saveLink(url).ConfigureAwait(false);
                //return localPrefix + url;
                //  The storage url is relative to the root (prefix), independent of the folder of the request
                return context.Prefix + url;
            }
        }


        /// <summary>
        /// Get all stored links
        /// </summary>
        /// <param name="r">Optional filters</param>
        /// <param name="context"></param>
        /// <returns></returns>
        /// <exception cref="NoUserLoggedInException"></exception>
        [WebApi]
        [WebApiAuth]
        [AiTool("🔗📥")]
        public async Task<TypedTableData<StoredLinkInfo>> GetStoredLinks(TableDataRequest r, HttpServerRequest context)
        {
            var us = UserStore;
            if (us == null)
                return null;
            var data = await us.GetAllStoredLinks(context).ConfigureAwait(false);
            foreach (var x in data)
                x.Url = "../" + x.Url;
            return ChatTools.TrimDataTable(TableDataTools.GetTyped(r, data, "Stored links"));
        }

        /// <summary>
        /// Get a list of the supported input languages, with localized meta information.
        /// </summary>
        /// <returns>The list of supported languages.
        /// null = No language support</returns>
        [WebApi]
        [WebApiClientCache(1)]
        [WebApiRequestCacheStatic]
        public ValueTask<LanguageInfo[]> GetInputLanguages(HttpServerRequest context)
        {
            var langs = InputLanguages;
            var server = context.Server;
            if (langs == null)
                return server.GetLocalizedLanguages(context);
            return LocalizedLanguagesCache.GetOrUpdateAsync(context.Session.Language, async cl =>
            {
                var l = langs.Length;
                var d = new LanguageInfo[l];
                if (l <= 0)
                    return d;
                cl = context.Session.Language;
                return await langs.ConvertAsyncValue(l => server.GetLocalizedLanguage(l, cl)).ConfigureAwait(false);
            });
        }

        readonly FastMemCache<String, LanguageInfo[]> LocalizedLanguagesCache = new FastMemCache<string, LanguageInfo[]>(TimeSpan.FromDays(1));

        readonly String[] InputLanguages;

    }


    /// <summary>
    /// Details on what to store
    /// </summary>
    public sealed class ChatStore
    {
        /// <summary>
        /// The local URL to store
        /// </summary>
        public String Url;
        /// <summary>
        /// The access scope of the stored data.
        /// Always assume that the user wants a public scope, unless they state that it's private or if they wan't to share it with other users (use protected).
        /// </summary>
        [AiOptional]
        public UserStorageScopes Scope = UserStorageScopes.Public;
    }

}
