using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// What happened to a user message that waited for the running answer of its chat
    /// </summary>
    public enum AiPendingResults
    {
        /// <summary>
        /// The message was dropped (the chat was cleared or disposed)
        /// </summary>
        Dropped,
        /// <summary>
        /// The model got the message during the running answer (with the results of its tool calls)
        /// </summary>
        Delivered,
        /// <summary>
        /// The running answer ended before the model got the message: the sender of the message must answer it (start the next turn)
        /// </summary>
        Answer,
    }

    /// <summary>
    /// A user message that waits for the running answer of its chat, see <see cref="AiChatSessionBase.QueueOrStartAnswer"/>
    /// </summary>
    public sealed class AiPendingUserMessage
    {
        /// <summary>
        /// Create a waiting message
        /// </summary>
        /// <param name="owner">Who sent it: messages are only added to a turn that answers the same owner (the tools run with the auth of that turn's request)</param>
        /// <param name="text">The text as the model gets it (formatted, other attachments listed)</param>
        /// <param name="extraData">The attachments that the model gets as content, null if none</param>
        /// <param name="from">The name of the user</param>
        /// <param name="state">Data of the chat service (how to show the message, the request that answers it etc)</param>
        public AiPendingUserMessage(Object owner, String text, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, String from, Object state)
        {
            Owner = owner;
            Text = text;
            ExtraData = extraData;
            From = from;
            State = state;
        }

        /// <summary>
        /// Who sent the message (ex: the user's guid, or the http session of an anonymous user)
        /// </summary>
        public readonly Object Owner;

        /// <summary>
        /// The text as the model gets it
        /// </summary>
        public readonly String Text;

        /// <summary>
        /// The attachments that the model gets as content, null if none
        /// </summary>
        public readonly IReadOnlyList<ValueTuple<AiContentPart, String>> ExtraData;

        /// <summary>
        /// The name of the user
        /// </summary>
        public readonly String From;

        /// <summary>
        /// Data of the chat service
        /// </summary>
        public readonly Object State;

        readonly TaskCompletionSource<AiPendingResults> InternalResult = new TaskCompletionSource<AiPendingResults>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Completes when the wait is over: the model got the message, the sender must answer it, or it was dropped
        /// </summary>
        public Task<AiPendingResults> Result => InternalResult.Task;

        internal void SetResult(AiPendingResults result) => InternalResult.TrySetResult(result);
    }

    /// <summary>
    /// A user message that the model gets during an answer, see <see cref="AiChatSessionBase.TakeInjectedMessages"/>
    /// </summary>
    /// <param name="Text">The text as the model gets it (starts with <see cref="AiChatSessionBase.InjectedPrefix"/>)</param>
    /// <param name="ExtraData">The attachments that the model gets as content, null if none</param>
    /// <param name="From">The name of the user</param>
    public readonly record struct AiInjectedMessage(String Text, IReadOnlyList<ValueTuple<AiContentPart, String>> ExtraData, String From);
}
