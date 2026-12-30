using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// Parameters of <see cref="McpAiService"/>: an AI service without a language model of its own, an external AI agent (ex: Claude Code) connected
    /// over MCP is the model
    /// </summary>
    public sealed class McpAiParams : AiServiceParams
    {
        /// <summary>
        /// Create the parameters: the model is "mcp", the chat name "AiMcp" (the other AI services use "Ai"), no web search (the provider of a search would be another AI service)
        /// </summary>
        public McpAiParams()
        {
            DefaultChatModel = McpAiService.ModelId;
            ChatName = "AiMcp";
            WebSearch = false;
            //  (the agent reads the users' messages as they are)
            OptimizePrompt = false;
        }

        /// <summary>
        /// The instance name of the McpService that serves the users' MCP servers, null for any
        /// </summary>
        public String McpInstance;

        /// <summary>
        /// The roles that may start an MCP server for their chats (comma separated, any of them), "" for any logged in user.
        /// The external agent gets everything that the user's chats see, and the chats' tools run as the user (never with more rights than the user has).
        /// </summary>
        public String McpAuth = "";

        /// <summary>
        /// The longest time in seconds that a ChatNext or ChatRespond call waits for work before it returns "Idle" (the agent calls again).
        /// MCP clients time out tool calls that take too long: keep it below the client's limit. A call can ask for less, never more.
        /// </summary>
        public int WaitSeconds = 45;

        /// <summary>
        /// A step that was given to the agent and isn't answered after this many seconds is given again by the next ChatNext (ex: the client
        /// timed out the call that took it, so the agent never saw it)
        /// </summary>
        public int RedeliverSeconds = 180;

        /// <summary>
        /// Ask the agent to start a helper (a subagent of its own, in the background) for each agent of the chats and each question of a tool, so that they work in parallel. An agent
        /// that can't do that says so, and gets all steps itself, one at a time. False to never ask.
        /// </summary>
        public bool Helpers = true;

        /// <summary>
        /// Another helper is asked for when one doesn't call this many seconds after it was asked for
        /// </summary>
        public int HelperStartSeconds = 180;

        /// <summary>
        /// Another helper is asked for when one has a step to answer but didn't call for this many seconds. A long answer takes minutes to write (nothing is
        /// called meanwhile): don't make it short.
        /// </summary>
        public int HelperTimeoutSeconds = 600;

        /// <summary>
        /// A helper waits this many seconds for a follow-up question after its session's answer is complete, then it ends (a later question gets a new
        /// helper, with the whole conversation)
        /// </summary>
        public int HelperLingerSeconds = 15;

        /// <summary>
        /// A step fails (the chat shows an error) when no agent has asked for work during this many seconds: no MCP server runs, or no agent
        /// is connected to it
        /// </summary>
        public int NoAgentTimeoutSeconds = 300;

        /// <summary>
        /// A question of a tool (ex: of a critic, a look at a picture) fails after this many seconds without an answer (the tool reports it and the chat goes on): one
        /// lost question mustn't hold up the work for ever. 0 for no limit
        /// </summary>
        public int QuestionTimeoutSeconds = 1800;

        /// <summary>
        /// The most characters of a tool description in a step (longer ones are cut, ChatGetTools gives the whole description)
        /// </summary>
        public int MaxToolDescriptionChars = 600;

        /// <summary>
        /// The most characters of the tool list of a step: a longer list is sent without the tools' parameters (then with shorter descriptions),
        /// ChatGetTools gives them. MCP clients limit the size of a tool result (ex: Claude Code about 25000 tokens by default).
        /// </summary>
        public int MaxStepToolChars = 40000;

        /// <summary>
        /// The most characters of the system prompt and of each message text in a step (and of a part that ChatGetText returns): a longer one is cut, ChatGetText reads the rest
        /// </summary>
        public int MaxMessageChars = 30000;

        /// <summary>
        /// The most files (images and other attachments without an url, ex: the picture that a LookAt tool asks about) that a session keeps for
        /// ChatGetFile, the oldest ones are removed
        /// </summary>
        public int MaxAttachments = 64;
    }
}
