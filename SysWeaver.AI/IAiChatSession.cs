using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{

    /// <summary>
    /// A simple (stateless) query session, supporting a system prompt and tools
    /// </summary>
    public interface IAiQuerySession
    {
        #region Model

        /// <summary>
        /// The model used by this session
        /// </summary>
        String Model { get; }

        /// <summary>
        /// True if the model supports setting the temperature
        /// </summary>
        bool HaveTemperature { get; }

        /// <summary>
        /// True if the model supports a system prompt (system role)
        /// </summary>
        bool SupportSystemRole { get; }

        /// <summary>
        /// True if the model supports parallel tool calls, null if unknown
        /// </summary>
        bool? SupportParallelToolCalls { get; }

        /// <summary>
        /// Temperature of the AI model, lower is more cosistent and less random [0, 2] (1 is default).
        /// </summary>
        float Temperature { get; set; }

        /// <summary>
        /// The system prompt
        /// </summary>
        String SystemPrompt { get; set; }

        #endregion//Model

        #region Tools

        /// <summary>
        /// All tools of this session by name
        /// </summary>
        IEnumerable<KeyValuePair<String, AiTool>> ALlTools { get; }

        /// <summary>
        /// Add an API endpoint that the AI can use in this session
        /// </summary>
        /// <param name="apiName">Name of tha api local url: ex: "Api/auth/GetUser"</param>
        /// <param name="fn">An optional function name (as shown to the AI).
        /// null - will use the underlaying method name (or as specified by the OpenAiToolName attribute) in combination with the declaring type name.
        /// "" - will user the full apiName, but with '/' replaced by '_'.
        /// </param>
        /// <returns>True if the tool was added</returns>
        bool AddTool(String apiName, String fn = null);

        /// <summary>
        /// Add a tool from some registered tool
        /// </summary>
        /// <param name="name">The name of the tool</param>
        /// <returns>True if the tool was added</returns>
        bool AddRegistredTool(String name);

        /// <summary>
        /// Add a method that the AI can use in this session.
        /// </summary>
        /// <param name="instance">Object instance</param>
        /// <param name="method">The method</param>
        /// <param name="fn">Optional function name, default will be instance type name _ method name</param>
        /// <param name="perfMonitor">An optional performance monitor</param>
        /// <param name="defaultAuth">The default auth to use if there is no WebApiAuthAttribute on the method</param>
        /// <param name="defaultCachedCompression">The default compression when there is no WebApiCompressionAttribute on the method</param>
        /// <param name="defaultCompression">The default compression for uncached cached methods when there is no WebApiCompressionAttribute on the method</param>
        /// <returns></returns>
        bool AddTool(Object instance, MethodInfo method, String fn = null, PerfMonitor perfMonitor = null, String defaultAuth = ApiHttpEntry.DefaultAuth, String defaultCachedCompression = ApiHttpEntry.DefaultCachedCompression, String defaultCompression = ApiHttpEntry.DefaultCompression);

        /// <summary>
        /// Remove a tool from this session (ex: an agent that has a tool of its own in place of a generic one)
        /// </summary>
        /// <param name="name">The name of the tool</param>
        /// <returns>True if it was removed</returns>
        bool RemoveTool(String name);

        #endregion//Tools

        /// <summary>
        /// Perform a query (the query is not added to any conversation history)
        /// </summary>
        /// <param name="text">The query text</param>
        /// <param name="debug">An optional obejct used to track tool calls etc</param>
        /// <param name="onUsage">An optional function to call when token in/out usage is changed</param>
        /// <param name="extraData">optional attachements</param>
        /// <param name="cancel">Stops the query: the request to the AI is aborted, no more tools are started (a tool that runs finishes first), and an <see cref="OperationCanceledException"/> is thrown</param>
        /// <returns>The Ai response, typically MD encoded text</returns>
        Task<String> Query(String text, AiDebugMessage debug = null, Func<String, long, long, Task> onUsage = null, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData = null, CancellationToken cancel = default);
    }


    /// <summary>
    /// A chat session (a conversation), supporting a system prompt, tools, menus, commands, agents etc.
    /// Dispose it when it isn't used any more: its agents are closed.
    /// </summary>
    public interface IAiChatSession : IAiQuerySession, IDisposable
    {
        /// <summary>
        /// Raised when a user message is received (session, message text, request), before it is sent to the AI
        /// </summary>
        event Action<IAiChatSession, String, HttpServerRequest> OnUserMessage;

        /// <summary>
        /// Raised when the AI has completed a response (session, response text, request)
        /// </summary>
        event Action<IAiChatSession, String, HttpServerRequest> OnAiResponseCompleted;

        /// <summary>
        /// Raised when the messages of the chat were cleared (session, request), after the clear
        /// </summary>
        event Action<IAiChatSession, HttpServerRequest> OnCleared;

        /// <summary>
        /// The text of the temporary message shown while the AI is working on a response
        /// </summary>
        String ThinkMessage { get; set; }

        /// <summary>
        /// The id of this chat (set when the session is added to a service)
        /// </summary>
        String ChatId { get; internal set; }

        #region Menu

        /// <summary>
        /// Add a command (ex: "/tools") that users can run in this chat
        /// </summary>
        /// <param name="name">The name of the command</param>
        /// <param name="func">The function that runs the command (arguments, session, request), returns the message to show</param>
        /// <param name="args">A description of the arguments (null if none)</param>
        /// <param name="desc">A description of what the command does</param>
        /// <param name="auths">The auth required to run the command</param>
        void AddCommand(String name, Func<String, IAiChatSession, HttpServerRequest, Task<Chat.ChatMessage>> func, String args, String desc, params String[] auths);

        /// <summary>
        /// Try to get the command that runs a tool of this session
        /// </summary>
        /// <param name="name">The name of the tool</param>
        /// <param name="cmd">The command if found</param>
        /// <returns>True if a tool with the name exist in this session</returns>
        bool TryGetToolCommand(string name, out AiCommand cmd);

        /// <summary>
        /// Called when a menu value is changed
        /// </summary>
        /// <param name="c">The chat controller</param>
        /// <param name="providerChatId">The id of the chat</param>
        /// <param name="scope">The scope of the change</param>
        /// <param name="session">The session of the user</param>
        /// <param name="messageId">The id of the message the change applies to (for message menus)</param>
        /// <param name="value">The new value</param>
        /// <returns>True if the value was accepted</returns>
        delegate Task<bool> SetVarDel(Chat.IChatController c, String providerChatId, Chat.ChatScopes scope, HttpSession session, long messageId, String value);

        /// <summary>
        /// Add an item to the chat menu
        /// </summary>
        /// <param name="toMessageMenu">True to add to the message menu, false to add to the chat menu</param>
        /// <param name="item">The item to add</param>
        /// <param name="setFunc">Optional function called when the value of the item is changed</param>
        /// <param name="parent">Optional parent item (that must already have been added)</param>
        /// <returns>False if an item with the same id was already added</returns>
        bool AddToMenu(bool toMessageMenu, Chat.ChatMenuItem item, SetVarDel setFunc = null, Chat.ChatMenuItem parent = null);

        /// <summary>
        /// Set the value of a menu item (calls the function supplied when the item was added)
        /// </summary>
        /// <param name="c">The chat controller</param>
        /// <param name="providerChatId">The id of the chat</param>
        /// <param name="scope">The scope of the change</param>
        /// <param name="session">The session of the user</param>
        /// <param name="messageId">The id of the message the change applies to (for message menus)</param>
        /// <param name="key">The id of the menu item</param>
        /// <param name="value">The new value</param>
        /// <returns>True if the value was accepted</returns>
        Task<bool> SetValue(Chat.IChatController c, String providerChatId, Chat.ChatScopes scope, HttpSession session, long messageId, String key, String value);

        /// <summary>
        /// Get the menu items that the user of a session may use
        /// </summary>
        /// <param name="session">The session of the user</param>
        /// <param name="isMessage">True to get the message menu, false to get the chat menu</param>
        /// <param name="exclude">Optional ids of items to exclude</param>
        /// <returns>The menu items (with children), filtered by the auth of the user</returns>
        Chat.ChatMenuItem[] GetMenu(HttpSession session, bool isMessage, IReadOnlySet<String> exclude = null);

        /// <summary>
        /// How the users of the chat may change its model and reasoning effort (items in the chat menu), null (the default) if they can't
        /// </summary>
        AiChatModelOptions ModelOptions { get; set; }

        /// <summary>
        /// Urls of JavaScript files that extend the chat client of this chat in addition to the one of all AI chats (ai/ai_chat.js), relative to the
        /// chat page, null for none. They register the functions of menu items (<see cref="Chat.ChatMenuItem.Action"/>), see <see cref="Chat.ChatJoinResponse.Scripts"/>.
        /// </summary>
        String[] Scripts { get; set; }

        /// <summary>
        /// Get what the messages that the model got contain: another model can only continue the conversation if it understands all of it
        /// </summary>
        /// <returns>The kinds of content, <see cref="AiMessageUsageFlags.None"/> if the conversation is empty</returns>
        AiMessageUsageFlags GetMessageUsageFlags();

        #endregion//Menu

        #region Appearance

        /// <summary>
        /// True if this is a private chat (user only)
        /// </summary>
        bool IsPrivate { get; }

        /// <summary>
        /// Name used for AI response messages
        /// </summary>
        String AgentName { get; set; }

        /// <summary>
        /// The name of the memory that the AI of this chat builds up over all its tasks (<see cref="AiAgentMemory"/>: general knowledge of its work, shared by all users; letters, digits, '.', '-' and '_'),
        /// null for none. Setting it gives the chat the tools AgentAddMemory, AgentSetMemory, AgentGetMemory and AgentRemoveMemory, and lists the entries in its system prompt.
        /// </summary>
        String AgentMemoryName { get; set; }

        /// <summary>
        /// The name of the memory of an agent that this chat creates and that got none from its template or its own set up (ex: the generic agent of the AI service), null for none.
        /// The agents have it too: it holds for the agents that they create.
        /// </summary>
        Func<AiAgentTemplate, String> AgentMemoryFor { get; set; }

        /// <summary>
        /// Name used for the AI when speaking (updated from AgentName when that is changed)
        /// </summary>
        String AgentSpeechName { get; set; }

        /// <summary>
        /// Name used for error messages
        /// </summary>
        String ErrorName { get; set; }

        /// <summary>
        /// Url to image used for AI response messages
        /// </summary>
        String AgentImageUrl { get; set; }

        /// <summary>
        /// Url to image used for error messages
        /// </summary>
        String ErrorImageUrl { get; set; }

        /// <summary>
        /// Url to image used for debug messages
        /// </summary>
        String DebugImageUrl { get; set; }

        /// <summary>
        /// If true, speech should be enabled by default
        /// </summary>
        bool EnableSpeechByDefault { get; set; }

        /// <summary>
        /// If true, the user may input markdown text (client is allowed to send the message with the MarkDown format).
        /// </summary>
        bool AllowUserMarkDown { get; set; }

        /// <summary>
        /// Allow storing files and links on the server (requires a UserStore).
        /// </summary>
        bool AllowStore { get; set; }

        /// <summary>
        /// If true, the server supports message translation (to the users language)
        /// </summary>
        bool CanTranslate { get; set; }

        /// <summary>
        /// If true, enable the menu option to show a user profile
        /// </summary>
        bool CanShowProfile { get; set; }

        /// <summary>
        /// If true a user may upload files
        /// </summary>
        bool CanUpload { get; set; }

        /// <summary>
        /// The image to use when the AI is working
        /// </summary>
        String WorkingImageUrl { get; set; }

        /// <summary>
        /// The names that are spoken by the speech engine, "{0}" is replaced with the AgentSpeechName
        /// </summary>
        String[] SpeechNames { get; set; }

        /// <summary>
        /// The voices available for speech
        /// </summary>
        Chat.ChatVoice[] Voices { get; set; }

        #endregion//Appearance

        #region Chat

        /// <summary>
        /// The function used to get the system prompt
        /// </summary>
        Func<HttpSession, String> GetSystemPrompt { get; set; }

        /// <summary>
        /// The function used to format a user message.
        /// Parameters are: session, user name, the message (with the list of the attachments that aren't images after its text).
        /// </summary>
        Func<HttpSession, String, String, String> FormatUserMessage { get; set; }

        /// <summary>
        /// Lock held while a query is run in the chat (only one query at a time)
        /// </summary>
        AsyncLock ChatQueryLock { get; }

        /// <summary>
        /// If true, tool call messages should be removed from the history when done (not currently read by the library)
        /// </summary>
        bool AutoRemoveToolCalls { get; set; }

        /// <summary>
        /// If true, the text of the user messages is minimized before it is sent to the model (<see cref="AiTools.MinimizePrompt(string)"/>), the chat shows what the user wrote.
        /// Defaults to the service's <see cref="AiServiceParams.OptimizePrompt"/>, unless the session was created with another value.
        /// </summary>
        bool OptimizePrompt { get; set; }

        /// <summary>
        /// The text of a user message as it is sent to the model: minimized when <see cref="OptimizePrompt"/> is set
        /// </summary>
        /// <param name="text">The text the user wrote</param>
        /// <returns>The text to send</returns>
        String UserText(String text);

        /// <summary>
        /// The auth required to join the chat
        /// </summary>
        IReadOnlyList<String> JoinAuth { get; }

        /// <summary>
        /// The auth required to clear the chat
        /// </summary>
        IReadOnlyList<String> ClearAuth { get; }

        /// <summary>
        /// Stop the running turn (the answer to a user message), if any: its request to the AI is aborted and no more tools are started
        /// (a tool that runs finishes first)
        /// </summary>
        void CancelTurn();

        /// <summary>
        /// The cancellation of the running turn, <see cref="System.Threading.CancellationToken.None"/> when none runs
        /// </summary>
        CancellationToken TurnCancel { get; }

        /// <summary>
        /// The messages of the chat, in order
        /// </summary>
        List<Chat.ChatMessage> Messages { get; }

        /// <summary>
        /// The messages of the chat by message id
        /// </summary>
        Dictionary<long, Chat.ChatMessage> MessageLookup { get; }

        /// <summary>
        /// The current (last used) message id
        /// </summary>
        long MsgId { get; }

        /// <summary>
        /// Allocate a new message id
        /// </summary>
        /// <returns>The new message id</returns>
        long NextMsgId();

        /// <summary>
        /// Clear the conversation history sent to the API
        /// </summary>
        void ClearApiMessages();

        /// <summary>
        /// Add a user message to the conversation and get the AI response (tools are executed as needed).
        /// </summary>
        /// <param name="text">The user message</param>
        /// <param name="request">The request</param>
        /// <param name="debug">An optional obejct used to track tool calls etc</param>
        /// <param name="from">Optional name of the user</param>
        /// <param name="onUsage">An optional function to call when token in/out usage is changed</param>
        /// <param name="cancel">Stops the response (as does <see cref="CancelTurn"/> while a turn runs): the request to the AI is aborted, no more tools are started
        /// (a tool that runs finishes first), and an <see cref="OperationCanceledException"/> is thrown</param>
        /// <returns>The AI response</returns>
        Task<String> Complete(String text, HttpServerRequest request, AiDebugMessage debug = null, String from = null, Func<String, long, long, Task> onUsage = null, CancellationToken cancel = default);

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
        /// <param name="cancel">Stops the response (as does <see cref="CancelTurn"/> while a turn runs): the request to the AI is aborted, no more tools are started
        /// (a tool that runs finishes first), and an <see cref="OperationCanceledException"/> is thrown</param>
        /// <returns>null if successful, else an error message</returns>
        Task<String> CompleteUpdate(String text,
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
            );

        #endregion//Chat

        #region Agents

        /// <summary>
        /// Add an agent template that this chat can create agents from (with the agent tools, <see cref="AiServiceBase.AddTool_AddAgentSupport"/>),
        /// in addition to the templates of its AI service (<see cref="AiServiceBase.AddAgentTemplate{T}"/>; a template of the chat replaces one of the
        /// service with the same id)
        /// </summary>
        /// <typeparam name="T">The agent type, created for each agent</typeparam>
        /// <param name="template">The template (copied)</param>
        /// <param name="agentMemoryName">The name of the memory that the agents of this template build up over their tasks (<see cref="AiAgentTemplate.AgentMemoryName"/>), null for the one of the
        /// template</param>
        /// <returns>False if the chat has a template with the same id</returns>
        bool AddAgentTemplate<T>(AiAgentTemplate template, String agentMemoryName = null) where T : BaseAiAgent, new();

        /// <summary>
        /// Add a validator that checks the documents of this chat and of the agents it creates (the document tools: CreateDocument, UpdateDocument),
        /// ex: a <see cref="JsonSchemaValidator"/> for the json files an agent makes. It runs with the validators of the service manager, or instead
        /// of them.
        /// </summary>
        /// <param name="validator">The validator</param>
        /// <param name="namePattern">The file names it checks, a wild card pattern (* any text, ? one char, case is ignored, ex: "*.level.json"),
        /// null for every file with one of the validator's extensions</param>
        /// <param name="replace">True to check the files it matches without the validators of the service manager (only with the validators of
        /// the chat)</param>
        void AddValidator(IValidator validator, String namePattern = null, bool replace = false);

        /// <summary>
        /// Remove a validator that was added with <see cref="AddValidator"/>
        /// </summary>
        /// <param name="validator">The validator</param>
        /// <returns>True if it was removed</returns>
        bool RemoveValidator(IValidator validator);

        /// <summary>
        /// Let the application handle the documents that the document tools of this chat (and of its agents) create with a matching name: their
        /// checks, how a new one is kept, and a notification of every change (ex: a page that shows the scripts the AI edits). The latest added
        /// type whose pattern matches wins, this chat's before the types of the chats it is an agent of.
        /// </summary>
        /// <param name="namePattern">A wild card pattern of the file names (* any text, ? one char, case is ignored), ex: "*.paint.json"</param>
        /// <param name="type">The type</param>
        void AddDocumentType(String namePattern, AiDocumentType type);

        /// <summary>
        /// Remove a document type that was added with <see cref="AddDocumentType"/> (documents that have it keep it)
        /// </summary>
        /// <param name="type">The type</param>
        /// <returns>True if it was removed</returns>
        bool RemoveDocumentType(AiDocumentType type);

        /// <summary>
        /// Remove the agent templates of an agent type from this chat: its own ones, and the AI service's ones are hidden from it (open agents
        /// stay open). Ex: <c>RemoveAgentTemplate&lt;GenericAgent&gt;()</c> opts out of the generic agent.
        /// </summary>
        /// <typeparam name="T">The agent type</typeparam>
        /// <returns>True if a template was removed or hidden</returns>
        bool RemoveAgentTemplate<T>() where T : BaseAiAgent, new();

        /// <summary>
        /// Remove an agent template from this chat: its own one, and the AI service's one is hidden from it (open agents stay open).
        /// Ex: <c>RemoveAgentTemplate("generic")</c> opts out of the generic agent.
        /// </summary>
        /// <param name="id">The template id</param>
        /// <returns>True if a template was removed or hidden</returns>
        bool RemoveAgentTemplate(String id);

        /// <summary>
        /// Close the agents that this chat created (and their agents), done when the chat is cleared, removed or disposed
        /// </summary>
        void CloseAgents();

        /// <summary>
        /// Stop the running queries of the agents that this chat created (and of their agents), done when the running answer of the chat is stopped
        /// </summary>
        void StopAgents();

        #endregion//Agents

        #region Internal

        internal void InvokeOnUserMessageBegin(String body, HttpServerRequest request);

        internal void InvokeAiResponseCompleted(String body, HttpServerRequest request);

        internal void InvokeCleared(HttpServerRequest request);

        internal IDisposable BeginTurn();

        internal bool QueueOrStartAnswer(AiPendingUserMessage message);

        internal void BeginAnswerTurn(Object owner, Action<IReadOnlyList<AiPendingUserMessage>, String, String> taken);

        internal void EndAnswerTurn();

        internal void DropPendingInput();

        internal ConcurrentDictionary<String, AiCommand> Commands { get; }

        internal Task<String> BuildSystemPrompt(HttpSession s);

        /// <summary>
        /// Write the tools and messages (including the system prompt) as json properties (the containing object is written by the caller).
        /// </summary>
        internal void WriteConversation(Utf8JsonWriter writer);

        internal void SetProperty<T>(String key, T value);

        internal bool TryGetProperty<T>(String key, out T value);

        internal bool TryRemoveProperty<T>(String key, out T value);

        #endregion//Internal
    }

}
