using System;

namespace SysWeaver.BrowserRelay
{
    /// <summary>
    /// Parameters of the <see cref="BrowserRelayService"/>
    /// </summary>
    public sealed class BrowserRelayParams
    {
        /// <summary>
        /// A page that hasn't asked for work (Work) for this many seconds is gone: its requests fail and new requests for its user fail at once
        /// (a page asks at least every 25 seconds while it relays).
        /// </summary>
        public int PageTimeoutSeconds = 40;

        /// <summary>
        /// A request that no page picks up within this many seconds fails.
        /// </summary>
        public int PickupTimeoutSeconds = 20;

        /// <summary>
        /// The largest request body that is relayed (bytes).
        /// </summary>
        public int MaxRequestBytes = 32 << 20;

        /// <summary>
        /// The most requests of one user that may be relayed at the same time (queued or running).
        /// </summary>
        public int MaxRequestsPerUser = 32;

        /// <summary>
        /// The request headers that are relayed (case insensitive, a trailing '*' matches a prefix, "*" = all). A browser refuses to send
        /// some headers (Host, Content-Length, Cookie ...), those are never relayed. Every extra header must also be allowed by the target's
        /// CORS (Access-Control-Allow-Headers), so only the headers the AI apis need are relayed by default (SDKs add telemetry headers that
        /// local servers don't allow, ex: Ollama).
        /// </summary>
        public String[] ForwardHeaders =
        [
            "Content-Type",
            "Accept",
            "Authorization",
            "x-api-key",
            "anthropic-*",
            "x-goog-api-key",
            "OpenAI-Organization",
            "OpenAI-Project",
        ];
    }
}
