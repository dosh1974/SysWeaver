using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// Parameters for the <see cref="ChatMcpService"/>
    /// </summary>
    public sealed class ChatMcpParams
    {
        /// <summary>
        /// The instance name of the McpService to register the tools with, null or empty for any (the newest)
        /// </summary>
        public String McpInstance;

        /// <summary>
        /// The auth required to use the tools.
        /// Null = open (no auth), empty = any logged in user, else comma separated tokens where at least one is required (ex: "Admin,Ops").
        /// </summary>
        public String Auth = "Service";

        /// <summary>
        /// Number of seconds between updates of the model list (and the model lookup), default 300 (5 minutes).
        /// The list is also updated when an AI service is registered or unregistered.
        /// </summary>
        public int RefreshSeconds = 300;

        /// <summary>
        /// If non-empty, a list of the models that should be available
        /// </summary>
        public String[] ModelWhiteList;

        /// <summary>
        /// If non-empty, a list of the models that must not be included (ignored if ModelWhiteList is non-empty).
        /// </summary>
        public String[] ModelBlackList;

    }
}
