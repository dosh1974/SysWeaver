using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SysWeaver.Auth;

namespace SysWeaver.Net
{
    public abstract partial class HttpServerBase
    {
        #region External login (see ExternalLogin)

        /// <summary>
        /// The path (relative to the site root) of the callback of external logins, the provider redirects the browser here when done (see <see cref="ExternalLogin"/>).
        /// </summary>
        public const String ExternalLoginCallbackPath = "auth/external";

        /// <summary>
        /// The page (relative to the callback) that ends an external login that was opened in a pop up window or an iframe (or a failed one), it tells the sign in page
        /// (and a pop up closes itself). Served by the auth service (SysWeaver.MicroService.Auth).
        /// </summary>
        const String ExternalLoginDonePage = "ExternalLoginDone.html";

        static readonly HttpApiAudit ExternalLoginAudit = new HttpApiAudit(ExternalLoginCallbackPath, "auth");

        /// <summary>
        /// Take (and remove, it's one time use) a pending external login from the session that started it, so the state of another browser (or a guessed one) is useless.
        /// </summary>
        /// <param name="session">The session</param>
        /// <param name="state">The state</param>
        /// <returns>The pending login, null if there is none</returns>
        public static ExternalLoginPending TakeExternalLogin(HttpSession session, String state)
        {
            if ((session == null) || String.IsNullOrEmpty(state) || (state.Length > 256))
                return null;
            session.TryRemove(ExternalLoginPending.SessionKey(state), out ExternalLoginPending pending);
            return pending;
        }

        /// <summary>
        /// Complete an external login (taken with <see cref="TakeExternalLogin"/>): the provider redirected to the callback url, or (embedded) posted a message to the sign in page.
        /// On success the user is signed in on the session.
        /// </summary>
        /// <param name="data">The request</param>
        /// <param name="session">The session</param>
        /// <param name="pending">The pending login, null if none was found</param>
        /// <param name="query">The values from the provider (the query parameters of the callback, or the values of the message)</param>
        /// <returns>Null if signed in (or a user was already signed in), else the error: "unknown_state", "expired", "cancelled", "provider", "denied" (signed in at the provider, but not allowed here, see <see cref="ExternalLoginDeniedException"/>) or "failed"</returns>
        public async Task<String> CompleteExternalLogin(HttpServerRequest data, HttpSession session, ExternalLoginPending pending, IReadOnlyDictionary<String, String> query)
        {
            if (pending == null)
            {
                //  An unknown, used or guessed state, or a session cookie that wasn't sent (SameSite=Strict, or another browser)
                Msg?.AddMessage("External login failed: the state is unknown (used, guessed, or the session cookie wasn't sent)", MessageLevels.Debug);
                return "unknown_state";
            }
            if (pending.HasExpired)
            {
                Msg?.AddMessage(String.Concat("External login ", pending.Name, " failed: it took too long (expired)"), MessageLevels.Debug);
                return "expired";
            }
            //  Signed in meanwhile (ex: in another window), nothing to do
            if (session.Auth != null)
                return null;
            //  (a message may carry a state, it must be this one)
            if (query.TryGetValue("state", out var qs) && !String.IsNullOrEmpty(qs) && !String.Equals(qs, pending.State, StringComparison.Ordinal))
            {
                Msg?.AddMessage(String.Concat("External login ", pending.Name, " failed: the provider returned another state"), MessageLevels.Debug);
                return "unknown_state";
            }
            if (query.TryGetValue("error", out var providerError) && !String.IsNullOrEmpty(providerError))
            {
                //  The provider refused or the user cancelled (OAuth 2.0 error response)
                Msg?.AddMessage(String.Concat("External login ", pending.Name, " failed at the provider: ", providerError.SecureStart(64)), MessageLevels.Debug);
                return providerError == "access_denied" ? "cancelled" : "provider";
            }
            var audit = Audit;
            var track = audit != null;
            var trackId = track ? ApiAudit.GetId() : 0;
            var api = ExternalLoginAudit;
            try
            {
                if (track)
                    audit.OnApiBegin(trackId, data, api, pending.Name);
                var user = await Auth.CompleteExternalLogin(pending, query).ConfigureAwait(false);
                if (user == null)
                {
                    await IntrusionError(data, 401).ConfigureAwait(false);
                    audit?.OnApiException(trackId, data, api, new Exception("External login failed"));
                    return "failed";
                }
                session.SetAuth(user);
                await data.Server.RunOnLogin(session, data).ConfigureAwait(false);
                if (track)
                    audit.OnApiEnd(trackId, data, api, user.Username);
                return null;
            }
            catch (ExternalLoginDeniedException ex)
            {
                //  Signed in at the provider, but not allowed here (not an error of the system)
                Msg?.AddMessage(String.Concat("External login ", pending.Name, " denied: ", ex.Message), MessageLevels.Info);
                audit?.OnApiException(trackId, data, api, ex);
                return "denied";
            }
            catch (Exception ex)
            {
                Msg?.AddMessage(String.Concat("External login ", pending.Name, " failed: ", ex.Message), MessageLevels.Warning);
                audit?.OnApiException(trackId, data, api, ex);
                return "failed";
            }
        }

        /// <summary>
        /// The callback of an external login: the provider redirected the browser here (with a "state" query parameter).
        /// A pop up or embedded login (and any failure) continues on <see cref="ExternalLoginDonePage"/>, a successful redirect login goes to the page it came from.
        /// Note: the session cookie must be sent on the top level navigation from the provider's site, so the cookie can't use SameSite=Strict
        /// (see <see cref="HttpServerBaseParams.CookieSameSite"/>, the default Lax works).
        /// </summary>
        async ValueTask HandleExternalLogin(HttpServerRequest data, HttpSession session)
        {
            var qp = data.QueryParameters;
            var query = new Dictionary<String, String>(StringComparer.Ordinal);
            foreach (var k in qp.AllKeys)
                if (k != null)
                    query[k] = qp[k];
            query.TryGetValue("state", out var state);
            var pending = TakeExternalLogin(session, state);
            var error = await CompleteExternalLogin(data, session, pending, query).ConfigureAwait(false);
            String location;
            if ((error == null) && pending.InWindow)
                location = pending.ReturnUrl;
            else
            {
                //  (relative to the callback url, auth/external => auth/ExternalLoginDone.html)
                location = String.Concat(ExternalLoginDonePage, "?r=", error ?? "ok");
                if (pending != null)
                {
                    location = String.Concat(location, "&s=", Uri.EscapeDataString(pending.State));
                    if (pending.InWindow)
                        location = String.Concat(location, "&u=", Uri.EscapeDataString(pending.ReturnUrl));
                }
            }
            data.SetResHeader("Cache-Control", "no-store");
            data.SetResHeader("Location", location);
            data.SetResStatusCode(302);
        }

        #endregion//External login

    }
}
