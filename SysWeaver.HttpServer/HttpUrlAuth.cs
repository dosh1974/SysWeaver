using System;
using System.Collections.Generic;

namespace SysWeaver.Net
{
    /// <summary>
    /// What a session needs to use a url (<see cref="HttpServerBase.GetUrlAuth(string)"/>)
    /// </summary>
    /// <param name="Found">True if a handler serves the url</param>
    /// <param name="Auth">The tokens a session needs, any of them is enough (null: none, empty: any signed in user)</param>
    public readonly record struct HttpUrlAuth(bool Found, IReadOnlyList<String> Auth)
    {
        /// <summary>
        /// True if a handler serves the url and the tokens allow it
        /// </summary>
        /// <param name="session">The session (null: nobody is signed in)</param>
        /// <returns>True if the session may use the url</returns>
        public bool IsAllowed(HttpSession session)
            => Found && ((Auth == null) || ((session != null) && session.IsValid(Auth)));
    }
}
