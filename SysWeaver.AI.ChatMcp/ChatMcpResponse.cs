using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// The response of <see cref="ChatMcpService.Complete"/>
    /// </summary>
    public sealed class ChatMcpResponse
    {
        /// <summary>
        /// Null if the request succeeded, else a description of the error
        /// </summary>
        public String ErrorText;

        /// <summary>
        /// The text response of the model
        /// </summary>
        public String Response;

        /// <summary>
        /// Files created by the model, null if none (the completions of the current AI services return text only)
        /// </summary>
        public MemoryFile[] Files;
    }
}
