using System;

namespace SysWeaver.BrowserRelay
{
    /// <summary>
    /// The "browser+" marker of an end point: "browser+http://localhost:1234/v1" is the server "http://localhost:1234/v1", reached through
    /// the user's browser (<see cref="BrowserRelayService"/>) instead of from the server.
    /// </summary>
    public static class BrowserRelayUrl
    {
        /// <summary>
        /// The marker in front of the url
        /// </summary>
        public const String Prefix = "browser+";

        /// <summary>
        /// True if the end point has the marker
        /// </summary>
        /// <param name="endPoint">An end point (may be null)</param>
        /// <returns>True if the end point has the marker</returns>
        public static bool IsRelayed(String endPoint) => endPoint?.TrimStart().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ?? false;

        /// <summary>
        /// Split an end point into the url and the marker
        /// </summary>
        /// <param name="endPoint">An end point, ex: "browser+http://localhost:1234/v1" or "https://api.openai.com/v1" (may be null)</param>
        /// <param name="relayed">True if the end point had the marker</param>
        /// <returns>The url without the marker (trimmed), null for a null or empty end point</returns>
        public static String Parse(String endPoint, out bool relayed)
        {
            var e = endPoint?.Trim();
            relayed = false;
            if (String.IsNullOrEmpty(e))
                return null;
            if (!e.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
                return e;
            relayed = true;
            e = e.Substring(Prefix.Length).Trim();
            return e.Length > 0 ? e : null;
        }

        /// <summary>
        /// The url of a relayed end point if it's an absolute http(s) url without user info
        /// </summary>
        /// <param name="url">The url (without the marker)</param>
        /// <param name="uri">The parsed url</param>
        /// <returns>True if it can be relayed</returns>
        public static bool TryGetTarget(String url, out Uri uri) =>
            Uri.TryCreate(url, UriKind.Absolute, out uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && String.IsNullOrEmpty(uri.UserInfo);
    }
}
