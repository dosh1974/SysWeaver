using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// One query to an agent and its answer, as it was sent: who asked, which agent, the text, the files, what it took. Enough to ask a new agent
    /// of the same kind exactly the same thing again. A chat gets those of all its agents, and of their agents
    /// (<see cref="AiChatSessionBase.OnAgentRun"/>).
    /// </summary>
    public sealed class AiAgentRun
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(ChatId, " #", Turn, ": ", Query);

        /// <summary>The id of the agent, ex: "asset-2"</summary>
        public String AgentId;

        /// <summary>The id of the agent's chat: the ids of the chats above it, then its own</summary>
        public String ChatId;

        /// <summary>1 for an agent of the chat, 2 for an agent of its agent ...</summary>
        public int Depth;

        /// <summary>The id of the agent's template</summary>
        public String TypeId;

        /// <summary>The id of its prompt enhancer, null for none</summary>
        public String Enhancer;

        /// <summary>The agent specific options, null for none</summary>
        public String AgentOptions;

        /// <summary>The AI service that ran it</summary>
        public String Provider;

        /// <summary>The model that ran it</summary>
        public String Model;

        /// <summary>The reasoning effort, null for the model's default</summary>
        public AiReasoning? ReasoningLevel;

        /// <summary>1 for the first query to this agent, 2 for the next (often a correction of the first answer) ...</summary>
        public int Turn;

        /// <summary>The query, word for word</summary>
        public String Query;

        /// <summary>The urls of the files that came with it, null for none</summary>
        public String[] Files;

        /// <summary>When it was sent (UTC)</summary>
        public DateTime Started;

        /// <summary>When it was answered (UTC), null while the agent works</summary>
        public DateTime? Ended;

        /// <summary>The answer, null while the agent works</summary>
        public String Response;

        /// <summary>The input tokens of the agent itself for this query (its own agents have their own runs), the cached ones included</summary>
        public long InputTokens;

        /// <summary>The input tokens that were cached</summary>
        public long CachedInputTokens;

        /// <summary>The output tokens</summary>
        public long OutputTokens;

        /// <summary>The estimated cost in USD, null for a model without a known price</summary>
        public double? Cost;
    }
}
