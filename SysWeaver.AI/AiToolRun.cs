using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// One call of a tool by a chat's AI or by one of its agents. A chat gets those of all its agents, and of their agents (<see cref="AiChatSessionBase.OnToolRun"/>).
    /// </summary>
    public sealed class AiToolRun
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Agent, " ", Tool, " ", Started.ToString("HH:mm:ss"));

        /// <summary>The kind of agent that called it (<see cref="AiChatSessionBase.AgentName"/>), null for the chat's own AI</summary>
        public String Agent;

        /// <summary>The name of the tool</summary>
        public String Tool;

        /// <summary>What it was called with (json)</summary>
        public String Arguments;

        /// <summary>When it started, UTC</summary>
        public DateTime Started;

        /// <summary>When it ended, UTC; null while it runs</summary>
        public DateTime? Ended;

        /// <summary>What it returned, null while it runs and when it failed</summary>
        public String Result;

        /// <summary>Why it failed, null when it didn't</summary>
        public String Error;
    }

}
