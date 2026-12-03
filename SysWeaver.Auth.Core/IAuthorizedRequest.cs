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
        /// The client address of the caller as text (ex: "192.168.1.5", told by a trusted proxy when there is one), null if unknown.
        /// </summary>
        string CallerIp => null;

        /// <summary>
        /// Sign in a user on the request's session, as a password sign in does (the session token is rotated and the on login handlers run).
        /// </summary>
        /// <param name="auth">The authorization to give the session</param>
        /// <returns>True when signed in, false if there is no session, someone is already signed in or <paramref name="auth"/> is null</returns>
        System.Threading.Tasks.Task<bool> SignIn(Authorization auth);

        /// <summary>
        /// The credential id of the passkey the caller signed in with, null if it signed in some other way (or isn't signed in).
        /// </summary>
        string CallerPassKey => null;

        /// <summary>
        /// Sign in a user on the request's session again after its sessions were signed out (ex: it changed its password): as <see cref="SignIn(Authorization)"/>,
        /// and the session keeps that it signed in with a passkey (the roles that need a passkey sign in, the passkey on this device).
        /// </summary>
        /// <param name="auth">The authorization to give the session</param>
        /// <param name="passKey">The passkey the session signed in with (<see cref="CallerPassKey"/> before), null for none</param>
        /// <returns>True when signed in, false if there is no session, someone is already signed in or <paramref name="auth"/> is null</returns>
        System.Threading.Tasks.Task<bool> SignIn(Authorization auth, string passKey) => SignIn(auth);
    }
}
