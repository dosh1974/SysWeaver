using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SysWeaver.Auth
{
    public abstract partial class AuthorizerBase
    {
        /// <summary>
        /// The ways to sign in using an external login provider that this authorizer supports (each is shown as a button on the sign in page).
        /// The default is none.
        /// An authorizer that returns any must override <see cref="BeginExternalLogin"/> and <see cref="CompleteExternalLogin"/>.
        /// See <see cref="ExternalLogin"/> for the flow.
        /// </summary>
        public virtual IReadOnlyList<ExternalLogin> ExternalLogins => Array.Empty<ExternalLogin>();

        /// <summary>
        /// Begin a sign in using an external login provider: return the url of the provider page that the browser should open.
        /// The provider must redirect the browser to <see cref="ExternalLoginBegin.CallbackUrl"/> when done, with <see cref="ExternalLoginBegin.State"/>
        /// as a query parameter named "state".
        /// </summary>
        /// <param name="login">One of the logins returned by <see cref="ExternalLogins"/></param>
        /// <param name="begin">The callback url and the state</param>
        /// <returns>The url to open (and optional private data passed to <see cref="CompleteExternalLogin"/>), or null if a sign in can't be started</returns>
        public virtual Task<ExternalLoginStart> BeginExternalLogin(ExternalLogin login, ExternalLoginBegin begin)
            => Task.FromResult<ExternalLoginStart>(null);

        /// <summary>
        /// Complete a sign in using an external login provider (the provider redirected the browser to the callback url).
        /// The state have already been validated (it was created by this server for the same session, and it's only accepted once).
        /// </summary>
        /// <param name="login">The login that was passed to <see cref="BeginExternalLogin"/></param>
        /// <param name="callback">The query parameters of the callback and the private data returned by <see cref="BeginExternalLogin"/></param>
        /// <returns>The authorization, or null if the sign in failed. Throw <see cref="ExternalLoginDeniedException"/> if the provider signed in the user, but the user may not sign in here (ex: a missing role), the user is then told that the account isn't allowed</returns>
        public virtual Task<Authorization> CompleteExternalLogin(ExternalLogin login, ExternalLoginCallback callback) => NoAuth;

    }
}
