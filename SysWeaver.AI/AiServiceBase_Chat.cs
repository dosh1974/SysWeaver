using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Chat;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    public abstract partial class AiServiceBase
    {
        /// <summary>
        /// The most characters a user can write in one chat message (the chat's text box takes no more): text made to be pasted into a chat
        /// fits in this
        /// </summary>
        public const int MaxChatTextLength = 8192;

        #region Tools

        readonly ConcurrentDictionary<String, AiTool> ApiTools = new ConcurrentDictionary<string, AiTool>(StringComparer.OrdinalIgnoreCase);

        /// <inheritdoc />
        public AiTool GetTool(String apiName, String fn = null)
        {
            if (Api == null)
                return null;
            IApiHttpServerEndPoint a = Api.TryGet(apiName);
            if (a == null)
                throw new ArgumentException("Unknown api name " + apiName.ToQuoted(), nameof(apiName));
            fn = fn ?? GetToolName(a.MethodInfo);
            return GetTool(fn, a);
        }

        /// <summary>
        /// The name of a method's tool (as seen by the AI)
        /// </summary>
        protected static String GetToolName(MethodInfo method)
            => AiTool.GetToolName(method);

        /// <inheritdoc />
        public AiTool GetTool(Object instance, MethodInfo method, String fn = null, PerfMonitor perfMonitor = null, String defaultAuth = ApiHttpEntry.DefaultAuth, String defaultCachedCompression = ApiHttpEntry.DefaultCachedCompression, String defaultCompression = ApiHttpEntry.DefaultCompression, String locationPrefix = ApiHttpEntry.DefaultLocationPrefix)
        {
            if (Api != null)
            {
                if (Api.TryGetApi(method, out var apiUrl))
                    return GetTool(apiUrl, fn);
            }

            fn = String.IsNullOrEmpty(fn) ? GetToolName(method) : fn;
            if (ApiTools.TryGetValue(fn, out var tool))
                return tool;
            var endPoint = ApiHttpEntry.Create(IoParams, instance, method, fn, perfMonitor, defaultAuth, defaultCachedCompression, defaultCompression, locationPrefix);
            return GetTool(fn, endPoint, false);
        }


        AiTool GetTool(String fn, IApiHttpServerEndPoint a, bool exposeApi = true)
        {
            var cache = ApiTools;
            if (cache.TryGetValue(fn, out var tool))
                return tool;
//            if (a.Serializer.Extension != "json")
//                throw new ArgumentException("Only json api's are currently supported" + fn.ToQuoted(), nameof(fn));
            tool = AiTool.FromEndPoint(fn, a, exposeApi);
            if (!cache.TryAdd(fn, tool))
                tool = cache[fn];
            return tool;
        }


        /// <inheritdoc />
        public AiTool GetRegisteredTool(String fn)
            => 
            ApiTools.TryGetValue(fn, out var tool) ? tool : null;



        /// <summary>
        /// Validate an API.
        /// Use this to validate a REST API call in some code that you make.
        /// This will actually perform the supplied request and inform of any errors as well as letting you inspect the response structure.
        /// </summary>
        /// <param name="data">The REST API parameters</param>
        /// <param name="context"></param>
        /// <returns>The REST API return value as a Json string</returns>
        [AiTool("✅⛔")]
        async Task<String> ValidateRestApiCall(AiRestCall data, HttpServerRequest context)
        {
            var a = Api;
            if (a == null)
                throw new Exception("API calls is not supported!");

            var url = data.ApiUrl;
            var p = context.Prefix;
            if (!url.FastStartsWith(p))
                throw new Exception("API urls must be absolute, thus start with " + p.ToQuoted());
            url = url.Substring(p.Length);
            var api = a.TryGet(url);
            if (api == null)
                throw new Exception("Couldn't find the API " + url.ToQuoted());
            //  An audited api (sign in, account changes, administration ...) is never run by a model: text the model read (a web page, a file,
            //  another user's message) could make it act in the user's name (prompt injection). The user calls it from its page.
            if (api.AuditGroup != null)
                throw new Exception("The API " + url.ToQuoted() + " changes an account or other sensitive data (it is audited): a model may not call it, use the page it belongs to");
            var inp = data.PostJsonData;
            api.GetDesc(out var arg, out var ret, out var _, out var _, out var _, out var _);
            //  A table data reference lives a few minutes, in the conversation only: code and pages call an api that answers the data
            if (UsesDataReference(arg, ret))
                throw new Exception("The API " + url.ToQuoted() + " uses a table data reference, which is only valid for a few minutes in this conversation: code and pages can't use it. Call an API that answers the data itself (rows); if you don't know one, say so in your answer");
            ReadOnlyMemory<Byte> indata = ReadOnlyMemory<Byte>.Empty;
            if (arg == null)
            {
                if (!String.IsNullOrEmpty(inp))
                    throw new Exception("API " + url.ToQuoted() + " do not take an input. Use GET or post no data");
            }else
            {
                if (String.IsNullOrEmpty(inp))
                    throw new Exception("API " + url.ToQuoted() + " expect Json POST data using the schema: " + JsonSchema.Get(arg, true));
                indata = Encoding.UTF8.GetBytes(inp);
            }
            if (!context.Session.IsValid(api.Auth))
                throw new UserNotAllowedException();
            try
            {
                var outData = await api.InvokeAsync(context, indata).ConfigureAwait(false);
                if (outData.IsEmpty)
                    return null;
                return Encoding.UTF8.GetString(outData.Span);
            }
            catch (Exception ex)
            {
                throw new Exception("API " + url.ToQuoted() + " threw error: " + ex.Message.ToQuoted() + ", expected Json POST data using the schema: " + JsonSchema.Get(arg, true), ex);
            }
        }

        /// <summary>
        /// True if an api answers a data reference (ex: a table data reference) or takes one (ex: GetTableData)
        /// </summary>
        /// <param name="arg">The input type, null for none</param>
        /// <param name="ret">The result type, null for none</param>
        internal static bool UsesDataReference(Type arg, Type ret)
        {
            if ((ret != null) && ret.IsGenericType && ((ret.GetGenericTypeDefinition() == typeof(Task<>)) || (ret.GetGenericTypeDefinition() == typeof(ValueTask<>))))
                ret = ret.GetGenericArguments()[0];
            if ((ret != null) && typeof(SysWeaver.Data.DataReference).IsAssignableFrom(ret))
                return true;
            const BindingFlags f = BindingFlags.Public | BindingFlags.Instance;
            return (arg != null) && ((arg.GetField("TableDataRef", f) != null) || (arg.GetProperty("TableDataRef", f) != null));
        }

        static readonly MethodInfo Method_ValidateRestApiCall = typeof(AiServiceBase).GetMethod(nameof(ValidateRestApiCall), BindingFlags.NonPublic | BindingFlags.Instance);

        #endregion//Tools

        #region IChatProvider

        readonly String SessionChatPrefix;

        /// <summary>
        /// Add a shared chat session to this service
        /// </summary>
        /// <param name="chat">The session (may only be added once)</param>
        /// <param name="name">The chat id</param>
        /// <returns>False if a chat with the same name already exists</returns>
        /// <exception cref="Exception">If the session was already added</exception>
        public bool AddChat(IAiChatSession chat, String name)
        {
            lock (chat)
            {
                if (chat.ChatId != null)
                    throw new Exception("A chat session may only be added once to an OpenAi instance!");
                chat.ChatId = name;
                if (ChatSessions.TryAdd(name, chat))
                    return true;
                chat.ChatId = null;
            }
            return false;
        }

        /// <summary>
        /// Remove a shared chat session, the agents that it created are closed
        /// </summary>
        /// <param name="name">The chat id</param>
        /// <returns>True if the chat was removed</returns>
        public bool RemoveChat(String name)
        {
            if (!ChatSessions.TryRemove(name, out var chat))
                return false;
            lock (chat)
            {
                chat.ChatId = null;
            }
            chat.CloseAgents();
            return true;
        }

        /// <summary>
        /// Add a chat session that is stored in the http session of the user, the chat is disposed when the http session closes
        /// </summary>
        /// <param name="chat">The session (may only be added once)</param>
        /// <param name="name">The chat id</param>
        /// <param name="request">The request (holding the http session)</param>
        /// <returns>False if a chat with the same name already exists in the http session</returns>
        /// <exception cref="Exception">If the session was already added</exception>
        public bool AddChatSession(IAiChatSession chat, String name, HttpServerRequest request)
            => AddChatSession(chat, name, request, true);

        /// <summary>
        /// Add a chat session that is stored in the http session of the user
        /// </summary>
        /// <param name="chat">The session (may only be added once)</param>
        /// <param name="name">The chat id</param>
        /// <param name="request">The request (holding the http session)</param>
        /// <param name="disposeOnClose">True to dispose the chat when the http session closes</param>
        /// <returns>False if a chat with the same name already exists in the http session</returns>
        /// <exception cref="Exception">If the session was already added</exception>
        internal bool AddChatSession(IAiChatSession chat, String name, HttpServerRequest request, bool disposeOnClose)
        {
            lock (chat)
            {
                if (chat.ChatId != null)
                    throw new Exception("A chat session may only be added once to an OpenAi instance!");
                chat.ChatId = name;
                var hs = request.Session;
                if (hs.TryAdd(SessionChatPrefix + name, chat))
                {
                    if (disposeOnClose && (chat is AiChatSessionBase b))
                        Interlocked.Exchange(ref b.HttpSessionOwner, new AiChatSessionBase.HttpSessionLink(b, hs))?.Unhook();
                    return true;
                }
                chat.ChatId = null;
            }
            return false;
        }

        /// <summary>
        /// Try to get a chat session stored in the http session of the user
        /// </summary>
        /// <param name="name">The chat id</param>
        /// <param name="request">The request (holding the http session)</param>
        /// <param name="chat">The chat session if found</param>
        /// <returns>True if found</returns>
        public bool TryGetSession(String name, HttpServerRequest request, out IAiChatSession chat)
        {
            return request.Session.TryGet(SessionChatPrefix + name, out chat);
        }

        /// <summary>
        /// Remove a chat session stored in the http session of the user, the agents that it created are closed (it isn't disposed when the http
        /// session closes any more)
        /// </summary>
        /// <param name="name">The chat id</param>
        /// <param name="request">The request (holding the http session)</param>
        /// <returns>The removed session, or null if not found</returns>
        public IAiChatSession RemoveChatSession(String name, HttpServerRequest request)
        {
            if (!request.Session.TryRemove(SessionChatPrefix + name, out IAiChatSession chat))
                return null;
            lock (chat)
            {
                chat.ChatId = null;
            }
            if (chat is AiChatSessionBase b)
                Interlocked.Exchange(ref b.HttpSessionOwner, null)?.Unhook();
            chat.CloseAgents();
            return chat;
        }

        readonly ConcurrentDictionary<String, IAiChatSession> ChatSessions = new ConcurrentDictionary<string, IAiChatSession>(StringComparer.OrdinalIgnoreCase);

        IAiChatSession GetValidatedSession(out IChatController controller, out ChatScopes scope, String name, HttpServerRequest request)
        {
            controller = ChatController;
            if (controller == null)
                throw new Exception(GetType().Name.ToQuoted() + " is not registered to any " + nameof(ChatService).ToQuoted());
            if (request.Session.TryGet<IAiChatSession>(SessionChatPrefix + name, out var s))
            {
                scope = ChatScopes.Session;
                return s;
            }
            scope = ChatScopes.Global;
            var auth = request.Session?.Auth;
            var c = ChatSessions;
            if (!c.TryGetValue(name, out s))
            {
                lock (c)
                {
                    if (!c.TryGetValue(name, out s))
                    {
                        if ((name != "Debug") && (name != "Pure"))
                            throw new ArgumentException("No chat session named " + name.ToQuoted(), nameof(name));
                        if ((auth == null) || (!auth.IsValid(Authorization.RoleDebug)))
                            throw new Exception("Session is not authorized to acccess chat session " + name.ToQuoted());
                        s = CreateAiChatSession(true, null, "Debug", "Debug", name != "Pure", null, null);
                        s.ChatId = name;
                        c.TryAdd(name, s);
                    }
                }
            }
            if (s == null)
                throw new ArgumentException("No chat session named " + name.ToQuoted(), nameof(name));
            if (auth == null)
                if (s.JoinAuth != null)
                    throw new Exception("Session is not authorized to acccess chat session " + name.ToQuoted());
            if (!auth.IsValid(s.JoinAuth))
                throw new Exception("Session is not authorized to chat session " + name.ToQuoted());
            return s;
        }

        /// <summary>
        /// Ends the text of an answer that was stopped
        /// </summary>
        const String StoppedMark = "⏹";

        static bool IsAuth(HttpServerRequest request, IReadOnlyList<String> tokens)
        {
            var auth = request.Session?.Auth;
            if (auth == null)
                if (tokens != null)
                    return false;
            return auth.IsValid(tokens);
        }

        /// <inheritdoc />
        public string Name { get; init; }


        IChatController ChatController;



        /// <inheritdoc />
        public Task<string> CreateNewChat(string type, HttpServerRequest request)
        {
            throw new NotImplementedException();
        }

        /// <inheritdoc />
        public async Task<bool> Clear(string providerChatId, HttpServerRequest request)
        {
            var s = GetValidatedSession(out var c, out var scope, providerChatId, request);
            var session = request.Session;
            var auth = session.Auth;
            if ((auth == null) || (!auth.IsValid(s.ClearAuth)))
                throw new Exception("Not authorized to clear this chat session");
            //  (a running answer holds the lock until it ends: stop it; the agents belong to the conversation; waiting messages are dropped,
            //  their senders get their drafts back)
            s.DropPendingInput();
            s.CancelTurn();
            s.CloseAgents();
            using (await s.ChatQueryLock.Lock().ConfigureAwait(false))
            {
                lock (s.Messages)
                {
                    if (s.Messages.Count > 0)
                    {
                        s.Messages.Clear();
                        s.MessageLookup.Clear();
                        s.ClearApiMessages();
                        c.ClearAllMessages(providerChatId, session, scope);
                    }
                }
            }
            s.InvokeCleared(request);
            return true;
        }

        /// <inheritdoc />
        public Task<bool> Stop(String providerChatId, HttpServerRequest request)
        {
            var s = GetValidatedSession(out var c, out var scope, providerChatId, request);
            var turn = s.TurnCancel;
            var running = turn.CanBeCanceled && (!turn.IsCancellationRequested);
            s.CancelTurn();
            //  (the queries of its agents are part of the answer)
            s.StopAgents();
            return Task.FromResult(running);
        }

        /// <inheritdoc />
        public async Task<bool> ForceClear(string providerChatId, HttpServerRequest request)
        {
            var s = GetValidatedSession(out var c, out var scope, providerChatId, request);
            var session = request.Session;
            //  (a running answer holds the lock until it ends: stop it; the agents belong to the conversation; waiting messages are dropped,
            //  their senders get their drafts back)
            s.DropPendingInput();
            s.CancelTurn();
            s.CloseAgents();
            using (await s.ChatQueryLock.Lock().ConfigureAwait(false))
            {
                lock (s.Messages)
                {
                    if (s.Messages.Count > 0)
                    {
                        s.Messages.Clear();
                        s.MessageLookup.Clear();
                        s.ClearApiMessages();
                        c.ClearAllMessages(providerChatId, session, scope);
                    }
                }
            }
            s.InvokeCleared(request);
            return true;
        }




        /// <inheritdoc />
        public async Task<bool> RemoveMessage(string providerChatId, long messageId, HttpServerRequest request)
        {
            var s = GetValidatedSession(out var c, out var scope, providerChatId, request);
            var session = request.Session;
            var auth = session.Auth;
            using (await s.ChatQueryLock.Lock().ConfigureAwait(false))
            {
                lock (s.Messages)
                {
                    if (!s.MessageLookup.TryGetValue(messageId, out var m))
                        throw new Exception("Unknown message id #" + messageId);
                    //  A session chat (only this http session sees it), a message only for this user, its own message, or a user who may
                    //  clear the chat. Before 2026-11-28 every public message of a shared chat passed (IsFor is also true for messages to
                    //  everyone): any member could delete anyone's message
                    var guid = auth?.Guid;
                    if ((scope != ChatScopes.Session) && !m.IsPrivateTo(guid) && !m.IsAuthor(guid))
                    {
                        if ((auth == null) || (!auth.IsValid(s.ClearAuth)))
                            throw new Exception("Not authorized to clear this message");
                    }
                    if (!s.MessageLookup.TryRemove(messageId, out m))
                        throw new Exception("Internal error!");
                    s.Messages.Remove(m);
                    c.RemoveMessage(providerChatId, messageId, session, ChatScopes.Global);
                }
            }
            return true;
        }


        /// <inheritdoc />
        public Task<long> GetCurrentId(string providerChatId, HttpServerRequest request)
        {
            var s = GetValidatedSession(out var c, out var scope, providerChatId, request);
            return Task.FromResult(s.MsgId);

        }

        static Chat.ChatMessage[] InternalGetMessages(IAiChatSession s, String guid, long pivotId, int maxCount)
        {
            bool reverse = maxCount < 0;
            if (reverse)
                maxCount = -maxCount;
            List<Chat.ChatMessage> ret = new (maxCount);
            var m = s.Messages;
            lock (m)
            {
                //  (the count inside the lock: a clear or a delete between the two could index past the end)
                var ml = m.Count;
                if (ml > 0)
                {
                    if (pivotId <= 0)
                    {
                        while (ml > 0)
                        {
                            --ml;
                            var msg = m[ml];
                            if (msg.IsFor(guid))
                            {
                                ret.Add(msg);
                                if (ret.Count >= maxCount)
                                    break;
                            }
                        }
                        ret.Reverse();
                    }
                    else
                    {
                        var max = m[ml - 1].Id;
                        if (reverse)
                        {
                            var i = BinarySearch.Upper(0, ml, pivotId, i => m[i].Id);
                            if (i >= 0)
                            {
                                while (i > 0)
                                {
                                    --i;
                                    var msg = m[i];
                                    if (msg.IsFor(guid))
                                    {
                                        ret.Add(msg);
                                        if (ret.Count >= maxCount)
                                            break;
                                    }
                                }
                                ret.Reverse();
                            }
                        }else { 
                            var i = BinarySearch.Lower(0, ml, pivotId, i => m[i].Id);
                            if (i >= 0)
                            {
                                while (i < ml)
                                {
                                    var msg = m[i];
                                    if (msg.IsFor(guid))
                                    {
                                        ret.Add(msg);
                                        if (ret.Count >= maxCount)
                                            break;
                                    }
                                    ++i;
                                }
                            }
                        }
                    }
                }
            }
            return ret.ToArray();
        }


        /// <inheritdoc />
        public Task<Chat.ChatMessage[]> GetMessages(string providerChatId, HttpServerRequest request, long pivotId, int maxCount)
        {
            var s = GetValidatedSession(out var c, out var scope, providerChatId, request);
            return Task.FromResult(InternalGetMessages(s, request.Session.Auth?.Guid, pivotId, maxCount));
        }

        /// <inheritdoc />
        public Task<ChatJoinResponse> Join(string providerChatId, HttpServerRequest request, long pivotId, int maxCount)
        {
            var s = GetValidatedSession(out var c, out var scope, providerChatId, request);
            var session = request.Session;
            var a = session.Auth;
            var msgs = InternalGetMessages(s, a?.Guid, pivotId, maxCount);
            var ca = s.ClearAuth;
            return Task.FromResult(new ChatJoinResponse
            {
                UserName = ChatTools.GetUsername(session),
                Lang = session.Language,
                MaxTextLength = MaxChatTextLength,
                MaxDataCount = 5,
                Messages = msgs,
                CanClear = a == null ? (ca == null) : a.IsValid(ca),
                CanRemove = ChatRemoveMessages.None,
                CanPost = true,
                CanStop = true,
                SpeechName = s.SpeechNames?.Select(x => String.Format(x, s.AgentSpeechName))?.ToArray(),
                Voices = s.Voices?.Select(x => new Chat.ChatVoice
                {
                    Name = String.Format(x.Name, s.AgentName, s.ErrorName),
                    Language = x.Language,
                    Male = x.Male,
                    Pitch = x.Pitch,
                    Rate = x.Rate,
                    Voice = x.Voice,
                }).ToArray(),
                EnableSpeechByDefault = s.EnableSpeechByDefault,
                AllowMarkDown = s.AllowUserMarkDown,
                CanStore = s.AllowStore,
                CanTranslate = s.CanTranslate,
                CanShowProfile = s.CanShowProfile,
                UploadRepo = s.CanUpload ? "UserPrivate" : null,
                DoNotConfirmClear = true,
                Menus = GetChatMenus(s, scope, session),
                Scripts = GetChatScripts(s),
            });
        }

        /// <inheritdoc />
        public async Task<bool> SetValue(String providerChatId, HttpServerRequest request, long messageId, String key, String value)
        {
            var s = GetValidatedSession(out var c, out var scope, providerChatId, request);
            if ((key == ReasoningKey) && (s.ModelOptions?.ReasoningMenu ?? false))
            {
                if (!Enum.TryParse<AiReasoning>(value, out var level))
                    throw HttpResponseException.Refused(value.ToQuoted() + " is not a reasoning level");
                await SetChatModel(providerChatId, new AiChatModelRequest { Reasoning = level }, request).ConfigureAwait(false);
                return true;
            }
            return await s.SetValue(c, providerChatId, scope, request.Session, messageId, key, value).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public bool SendMessageAs(string providerChatId, HttpServerRequest request, ChatMessageBody message, String from = null, String fromImage = null, String toUserGuid = null)
        {
            var s = GetValidatedSession(out var c, out var scope, providerChatId, request);
            var m = new Chat.ChatMessage
            {
                Id = s.NextMsgId(),
                From = from ?? "SYSTEM",
                FromImage = fromImage,
                Text = message.Text,
                Data = message.Data,
                Format = message.Format,
                Time = DateTime.UtcNow,
                //  Sent as the session's agent (ex: a welcome message of the AI): tagged as written by the AI
                Flags = (from != null) && String.Equals(from, s.AgentName, StringComparison.Ordinal) ? ChatMessageFlags.FromAi : 0,
            };
            m.SetTo(toUserGuid);
            lock (s.Messages)
            {
                s.Messages.Add(m);
                s.MessageLookup[m.Id] = m;
            }
            c.PostMessage(providerChatId, m, request.Session, scope);
            return true;
        }


        /// <summary>
        /// Remove the "sandbox:" prefix (and the slashes after it) of the links a model writes (called with the whole text on every streaming update)
        /// </summary>
        /// <param name="s">The text</param>
        /// <returns>The text without the prefixes, the same instance when it has none (no allocation)</returns>
        static String ReplaceSandbox(String s)
        {
            if (s == null)
                return s;
            var l = s.Length;
            if (l < 10)
                return s;
            //  Most texts have no sandbox link: nothing to build
            var first = s.FastIndexOf("sandbox:", 0);
            if (first < 0)
                return s;
            var sb = new StringBuilder(l);
            int i = 0;
            for (; ; )
            {
                var j = s.FastIndexOf("sandbox:", i);
                if (j < 0)
                    break;
                var d = j - i;
                if (d > 0)
                    sb.Append(s, i, d);
                i = j + 8;
                while (i < l)
                {
                    if (s[i] != '/')
                        break;
                    ++i;
                }
            }
            if (i < l)
                sb.Append(s, i, l - i);
            if (sb.Length == l)
                return s;
            return sb.ToString();
        }



        readonly ConcurrentDictionary<String, AiCommand> Commands = new(StringComparer.Ordinal);

        /// <summary>
        /// Add a command (ex: "/help") that is available in all chats of this service
        /// </summary>
        /// <param name="name">The name of the command</param>
        /// <param name="func">The function that runs the command (arguments, session, request), returns the message to show</param>
        /// <param name="args">A description of the arguments (null if none)</param>
        /// <param name="desc">A description of what the command does</param>
        /// <param name="auths">The auth required to run the command</param>
        public void AddCommand(String name, Func<String, IAiChatSession, HttpServerRequest, Task<Chat.ChatMessage>> func, String args, String desc, params String[] auths)
        {
            Commands.TryAdd(name, new AiCommand(name, auths, func, args, desc));
        }

        Task<Chat.ChatMessage> CmdHelp(String args, IAiChatSession s, HttpServerRequest r)
        {
            var session = r.Session;
            var haveDebug = session.IsValid(["debug"]);
            StringBuilder p = new StringBuilder();
            p.AppendLine("Available commands in this session:");
            void addCommand(AiCommand t)
            {
                var a = t.Auth;
                if (!haveDebug)
                    if (!session.IsValid(a))
                        return;

                p.Append("- **").Append(AiTools.MdEscape(t.Name)).Append("**");
                var g = t.Args;
                if (!String.IsNullOrEmpty(g))
                    p.Append(' ').Append(AiTools.MdEscape(g));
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
                            p.Append(" *").Append(AiTools.MdEscape(st)).Append('*');
                        }
                    }
                }
                var d = t.Desc;
                if (String.IsNullOrEmpty(d))
                    p.AppendLine();
                else
                    p.Append(" **\\-** ").AppendLine(AiTools.MdEscape(d));
            }

            foreach (var x in s.Commands)
                addCommand(x.Value);
            foreach (var x in Commands)
            {
                if (s.Commands.ContainsKey(x.Key))
                    continue;
                addCommand(x.Value);
            }
            foreach (var x in s.ALlTools)
            {
                var v = x.Value.AsCommand;
                var vn = v.Name;
                if (s.Commands.ContainsKey(x.Key))
                    continue;
                if (Commands.ContainsKey(x.Key))
                    continue;
                addCommand(v);
            }
            return Task.FromResult(new Chat.ChatMessage
            {
                Text = p.ToString(),
                Format = Chat.ChatMessageFormats.MarkDown,
            });
        }



#pragma warning disable CS0649

        sealed class TrainMsg
        {
            public String role;
            public String content;
        }

        sealed class TrainConversation
        {
            public TrainMsg[] messages;
        }
#pragma warning restore CS0649


        async Task<Chat.ChatMessage> CmdClear(String args, IAiChatSession s, HttpServerRequest r)
        {
            if (await Clear(s.ChatId, r).ConfigureAwait(true))
                return null;
            return new Chat.ChatMessage
            {
                Text = "Failed to clear, not allowed?",
                Format = Chat.ChatMessageFormats.Text,
            };
        }

        async Task<Chat.ChatMessage> CmdSaveConversation(String args, IAiChatSession s, HttpServerRequest r)
        {
            Byte[] data;
            using (MemoryStream stream = new())
            {
                using (Utf8JsonWriter writer = new(stream))
                {
                    writer.WriteStartObject();
                    s.WriteConversation(writer);
                    writer.WriteEndObject();
                }
                data = stream.ToArray();
            }
            var filename = "Training_" + SHA256.HashData(data).ToHex() + ".json";
            await File.WriteAllBytesAsync(filename, data).ConfigureAwait(false);
            return new Chat.ChatMessage
            {
                Text = "Saved chat to file *" + AiTools.MdEscape(filename) + "*",
                Format = Chat.ChatMessageFormats.MarkDown,
            };
        }

        async Task<Chat.ChatMessage> CmdShowPrompt(String args, IAiChatSession s, HttpServerRequest r)
        {
            var p = await s.BuildSystemPrompt(r.Session).ConfigureAwait(false);
            if (p == null)
                return new Chat.ChatMessage
                {
                    Text = "There is no system prompt!",
                    Format = ChatMessageFormats.Text,
                };
            return new Chat.ChatMessage
            {
                Text = String.Join(StringTools.EscapeMD(p), "```\n", "\n```"),
                Format = ChatMessageFormats.MarkDown,
            };
        }


        /// <summary>
        /// Called when token usage is reported
        /// </summary>
        /// <param name="request">The request</param>
        /// <param name="inputTokens">The number of input tokens</param>
        /// <param name="outputTokens">The number of output tokens</param>
        /// <returns>A task that completes when the usage is handled</returns>
        public delegate Task UsageDelegate(HttpServerRequest request, long inputTokens, long outputTokens);


        /// <summary>
        /// Callback with usage stats, args are: the request, model, number of input tokens, number of output tokens
        /// </summary>
        public event Func<HttpServerRequest, String, long, long, Task> OnUse;

        /// <summary>
        /// Callback with the token use of a chat completion or of a web search that the chat made, with the cached part of the input (raised along with <see cref="OnUse"/>)
        /// </summary>
        public event Func<HttpServerRequest, AiTokenUse, Task> OnTokenUse;


        static IReadOnlyDictionary<String, String> ImageExtensions = ReadOnlyData.Dictionary<String, String>(StringComparer.Ordinal,
                new KeyValuePair<String, String>("png", MimeTypeMap.GetMimeType("png")?.Item1),
                new KeyValuePair<String, String>("jpg", MimeTypeMap.GetMimeType("jpg")?.Item1),
                new KeyValuePair<String, String>("jpeg", MimeTypeMap.GetMimeType("jpeg")?.Item1),
                new KeyValuePair<String, String>("webp", MimeTypeMap.GetMimeType("webp")?.Item1),
                new KeyValuePair<String, String>("gif", MimeTypeMap.GetMimeType("gif")?.Item1)
            );


        /// <summary>
        /// The attachments of a message that aren't sent to the model as content (every file that isn't an image), listed by url after the text,
        /// so the model knows they are there (a tool can read them)
        /// </summary>
        /// <param name="text">The text of the message</param>
        /// <param name="message">The message with its attachments (Data, separated by ';')</param>
        /// <returns>The text, followed by the list of those attachments if there are any</returns>
        static String AppendOtherAttachments(String text, ChatMessageBody message)
        {
            var d = message.Data;
            if (String.IsNullOrEmpty(d))
                return text;
            var exts = ImageExtensions;
            var others = d.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(x => !exts.ContainsKey(x.Substring(x.LastIndexOf('.') + 1).FastToLower()))
                .ToList();
            if (others.Count <= 0)
                return text;
            return String.Concat(text, "\n\n\nThe user attached these files to the message (they are not shown to you, a tool may read them):\n * ", String.Join("\n * ", others.Select(x => StringTools.EscapeMD(x).ToQuoted())));
        }

        async Task<IReadOnlyList<ValueTuple<AiContentPart, String>>> GetData(ChatMessageBody message, HttpServerRequest request)
        {
            var d = message.Data;
            if (d == null)
                return null;
            var us = UserStorage;
            var stores = AiFileStoreService.Get(Manager);
            if ((us == null) && (stores == null))
                return null;
            var dd = d.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var dl = dd.Length;
            var exts = ImageExtensions;
            List<ValueTuple<AiContentPart, String>> images = new (dl);
            for (int i = 0; i < dl; ++ i)
            {
                var fn = dd[i];
                var x = fn;
                while (x.FastStartsWith("../"))
                    x = x.Substring(3);
                try
                {
                    var ext = x.Substring(x.LastIndexOf('.') + 1);
                    if (!exts.TryGetValue(ext.FastToLower(), out var mime))
                        continue;
                    BinaryData bd;
                    //  (a file of a chat's file store, ex: an image that an agent made)
                    var sf = stores == null ? null : await stores.TryRead(fn, request).ConfigureAwait(false);
                    if (sf != null)
                    {
                        images.Add(ValueTuple.Create(AiContentPart.CreateImagePart(BinaryData.FromBytes(sf.Data), mime, true), fn));
                        continue;
                    }
                    if (us == null)
                        continue;
                    using var t = await us.ReadFile(request, x, false).ConfigureAwait(false);
                    if (t == null)
                        continue;
                    //  Must copy, the unmanaged memory is released when t is disposed (end of this scope)
                    bd = BinaryData.FromBytes(t.Memory.ToArray());
                    var p = AiContentPart.CreateImagePart(bd, mime, true);
                    images.Add(ValueTuple.Create(p, fn));
                }
                catch
                {
                }
            }
            return images.Count <= 0 ? null : images;
        }

        /// <inheritdoc />
        public async Task<bool> UserMessage(string providerChatId, HttpServerRequest request, ChatMessageBody message)
        {
            var s = GetValidatedSession(out var c, out var scope, providerChatId, request);
            if ((message.Format == ChatMessageFormats.MarkDown) && (!s.AllowUserMarkDown))
                throw new ArgumentException("Users may not send MarkDown messages!", nameof(message.Format));
            var session = request.Session;
            var from = ChatTools.GetUsername(session);
            Chat.ChatMessage m;
            var body = message.Text?.Trim() ?? "";
            //  (a message with only attachments is answered: the AI gets the files)
            var hasData = !String.IsNullOrWhiteSpace(message.Data);
            bool noResponse = body.FastStartsWith("-") || (body.Length == 0 && !hasData);
            bool isCommand = (!noResponse) && body.Length > 0 && (body[0] == '/');
            var auth = session?.Auth;
            var currentUserGuid = auth?.Guid;
            if (noResponse || isCommand)
            {
                if (!isCommand && body.Length > 0)
                    body = body.Substring(1).TrimStart();
                m = new Chat.ChatMessage
                {
                    Id = s.NextMsgId(),
                    From = from,
                    FromImage = auth?.GetUserImage(),
                    Text = body,
                    Data = message.Data,
                    Format = message.Format,
                    Time = DateTime.UtcNow,
                    Lang = message.Lang ?? request.Language,
                };
                m.SetTo(isCommand ? currentUserGuid : null);
                lock (s.Messages)
                {
                    s.Messages.Add(m);
                    s.MessageLookup[m.Id] = m;
                }
                c.PostMessage(providerChatId, m, session, scope);
                if (!isCommand)
                    return true;
                var x = body.IndexOf(' ');
                if (x < 0)
                    x = body.Length;
                var cmdText = body.Substring(1, x - 1);
                var cmdArg = body.Substring(x).TrimStart();
                if (!s.Commands.TryGetValue(cmdText, out var cmd))
                    if (!Commands.TryGetValue(cmdText, out cmd))
                        s.TryGetToolCommand(cmdText, out cmd);
                m = new Chat.ChatMessage
                {
                    Id = s.NextMsgId(),
                    From = s.ErrorName,
                    FromImage = s.ErrorImageUrl,
                    Lang = "en",
                    Time = DateTime.UtcNow
                };
                m.SetTo(currentUserGuid);
                if (cmd == null)
                {
                    m.Text = "Command **" + AiTools.MdEscape(cmdText) + "** is unknown!";
                    m.Format = ChatMessageFormats.MarkDown;
                }else
                {
                    if (!IsAuth(request, cmd.Auth))
                    {
                        m.Text = "You are no authorized to execute command **" + AiTools.MdEscape(cmdText) + "**! ";
                        if (cmd.Auth.Count > 0)
                            m.Text += "\nOne of the following auth tokens are required:\n- " + String.Join("\n- ", cmd.Auth.Select(x => AiTools.MdEscape(x)));
                        else
                            m.Text += "\nA user must be logged in.";
                        m.Format = ChatMessageFormats.MarkDown;
                    }
                    else
                    {
                        StringBuilder link = new StringBuilder();
                        if (request != null)
                        {
                            request.Properties[OpenAiToolExt.RequestAiToolContext] = new AiToolContext(s, link,
                                new AiFileSaver(
                                    (mime, data, filename) => m.AddFileData(mime, data, Name, providerChatId, s.JoinAuth, request, filename),
                                    (mime, data, filename) => m.AddFileData(mime, data, Name, providerChatId, s.JoinAuth, request, filename)).Save,
                                data => m.AddData(data, Name, providerChatId, request), request);
                        }
                        try
                        {
                            request.Session.Set("AiCommand", true);
                            var n = await cmd.Fn(cmdArg, s, request).ConfigureAwait(false);
                            if (n == null)
                                return true;
                            m.From = n.From ?? "System";
                            m.FromImage = n.FromImage;
                            m.Text = n.Text;
                            m.Format = n.Format;
                            m.TextInfos = n.TextInfos;
                            if (link.Length > 0)
                                m.Data = link.ToString();
                        }
                        catch (Exception ex)
                        {
                            m.Text = String.Join(ex.SafeMessage(), "```\n", "\n```");
                            m.Format = ChatMessageFormats.MarkDown;
                        }
                        finally
                        {
                            request.Session.Set("AiCommand", false);
                        }
                    }
                }
                m.Flags &= ~ChatMessageFlags.IsWorking;
                lock (s.Messages)
                {
                    s.Messages.Add(m);
                    s.MessageLookup[m.Id] = m;
                }
                c.PostMessage(providerChatId, m, session, scope);
                return true;
            }
            //  (the model that the user sent the message to answers it: it can't be changed from here on)
            var pending = s as AiChatSessionBase;
            pending?.BeginUserMessage();
            try
            {
                return await HandleUserMessage(s, c, scope, providerChatId, request, message, body, from).ConfigureAwait(false);
            }
            finally
            {
                pending?.EndUserMessage();
            }
        }

        /// <summary>
        /// Handle a user message that the AI answers: wait for its turn and answer it
        /// </summary>
        /// <param name="s">The chat session</param>
        /// <param name="c">The chat controller</param>
        /// <param name="scope">The scope of the chat</param>
        /// <param name="providerChatId">The chat id</param>
        /// <param name="request">The request that sent the message</param>
        /// <param name="message">The message</param>
        /// <param name="body">The text of the message</param>
        /// <param name="from">The name of the user</param>
        /// <returns>True if the model got the message</returns>
        async Task<bool> HandleUserMessage(IAiChatSession s, IChatController c, ChatScopes scope, String providerChatId, HttpServerRequest request, ChatMessageBody message, String body, String from)
        {
            var session = request.Session;
            var auth = session?.Auth;
            var currentUserGuid = auth?.Guid;
            s.InvokeOnUserMessageBegin(body, request);
            //  The text the model gets: minimized (OptimizePrompt, the chat shows it as written), the attachments that aren't images listed
            //  before FormatUserMessage (so the formatter sees them, and what it appends comes last)
            var modelText = s.UserText(body);
            if (modelText.Length == 0)
                modelText = "(The user sent only the attached files.)";
            modelText = AppendOtherAttachments(modelText, message);
            var f = s.FormatUserMessage;
            if (f != null)
                modelText = f(session, from, modelText);
            var extraData = await GetData(message, request).ConfigureAwait(false);
            //  The chat message, posted when the model gets the message (PostUserMessage)
            var m = new Chat.ChatMessage
            {
                From = from,
                FromImage = auth?.GetUserImage(),
                Text = body,
                Data = message.Data,
                Format = message.Format,
                Lang = session?.Language,
            };
            //  (a message is only added to an answer to the same user: the tools of an answer run with the auth of its request)
            var input = new AiPendingUserMessage((Object)currentUserGuid ?? session, modelText, extraData, from, new TurnInput(request, m));
            if (!s.QueueOrStartAnswer(input))
            {
                //  An answer runs: the message waits, the model gets it with the results of its next tool calls (it is posted then),
                //  else it starts the next answer, run here (with this request)
                var r = await input.Result.ConfigureAwait(false);
                if (r != AiPendingResults.Answer)
                    return r == AiPendingResults.Delivered;
            }
            try
            {
                using (await s.ChatQueryLock.Lock().ConfigureAwait(false))
                    await AnswerUserMessage(s, c, scope, providerChatId, input).ConfigureAwait(false);
            }
            finally
            {
                //  (a message that still waits starts the next answer, run by its sender)
                s.EndAnswerTurn();
            }
            return true;
        }

        /// <summary>
        /// The request and the chat message of a user message (<see cref="AiPendingUserMessage.State"/>)
        /// </summary>
        /// <param name="Request">The request that sent the message</param>
        /// <param name="Message">The chat message, its id and time are set when it is posted</param>
        sealed record TurnInput(HttpServerRequest Request, Chat.ChatMessage Message);

        /// <summary>
        /// Post a user message to the chat (when the model gets it)
        /// </summary>
        /// <param name="s">The chat session</param>
        /// <param name="c">The chat controller</param>
        /// <param name="scope">The scope of the chat</param>
        /// <param name="providerChatId">The chat id</param>
        /// <param name="input">The message</param>
        static void PostUserMessage(IAiChatSession s, IChatController c, ChatScopes scope, String providerChatId, AiPendingUserMessage input)
        {
            var ti = (TurnInput)input.State;
            var m = ti.Message;
            m.Id = s.NextMsgId();
            m.Time = DateTime.UtcNow;
            lock (s.Messages)
            {
                s.Messages.Add(m);
                s.MessageLookup[m.Id] = m;
            }
            c.PostMessage(providerChatId, m, ti.Request.Session, scope);
        }

        /// <summary>
        /// Answer a user message (a turn): post it, then stream the answer to a new AI message.
        /// A user message from the same user that comes in meanwhile is added at the next tool results (TakeInjectedMessages):
        /// it is posted then, and the AI message moves below it (the answer goes on in a new AI message with the same content).
        /// </summary>
        /// <param name="s">The chat session</param>
        /// <param name="c">The chat controller</param>
        /// <param name="scope">The scope of the chat</param>
        /// <param name="providerChatId">The chat id</param>
        /// <param name="input">The message (its request is used for the whole answer)</param>
        async Task AnswerUserMessage(IAiChatSession s, IChatController c, ChatScopes scope, String providerChatId, AiPendingUserMessage input)
        {
            var request = ((TurnInput)input.State).Request;
            var session = request.Session;
            //  (Clear stops the answer: CancelTurn)
            using var turn = s.BeginTurn();
            //  (an agent's answer fills the one of the query that started it, see AiDebugAgentQuery)
            var debug = (s as AiChatSessionBase)?.TakeTurnDebug() ?? new AiDebugMessage();
            PostUserMessage(s, c, scope, providerChatId, input);
            var loadingData = s.WorkingImageUrl;
            var start = DateTime.UtcNow;
            //  Guards the AI message being written (m): it is replaced when user messages are added during the answer
            var gate = new Object();
            bool didChange = false;
            DateTime sendNext = DateTime.MinValue;
            //  The tools that run, null between the batches
            AiToolBatch shownTools = null;

            //  A new AI message, working
            Chat.ChatMessage NewAiMessage()
            {
                var n = new Chat.ChatMessage
                {
                    Id = s.NextMsgId(),
                    From = s.AgentName,
                    FromImage = s.AgentImageUrl,
                    Text = s.ThinkMessage,
                    Data = loadingData,
                    Lang = session?.Language,
                    Time = DateTime.UtcNow,
                    Flags = ChatMessageFlags.IsWorking | ChatMessageFlags.FromAi,
                };
                n.AddNamedData(AiTools.DebugKey, debug);
                lock (s.Messages)
                {
                    s.Messages.Add(n);
                    s.MessageLookup[n.Id] = n;
                }
                c.PostMessage(providerChatId, n, session, scope);
                return n;
            }

            var m = NewAiMessage();

            //  The request waits for the AI provider: the message says so at its end, until it goes on
            String waiting = null;
            void ShowWait(AiLimitWait wait)
            {
                lock (gate)
                {
                    if (waiting != null && m.Text?.EndsWith(waiting, StringComparison.Ordinal) == true)
                        m.Text = m.Text.Substring(0, m.Text.Length - waiting.Length);
                    waiting = wait == null ? null : "\n\n" + wait;
                    m.Text += waiting;
                    didChange = true;
                }
            }

            //  The links of the answers that were sent back (AiChatSessionBase.CheckAnswer)
            String keptLinks = null;

            //  Show the answer so far in the AI message (gate held)
            void Show(String text, String link)
            {
                m.ToolIcons = null;
                m.Text = ReplaceSandbox(text);
                m.Data = ReplaceSandbox(String.Concat(keptLinks, link).TrimStart(';'));
                didChange = true;
            }

            //  An AI message is done (gate held)
            void Finish(Chat.ChatMessage x)
            {
                x.Format = ChatMessageFormats.MarkDown;
                x.Flags &= ~ChatMessageFlags.IsWorking;
                x.ToolIcons = null;
                x.MenuItems = s.GetMenu(session, true, AiTools.EmptyStringSet);
                c.ReplaceMessage(providerChatId, x, session, scope);
            }

            //  User messages are added while the answer runs (the model gets them with the results of its next tool calls, the answer isn't
            //  stopped): the AI message moves below them, its message so far is removed and the answer goes on in a new one with the same
            //  text, links and tool icons
            s.BeginAnswerTurn(input.Owner, (taken, text, link) =>
            {
                lock (gate)
                {
                    var old = m;
                    lock (s.Messages)
                    {
                        s.Messages.Remove(old);
                        s.MessageLookup.Remove(old.Id);
                    }
                    c.RemoveMessage(providerChatId, old.Id, session, scope);
                    foreach (var x in taken)
                        PostUserMessage(s, c, scope, providerChatId, x);
                    m = NewAiMessage();
                    m.Text = old.Text;
                    m.ToolIcons = old.ToolIcons;
                    m.Data = old.Data;
                    didChange = false;
                    c.ReplaceMessage(providerChatId, m, session, scope);
                }
            });
            try
            {
                if (s is AiQuerySessionBase waits)
                    waits.OnLimitWait = ShowWait;
                String error;
                using (var t = new PeriodicTask(() =>
                {
                    lock (gate)
                    {
                        if (!didChange)
                            return true;
                        var now = DateTime.UtcNow;
                        if (sendNext > DateTime.MinValue)
                        {
                            if (now < sendNext)
                                return true;
                        }
                        sendNext = now.AddMilliseconds(200);
                        c.ReplaceMessage(providerChatId, m, session, scope);
                        didChange = false;
                    }
                    return true;
                }, 50))
                {
                    //  The providers add the cached input tokens of their responses to this scope, the usage is recorded here (not again by queries made in it)
                    using var usageScope = AiUsageScope.BeginRecording(session?.Auth?.Username, s as AiChatSessionBase);
                    long reportedCached = 0;
                    Task<String> Complete(String message, IReadOnlyList<ValueTuple<AiContentPart, String>> attached) => s.CompleteUpdate(message, attached, request, (text, link) =>
                    {
                        //  (a stopped turn stops streaming its text)
                        s.TurnCancel.ThrowIfCancellationRequested();
                        lock (gate)
                            Show(text, link);
                        return Task.CompletedTask;
                    },
                        new AiFileSaver(
                            (mime, data, filename) =>
                            {
                                lock (gate)
                                {
                                    if (m.Data == loadingData)
                                    {
                                        m.Text += "💾 ";
                                        didChange = true;
                                    }
                                    return m.AddFileData(mime, data, Name, providerChatId, s.JoinAuth, request, filename);
                                }
                            },
                            (mime, data, filename) =>
                            {
                                lock (gate)
                                {
                                    if (m.Data == loadingData)
                                    {
                                        m.Text += "💾 ";
                                        didChange = true;
                                    }
                                    return m.AddFileData(mime, data, Name, providerChatId, s.JoinAuth, request, filename);
                                }
                            }).Save,
                        data =>
                        {
                            Chat.ChatMessage x;
                            lock (gate)
                                x = m;
                            return x.AddData(data, Name, providerChatId, request);
                        },
                        tools =>
                        {
                            lock (gate)
                            {
                                if (m.Data == loadingData)
                                {
                                    if (tools == null)
                                        m.Text += "] ";
                                    else if (tools != shownTools)
                                    {
                                        m.Text += "[";
                                        m.ToolIcons = [.. m.ToolIcons ?? [], .. tools.IconsAt(m.Text.Length)];
                                        m.Text += tools.Text;
                                    }
                                    //  (else a call started or ended: its information, shared with the message, was updated)
                                    didChange = true;
                                }
                                shownTools = tools;
                            }

                        },
                        debug, input.From,
                        async (model, inputCount, outputCount) =>
                        {
                            //  (the cached tokens since the last report)
                            var allCached = usageScope.CachedTokens;
                            var cached = allCached - reportedCached;
                            reportedCached = allCached;
                            //  (the model may be of another AI service, see AiChatSessionBase.ModelService)
                            AiModelUsage.RecordTokens((s as AiQuerySessionBase)?.UsageService ?? Name, s.Model ?? model, inputCount, cached, outputCount, usageScope.User);
                            (s as AiChatSessionBase)?.AddUsage(inputCount, cached, outputCount);
                            await OnUse.RaiseEvents(request, model, inputCount, outputCount).ConfigureAwait(false);
                            await OnTokenUse.RaiseEvents(request, new AiTokenUse(model, inputCount, cached, outputCount)).ConfigureAwait(false);
                        }
                    );
                    error = await Complete(input.Text, input.ExtraData).ConfigureAwait(false);
                    //  (the chat's own check of the answer: it may send the AI back to work)
                    for (int sentBack = 0; (error == null) && ((s as AiChatSessionBase)?.CheckAnswer is { } check); ++sentBack)
                    {
                        String answered;
                        lock (gate)
                            answered = m.Text;
                        var (forAi, forUser) = await check(request, answered, sentBack).ConfigureAwait(false);
                        s.TurnCancel.ThrowIfCancellationRequested();
                        if (String.IsNullOrEmpty(forAi) || (sentBack >= ((AiChatSessionBase)s).AnswerChecks))
                        {
                            if (!String.IsNullOrEmpty(forUser))
                                lock (gate)
                                    m.Text = String.Concat(m.Text?.TrimEnd(), "\n\n", forUser);
                            break;
                        }
                        lock (gate)
                        {
                            if (!String.IsNullOrEmpty(m.Data) && (m.Data != loadingData))
                                keptLinks = m.Data + ";";
                            m.Text = s.ThinkMessage;
                            m.Data = loadingData;
                            didChange = true;
                        }
                        error = await Complete(forAi, null).ConfigureAwait(false);
                    }
                    lock (gate)
                    {
                        didChange = false;
                    }
                }
                if (error != null)
                {
                    lock (gate)
                    {
                        m.From = s.ErrorName;
                        m.FromImage = s.ErrorImageUrl;
                        m.Text += String.Join(error, "\n\n```\n", "\n```");
                        if (m.Data == s.WorkingImageUrl)
                            m.Data = null;
                    }
                }
            }
            catch (OperationCanceledException) when (s.TurnCancel.IsCancellationRequested)
            {
                //  Stopped (the user stopped the answer, or the chat is cleared): the answer so far is kept, marked as stopped
                lock (gate)
                {
                    var stopped = m.Text?.TrimEnd();
                    m.Text = String.IsNullOrEmpty(stopped) ? StoppedMark : String.Concat(stopped, "\n\n", StoppedMark);
                    if (m.Data == s.WorkingImageUrl)
                        m.Data = null;
                }
            }
            catch (Exception ex)
            {
                lock (gate)
                {
                    m.From = s.ErrorName;
                    m.FromImage = s.ErrorImageUrl;
                    m.Text += String.Join(ex.SafeMessage(), "\n\n```\n", "\n```");
                    if (m.Data == s.WorkingImageUrl)
                        m.Data = null;
                }
            }
            String answer;
            lock (gate)
            {
                didChange = false;
                Finish(m);
                answer = m.Text;
            }
            s.InvokeAiResponseCompleted(answer, request);
            debug.Took = DateTime.UtcNow - start;
        }

        /// <inheritdoc />
        public Task<Chat.ChatMessage> GetChatMessage(String providerChatId, long messageId, HttpServerRequest request)
        {
            var s = GetValidatedSession(out var c, out var scope, providerChatId, request);
            lock (s.Messages)
            {
                s.MessageLookup.TryGetValue(messageId, out var m);
                return Task.FromResult(m);
            }
        }

        /// <inheritdoc />
        public void OnInit(IChatController controller)
        {
            ChatController = controller;
        }

        #endregion//IChatProvider

    }

}
