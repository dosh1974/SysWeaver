using System;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    public abstract partial class AiServiceBase
    {
        /// <summary>
        /// Store a file a tool made (an image, an svg, a sound): in the file store of the chat (shared by the chat and all of its agents, it keeps
        /// the file until the root chat is cleared or closed, so the url outlives the agent that made it). Without a file store (a chat outside of
        /// a service manager) in the user storage of the signed in user and attached to the message the tool answers in.
        /// </summary>
        /// <param name="request">The request of the tool call</param>
        /// <param name="filename">The file name</param>
        /// <param name="mime">The mime type</param>
        /// <param name="data">The file's bytes</param>
        /// <returns>The url of the file</returns>
        /// <exception cref="InvalidOperationException">Neither a user storage nor a tool context to attach the file to</exception>
        public async Task<String> StoreAgentFile(HttpServerRequest request, String filename, String mime, ReadOnlyMemory<Byte> data)
        {
            var ctx = request?.Properties != null && request.Properties.TryGetValue(RequestAiToolContext, out var cv) ? cv as IAiToolContext : null;
            var store = ctx?.FileStore;
            if (store != null)
                return await store.AddFile(filename, mime, data, false, CreatedBy(ctx)).ConfigureAwait(false);
            String url = null;
            var us = UserStorage;
            if (us != null && request?.Session?.Auth != null)
                url = await us.StorePrivateFile(request, filename, data).ConfigureAwait(false);
            var tc = request?.Properties != null && request.Properties.TryGetValue(RequestAiToolContext, out var c) ? c as AiToolContext : null;
            var attached = tc?.AddMessageFile(mime, data, filename);
            return url ?? attached ?? throw new InvalidOperationException("The file " + filename.ToQuoted() + " can't be stored: no user storage and no chat");
        }

        /// <summary>
        /// Keep a file a tool made for the user to see (a render, a preview, a delivered file): in a chat that isn't an agent's it's attached to
        /// the message the tool answers in (the user sees it, it stays with the message), in an agent's chat (or without a chat) it's stored in
        /// the file store (the chat that created the agent gets the url). The model isn't sent the file, only its url.
        /// </summary>
        /// <param name="request">The request of the tool call</param>
        /// <param name="filename">The file name</param>
        /// <param name="mime">The mime type</param>
        /// <param name="data">The file's bytes</param>
        /// <returns>The url of the file</returns>
        /// <exception cref="InvalidOperationException">Neither a chat nor a file store</exception>
        public static async Task<String> ShowToolFile(HttpServerRequest request, String filename, String mime, ReadOnlyMemory<Byte> data)
        {
            var ctx = request?.Properties != null && request.Properties.TryGetValue(RequestAiToolContext, out var cv) ? cv as IAiToolContext : null;
            if ((ctx as AiToolContext)?.Session is AiChatSessionBase chat && (chat.ParentChat == null))
                return ctx.AddMessageFile(mime, data, filename);
            var store = ctx?.FileStore;
            if (store != null)
                return await store.AddFile(filename, mime, data, false, CreatedBy(ctx)).ConfigureAwait(false);
            return ctx?.AddMessageFile(mime, data, filename) ?? throw new InvalidOperationException("The file " + filename.ToQuoted() + " can't be kept: the tool isn't called by a chat");
        }
    }
}
