using System;
using System.Threading.Tasks;
using SysWeaver.Chat;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// An AI service (API agnostic), acts as a chat provider and can create chat and query sessions
    /// </summary>
    public interface IAiService : IChatProvider, IAiToolCache, IPerfMonitored
    {
        /// <summary>
        /// The model used when not supplying a model in a session (can be configured)
        /// </summary>
        String DefaultChatModel { get; }

        /// <summary>
        /// The reasoning effort used when not supplying a reasoning effort in a session (can be configured)
        /// </summary>
        AiReasoning DefaultReasoning { get; }

        /// <summary>
        /// The model used for image generation (text to image) when not supplying a model (can be configured)
        /// </summary>
        String DefaultImageModel { get; }

        /// <summary>
        /// The model used for image editing (image to image) when not supplying a model (can be configured)
        /// </summary>
        String DefaultImageEditModel { get; }

        /// <summary>
        /// Get the large language models (chat / text generation) available from the API (cached, updated at most every 5 minutes)
        /// </summary>
        /// <returns>The available models</returns>
        Task<AiLlmModel[]> GetLlmModels();

        /// <summary>
        /// Get the image generation models available from the API (cached, updated at most every 5 minutes)
        /// </summary>
        /// <returns>The available models</returns>
        Task<AiImageModel[]> GetImageModels();

        /// <summary>
        /// Complete a conversation (stateless, the whole conversation is in the request).
        /// Tools in the request are defined by the caller, tool calls are returned (not executed).
        /// </summary>
        /// <param name="request">The request (its <see cref="AiCompletionRequest.Cancel"/> stops it: the request to the AI is aborted and an <see cref="OperationCanceledException"/> is thrown)</param>
        /// <param name="onText">Optional callback with the accumulated text response whenever it changes (streaming), not all services stream</param>
        /// <returns>The result</returns>
        Task<AiCompletionResult> Complete(AiCompletionRequest request, Func<String, Task> onText = null);

        /// <summary>
        /// True if the service can search the web (<see cref="Search"/>): the provider has a search and allows its model, false for ex: local models
        /// </summary>
        bool CanSearch { get; }

        /// <summary>
        /// Answer a question with what the provider's own web search finds: its model makes the searches, reads the results and answers with its sources.
        /// The tokens and searches are recorded in the usage statistics (<see cref="AiModelUsage"/>).
        /// </summary>
        /// <param name="request">The question</param>
        /// <returns>The answer and its sources</returns>
        /// <exception cref="NotSupportedException">The service can't search (<see cref="CanSearch"/>)</exception>
        Task<AiSearchResult> Search(AiSearchRequest request);

        /// <summary>
        /// Create a chat session (supporting SystemPrompt, tools etc)
        /// </summary>
        /// <param name="isPrivate">If true, this chat is user only</param>
        /// <param name="p">Optional parameters for this session, if null, the default will be used (can be a derived API specific type)</param>
        /// <param name="joinAuth">Optional comma separated list of required auth tokens</param>
        /// <param name="clearAuth">Auth required to clear the chat session</param>
        /// <param name="defaultTools">true to add some default tools for the AI to use</param>
        /// <param name="memory">An optional memory implementation </param>
        /// <param name="optimizePrompt">True to minimize the users' messages sent to the model, false not to, null for the service's <see cref="AiServiceParams.OptimizePrompt"/></param>
        /// <returns>A new chat session</returns>
        IAiChatSession CreateChatSession(bool isPrivate, AiSessionParams p = null, String joinAuth = "", String clearAuth = "Admin", bool defaultTools = true, IAiMemory memory = null, bool? optimizePrompt = null);

        /// <summary>
        /// Create a query session (supporting SystemPrompt, tools etc)
        /// </summary>
        /// <param name="p">Optional parameters for this session, if null, the default will be used (can be a derived API specific type)</param>
        /// <returns>A new query session</returns>
        IAiQuerySession CreateQuerySession(AiSessionParams p = null);

        /// <summary>
        /// Create a query session (supporting SystemPrompt, tools etc)
        /// </summary>
        /// <param name="model">The model to use.</param>
        /// <returns>A new query session</returns>
        IAiQuerySession CreateQuerySession(String model);

        /// <summary>
        /// Add a global chat (accessible to all users that meet the join auth of the chat)
        /// </summary>
        /// <param name="chat">The chat session</param>
        /// <param name="name">The name (id) of the chat</param>
        /// <returns>True if added</returns>
        bool AddChat(IAiChatSession chat, String name);

        /// <summary>
        /// Remove a global chat
        /// </summary>
        /// <param name="name">The name (id) of the chat</param>
        /// <returns>True if removed</returns>
        bool RemoveChat(String name);

        /// <summary>
        /// Add a chat to the http session of a request (only accessible to that http session)
        /// </summary>
        /// <param name="chat">The chat session</param>
        /// <param name="name">The name (id) of the chat</param>
        /// <param name="request">The request</param>
        /// <returns>True if added</returns>
        bool AddChatSession(IAiChatSession chat, String name, HttpServerRequest request);

        /// <summary>
        /// Get a chat from the http session of a request
        /// </summary>
        bool TryGetSession(String name, HttpServerRequest request, out IAiChatSession chat);

        /// <summary>
        /// Remove a chat from the http session of a request
        /// </summary>
        /// <returns>The removed chat or null</returns>
        IAiChatSession RemoveChatSession(String name, HttpServerRequest request);

        /// <summary>
        /// Post a message to a chat (no AI response is generated)
        /// </summary>
        bool SendMessageAs(string providerChatId, HttpServerRequest request, ChatMessageBody message, String from = null, String fromImage = null, String toUserGuid = null);

        /// <summary>
        /// Add a command available to all chat sessions created by this service
        /// </summary>
        void AddCommand(String name, Func<String, IAiChatSession, HttpServerRequest, Task<Chat.ChatMessage>> func, String args, String desc, params String[] auths);

        /// <summary>
        /// Register tools from an instance (tools still have to be added to a session)
        /// </summary>
        void AddTools(IHaveAiTools a);

        /// <summary>
        /// Unregister tools from an instance
        /// </summary>
        void RemoveTools(IHaveAiTools a);

        /// <summary>
        /// Add an agent template that every chat of this service with the agent tools (<see cref="AiServiceBase.AddTool_AddAgentSupport"/>) can
        /// create agents from (a chat's own templates, <see cref="IAiChatSession.AddAgentTemplate{T}"/>, replace the ones here with the same id)
        /// </summary>
        /// <typeparam name="T">The agent type, created for each agent</typeparam>
        /// <param name="template">The template (copied)</param>
        /// <param name="agentMemoryName">The name of the memory that the agents of this template build up over their tasks (<see cref="AiAgentTemplate.AgentMemoryName"/>), null for the one of the
        /// template</param>
        /// <returns>False if a template with the same id exists</returns>
        bool AddAgentTemplate<T>(AiAgentTemplate template, String agentMemoryName = null) where T : BaseAiAgent, new();

        /// <summary>
        /// Remove the agent templates of an agent type (open agents stay open)
        /// </summary>
        /// <typeparam name="T">The agent type</typeparam>
        /// <returns>True if any template was removed</returns>
        bool RemoveAgentTemplate<T>() where T : BaseAiAgent, new();

        /// <summary>
        /// Remove an agent template (open agents stay open)
        /// </summary>
        /// <param name="id">The template id</param>
        /// <returns>True if it was removed</returns>
        bool RemoveAgentTemplate(String id);

        /// <summary>
        /// Callback with usage stats, args are: the request, model, number of input tokens, number of output tokens
        /// </summary>
        event Func<HttpServerRequest, String, long, long, Task> OnUse;

        /// <summary>
        /// Callback with the token use of a chat completion or of a web search that the chat made, with the cached part of the input (raised along with <see cref="OnUse"/>)
        /// </summary>
        event Func<HttpServerRequest, AiTokenUse, Task> OnTokenUse;
    }

}
