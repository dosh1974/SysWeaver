using System;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The base class of an agent: an AI with its own chat session, created by a chat with the CreateAgent tool from a template
    /// (<see cref="AiServiceBase.AddAgentTemplate{T}"/>, <see cref="IAiChatSession.AddAgentTemplate{T}"/>).
    /// The agent's chat session runs as the user of the chat that created it; the queries of that chat (QueryAgent tool) are posted to it as user
    /// messages, and its answers are what the chat gets back (GetAgentResponse tool).
    /// An agent that implements <see cref="IDisposable"/> is disposed when it is closed: by the CloseAgent tool, or when the chat that created it is
    /// cleared, removed or disposed (before its own chat session is disposed).
    /// </summary>
    public abstract class BaseAiAgent
    {
        /// <inheritdoc />
        public override string ToString() => Id ?? GetType().Name;

        /// <summary>
        /// The id of the agent (unique in the chat that created it), set before <see cref="Init"/> is called
        /// </summary>
        public String Id { get; internal set; }

        /// <summary>
        /// The template that the agent was created from, set before <see cref="Init"/> is called
        /// </summary>
        public AiAgentTemplate Template { get; internal set; }

        /// <summary>
        /// Called once when the agent is created: set up its chat session (the tools it needs, its name etc).
        /// The system prompt comes from <see cref="GetSystemPrompt"/>, which is set as the session's <see cref="AiChatSessionBase.GetSystemPrompt"/> after this.
        /// The session only has the memory tools and the user storage tools, when the creating chat has them (with the same AI memory).
        /// To let the agent create agents of its own, add the agent tools (<see cref="AiServiceBase.AddTool_AddAgentSupport"/>).
        /// </summary>
        /// <param name="template">The template the agent is created from (also in <see cref="Template"/>): a template class of the agent's own
        /// carries what the agent needs from the app (the services it works with, its instructions, more tools)</param>
        /// <param name="service">The AI service of the agent's chat session (the service of the model it uses)</param>
        /// <param name="session">The chat session of the agent</param>
        /// <param name="options">The options of the CreateAgent call (a copy): <see cref="AiAgentOptions.AgentOptions"/> holds the agent specific options
        /// that the template describes, may be null</param>
        /// <returns>True if the agent is ready, false if it can't be created (throw an exception to give the reason to the model)</returns>
        public abstract bool Init(AiAgentTemplate template, AiServiceBase service, AiChatSessionBase session, AiAgentOptions options);

        /// <summary>
        /// The system prompt of the agent: what it is, what it does and how it answers.
        /// It is the <see cref="AiChatSessionBase.GetSystemPrompt"/> of the agent's chat session (set after <see cref="Init"/>, replacing anything set there),
        /// called for every query; the template's <see cref="AiAgentTemplate.Role"/> is put before it (it is an agent: answer with useful tokens only),
        /// the chat adds the memory and REST API sections to it.
        /// </summary>
        /// <param name="session">The http session of the user that created the agent</param>
        /// <returns>The system prompt</returns>
        public abstract String GetSystemPrompt(HttpSession session);
    }
}
