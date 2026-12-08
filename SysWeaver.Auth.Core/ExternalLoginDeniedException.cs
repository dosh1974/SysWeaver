using System;

namespace SysWeaver.Auth
{
    /// <summary>
    /// Thrown by <see cref="AuthorizerBase.CompleteExternalLogin"/> when the provider signed in the user, but the user may not sign in here
    /// (ex: the user have none of the allowed roles, or the account is disabled).
    /// The sign in page then tells the user that the account isn't allowed (error "denied") instead of "Sign in failed, please try again".
    /// The message is only logged, never shown to the user.
    /// </summary>
    public sealed class ExternalLoginDeniedException : Exception
    {
        /// <summary>
        /// Create the exception.
        /// </summary>
        /// <param name="message">Why the user can't sign in (only logged)</param>
        public ExternalLoginDeniedException(String message) : base(message)
        {
        }
    }
}
