using System;
using System.Threading;

namespace SysWeaver.AI
{
    /// <summary>
    /// The usage context of an async flow:
    /// <list type="bullet">
    /// <item>Counts the cached input tokens of the requests made in it: a chat begins a scope around a completion, the providers add the
    /// cached input tokens of every response they get (<see cref="AddCached(long)"/>), and the chat reads the count when it reports the usage.
    /// The usage callbacks only carry input and output counts, this carries the cached part of the input next to them.</item>
    /// <item>Names the user that the requests are made for (<see cref="User"/>), shown as the last user of a model in the usage statistics
    /// (<see cref="AiModelUsage"/>). Begin a scope with the user name around calls to an AI service to have it recorded.</item>
    /// </list>
    /// Every request is recorded by the AI service that made it (<see cref="AiServiceBase.Complete"/>, the chat and the query sessions begin
    /// a scope of their own), also one made inside another request (ex: a tool of a chat that asks another model): the cached tokens of a
    /// response go to the innermost scope, the one of the request that got it.
    /// </summary>
    public sealed class AiUsageScope : IDisposable
    {
        /// <summary>
        /// The scope of the current async flow, null if none
        /// </summary>
        static readonly AsyncLocal<AiUsageScope> Current = new AsyncLocal<AiUsageScope>();

        /// <summary>
        /// The scope that was current when this one began (restored when this one is disposed)
        /// </summary>
        readonly AiUsageScope Outer;

        AiUsageScope(AiUsageScope outer, String user, AiChatSessionBase chat = null)
        {
            Outer = outer;
            Chat = chat ?? outer?.Chat;
            User = String.IsNullOrEmpty(user) ? outer?.User : user;
        }

        /// <summary>
        /// The chat that the requests are made for (from the outer scope when not given): their cost is a part of the cost of the chat, null if none
        /// </summary>
        readonly AiChatSessionBase Chat;

        long Cached;

        /// <summary>
        /// The cached input tokens added in this scope so far (they are included in the input token counts)
        /// </summary>
        public long CachedTokens => Interlocked.Read(ref Cached);

        /// <summary>
        /// The name of the user that the requests are made for (from the outer scope when not given), null if unknown
        /// </summary>
        public readonly String User;

        /// <summary>
        /// Begin a scope in the current async flow (dispose it to end it)
        /// </summary>
        /// <param name="user">The name of the user that the requests are made for, null to keep the user of the outer scope</param>
        public static AiUsageScope Begin(String user = null)
        {
            var s = new AiUsageScope(Current.Value, user);
            Current.Value = s;
            return s;
        }

        /// <summary>
        /// Begin the scope of a request whose usage the caller records in <see cref="AiModelUsage"/> (its cached tokens are counted apart from the outer scope's)
        /// </summary>
        /// <param name="user">The name of the user that the requests are made for, null to keep the user of the outer scope</param>
        /// <param name="chat">The chat that the requests are made for, null to keep the chat of the outer scope</param>
        internal static AiUsageScope BeginRecording(String user = null, AiChatSessionBase chat = null)
        {
            var s = new AiUsageScope(Current.Value, user, chat);
            Current.Value = s;
            return s;
        }

        /// <summary>
        /// The name of the user of the current scope, null if unknown
        /// </summary>
        public static String CurrentUser => Current.Value?.User;

        /// <summary>
        /// The chat of the current scope, null if none
        /// </summary>
        internal static AiChatSessionBase CurrentChat => Current.Value?.Chat;

        /// <summary>
        /// Add cached input tokens of a response to the current scope (nothing happens if there is none)
        /// </summary>
        /// <param name="cachedTokens">The number of input tokens that were read from the provider's prompt cache</param>
        public static void AddCached(long cachedTokens)
        {
            if (cachedTokens <= 0)
                return;
            var s = Current.Value;
            if (s != null)
                Interlocked.Add(ref s.Cached, cachedTokens);
        }

        /// <summary>
        /// End the scope (the scope that was current when it began is current again)
        /// </summary>
        public void Dispose()
        {
            if (ReferenceEquals(Current.Value, this))
                Current.Value = Outer;
        }
    }
}
