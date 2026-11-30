namespace SysWeaver.Auth
{
    /// <summary>
    /// The caller of a web api, for services that can't reference the http server (ex: <see cref="SimpleAuthorizer"/>, to log who created an API key).
    /// A web api method may take it as its trailing parameter instead of the http server's request type: the http server passes the request
    /// (which implements this interface), it's not part of the api's input.
    /// </summary>
    public interface IAuthorizedRequest
    {
        /// <summary>
        /// The authorization of the caller (the signed in user or API key of the request's session), null if no one is signed in.
        /// </summary>
        Authorization CallerAuth { get; }

        /// <summary>
        /// Sign in a user on the request's session, as a password sign in does (the session token is rotated and the on login handlers run).
        /// </summary>
        /// <param name="auth">The authorization to give the session</param>
        /// <returns>True when signed in, false if there is no session, someone is already signed in or <paramref name="auth"/> is null</returns>
        System.Threading.Tasks.Task<bool> SignIn(Authorization auth);
    }
}
