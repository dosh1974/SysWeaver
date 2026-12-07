using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SysWeaver.Net
{
    /// <summary>
    /// Thrown when an operation requires an <see cref="HttpSession"/> but the request has none.
    /// </summary>
    public sealed class NoSessionException : Exception
    {
        /// <summary>
        /// Create the exception with a fixed message.
        /// </summary>
        public NoSessionException() : base("No session found!?")
        {
        }
    }

    /// <summary>
    /// Thrown when an operation requires a logged in user but the session has no <see cref="SysWeaver.Auth.Authorization"/>.
    /// </summary>
    /// <remarks>
    /// If this is thrown by a module while <see cref="HttpServerBase"/> resolves the request handler, the request is routed through the
    /// normal authentication flow (login redirect, Authorization header / API key, 401) instead of failing.
    /// </remarks>
    public sealed class NoUserLoggedInException : Exception
    {
        /// <summary>
        /// Create the exception with a fixed message.
        /// </summary>
        public NoUserLoggedInException() : base("No user is logged into this session!")
        {
        }
    }

    /// <summary>
    /// Thrown when an operation (such as a login or sign up) requires that no user is logged into the session.
    /// </summary>
    public sealed class UserAlreadyLoggedInException : Exception, IHttpRefusal
    {
        /// <summary>
        /// Create the exception with a fixed message.
        /// </summary>
        public UserAlreadyLoggedInException() : base("You are already signed in: sign out first")
        {
        }

        /// <inheritdoc/>
        public int ResponseCode => 409;
    }

    /// <summary>
    /// Thrown when the current user (or anonymous session) lacks the tokens required to access a resource.
    /// </summary>
    public sealed class UserNotAllowedException : Exception
    {
        /// <summary>
        /// Create the exception with a fixed message.
        /// </summary>
        public UserNotAllowedException() : base("The user is not allowed to access this resource!")
        {
        }
    }

    /// <summary>
    /// Thrown when trying to create a user whose name is already taken.
    /// </summary>
    public sealed class UserAlreadyExistException : Exception, IHttpRefusal
    {
        /// <summary>
        /// Create the exception.
        /// </summary>
        /// <param name="userName">The user name that already exists (quoted in the message)</param>
        public UserAlreadyExistException(String userName) : base("An account " + userName.ToQuoted() + " already exists")
        {
        }

        /// <inheritdoc/>
        public int ResponseCode => 409;
    }

    /// <summary>
    /// Thrown when a referenced user can't be found.
    /// </summary>
    public sealed class UserDoNotExistException : Exception, IHttpRefusal
    {
        /// <summary>
        /// Create the exception.
        /// </summary>
        /// <param name="userName">The user name (or id as text) that wasn't found (quoted in the message)</param>
        public UserDoNotExistException(String userName) : base("No account " + userName.ToQuoted() + " was found")
        {
        }

        /// <inheritdoc/>
        public int ResponseCode => 404;
    }


    /// <summary>
    /// Thrown when a user that was previously known (for example the one logged into a session) has been removed.
    /// </summary>
    public sealed class UserNoLongerExistException : Exception, IHttpRefusal
    {
        /// <summary>
        /// Create the exception.
        /// </summary>
        /// <param name="id">The id of the removed user</param>
        public UserNoLongerExistException(long id) : base("User #" + id + " does not exist anymore!")
        {
        }

        /// <inheritdoc/>
        public int ResponseCode => 410;
    }


    /// <summary>
    /// Thrown when authentication (credentials, token etc) fails.
    /// </summary>
    public sealed class AuthenticationFailedException : Exception, IHttpRefusal
    {
        /// <summary>
        /// Create the exception with a fixed message.
        /// </summary>
        public AuthenticationFailedException() : base("Authentication failed: the password could not be verified, check it and try again")
        {
        }

        /// <inheritdoc/>
        public int ResponseCode => 400;
    }


    /// <summary>
    /// Thrown when the signed in user must confirm who it is (its password or a passkey) before a change that can take over the account
    /// (add / remove a passkey, delete the account), see <see cref="HttpServerBase.ThrowIfNotConfirmed"/>. 428 (Precondition Required).
    /// </summary>
    public sealed class ConfirmRequiredException : Exception, IHttpRefusal
    {
        /// <summary>
        /// The response code (428 Precondition Required), the page asks for the password or a passkey and tries again
        /// </summary>
        public const int Code = 428;

        /// <summary>
        /// Create the exception with a fixed message.
        /// </summary>
        public ConfirmRequiredException() : base("Confirm it is you first: enter your password or use a passkey")
        {
        }

        /// <inheritdoc/>
        public int ResponseCode => Code;
    }


}
