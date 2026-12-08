using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// A request to begin a sign in using an external login provider (see <see cref="AuthManagerService.BeginExternalLogin"/>).
    /// </summary>
    public sealed class ExternalLoginBeginRequest
    {
        /// <summary>
        /// The key of the login (<see cref="ExternalLoginInfo.Key"/>, from <see cref="AuthManagerService.GetExternalLogins"/>)
        /// </summary>
        public String Key;

        /// <summary>
        /// True if the provider page is opened in a pop up window (the pop up ends on auth/ExternalLoginDone.html that tells the opener).
        /// False if this window navigates to the provider, it comes back to <see cref="ReturnUrl"/> when done.
        /// </summary>
        public bool Popup;

        /// <summary>
        /// True if the provider page is shown in an iframe on the sign in page (only for an <see cref="ExternalLoginInfo.Embeddable"/> login, else ignored).
        /// It ends with a message from the provider page (see <see cref="ExternalLoginBeginResult.MessageOrigin"/>), or on auth/ExternalLoginDone.html that tells the parent window.
        /// </summary>
        public bool Embedded;

        /// <summary>
        /// The url (on this site) to go to after a successful sign in when <see cref="Popup"/> and <see cref="Embedded"/> are false, ignored if it's not on this site (the site root is used).
        /// </summary>
        public String ReturnUrl;
    }

    /// <summary>
    /// The result of <see cref="AuthManagerService.BeginExternalLogin"/>.
    /// </summary>
    public sealed class ExternalLoginBeginResult
    {
        /// <summary>
        /// The url of the provider page to open
        /// </summary>
        public String Url;

        /// <summary>
        /// The state of this sign in, auth/ExternalLoginDone.html reports it with the result so the sign in page knows it's the answer to its own request
        /// </summary>
        public String State;

        /// <summary>
        /// Only for an embedded sign in: if set, the provider page reports the result with a message (window.postMessage) from this origin, the sign in page sends the values
        /// of the message to <see cref="AuthManagerService.CompleteExternalLogin"/>. Null if the iframe ends on auth/ExternalLoginDone.html.
        /// </summary>
        public String MessageOrigin;

        /// <summary>
        /// Only with <see cref="MessageOrigin"/>: the "type" of the message that reports the result, null for any message
        /// </summary>
        public String MessageType;
    }

    /// <summary>
    /// A name and a value (of a message from an external login provider, see <see cref="ExternalLoginCompleteRequest"/>).
    /// </summary>
    public sealed class ExternalLoginValue
    {
        /// <summary>
        /// The name (case sensitive)
        /// </summary>
        public String Name;

        /// <summary>
        /// The value
        /// </summary>
        public String Value;
    }

    /// <summary>
    /// A request to complete an embedded sign in that the provider reported with a message (see <see cref="AuthManagerService.CompleteExternalLogin"/>).
    /// </summary>
    public sealed class ExternalLoginCompleteRequest
    {
        /// <summary>
        /// The state of the sign in (<see cref="ExternalLoginBeginResult.State"/>)
        /// </summary>
        public String State;

        /// <summary>
        /// The top level values of the message (strings, numbers and booleans as text)
        /// </summary>
        public ExternalLoginValue[] Values;
    }

    /// <summary>
    /// The result of <see cref="AuthManagerService.CompleteExternalLogin"/>.
    /// </summary>
    public sealed class ExternalLoginCompleteResult
    {
        /// <summary>
        /// True if a user is signed in
        /// </summary>
        public bool Succeeded;

        /// <summary>
        /// Why it failed: "unknown_state", "expired", "cancelled", "provider", "denied" (signed in at the provider, but the account may not sign in here, see ExternalLoginDeniedException) or "failed", null on success
        /// </summary>
        public String Error;
    }


    /// <summary>
    /// The external logins in the user menu: "User/ExternalLogin" is a template, replaced by one item per external login (see <see cref="ExternalLoginMenu"/>).
    /// </summary>
    [WebMenuEmbedded("User", "User/ExternalLogin", "Sign in", "auth/ExternalLogin.html", "Sign in using another site", "IconLogin", 3, null, true, nameof(ExternalLoginMenu))]
    public sealed partial class AuthManagerService
    {
        /// <summary>
        /// Get the ways to sign in using an external login provider (ex: Janus, Google ...), the sign in page shows a button for each of them.
        /// </summary>
        /// <returns>The external logins (empty if there are none)</returns>
        [WebApi]
        [WebApiClientCache(60)]
        [WebApiRequestCache(30)]
        public ExternalLoginInfo[] GetExternalLogins() => Auth.GetExternalLogins();

        /// <summary>
        /// Begin a sign in using an external login provider: returns the url of the provider page to open (in a pop up window, an iframe or this window).
        /// The provider redirects the browser back to "auth/external" when done (or posts a message, see <see cref="ExternalLoginBeginResult.MessageOrigin"/>),
        /// that completes the sign in (see <see cref="ExternalLogin"/>).
        /// Only possible when no user is signed in on the session.
        /// </summary>
        /// <param name="r">The login to use and how it's opened</param>
        /// <param name="context">Context, handled internally</param>
        /// <returns>The url to open, null if the login is unknown or can't be started right now</returns>
        [WebApi]
        [WebApiAudit(AuthTools.AuditGroup)]
        //  The same limits as the other one time token sign ins (each call keeps a pending sign in in the session for a while)
        [WebApiServiceRateLimit(300, 60, 20, 5)]
        [WebApiIpRateLimit(20, 60, 10, 10)]
        public async Task<ExternalLoginBeginResult> BeginExternalLogin(ExternalLoginBeginRequest r, HttpServerRequest context)
        {
            var s = context?.Session;
            if ((s == null) || (r == null))
                return null;
            if (s.Auth != null)
                throw new Exception("A user is already signed in!");
            var server = context.Server;
            var root = server.GetLinkRoot(context);
            if (String.IsNullOrEmpty(root))
                return null;
            var returnUrl = r.ReturnUrl;
            if (r.Popup || r.Embedded || !HttpServerBase.IsLocalRedirectUrl(returnUrl, context.Prefix, server.ExternalRootUri))
                returnUrl = root;
            var callback = root + HttpServerBase.ExternalLoginCallbackPath;
            var p = await Auth.BeginExternalLogin(r.Key, callback, returnUrl, r.Popup, s.Language, r.Embedded).ConfigureAwait(false);
            if (p == null)
                return null;
            s.Set(ExternalLoginPending.SessionKey(p.State), p);
            return new ExternalLoginBeginResult
            {
                Url = p.Url,
                State = p.State,
                MessageOrigin = p.MessageOrigin,
                MessageType = p.MessageType,
            };
        }

        /// <summary>
        /// Complete an embedded sign in that the provider page reported with a message to the sign in page (see <see cref="ExternalLoginBeginResult.MessageOrigin"/>).
        /// The pending sign in is taken from the session that began it (one time use), so the state of another browser is useless.
        /// </summary>
        /// <param name="r">The state and the values of the message</param>
        /// <param name="context">Context, handled internally</param>
        /// <returns>The result</returns>
        [WebApi]
        [WebApiAudit(AuthTools.AuditGroup)]
        [WebApiServiceRateLimit(300, 60, 20, 5)]
        [WebApiIpRateLimit(20, 60, 10, 10)]
        public async Task<ExternalLoginCompleteResult> CompleteExternalLogin(ExternalLoginCompleteRequest r, HttpServerRequest context)
        {
            var s = context?.Session;
            if ((s == null) || (r == null))
                return new ExternalLoginCompleteResult { Error = "failed" };
            var pending = HttpServerBase.TakeExternalLogin(s, r.State);
            //  Only a sign in that was begun to end with a message (the others end on the callback url)
            if ((pending != null) && (pending.MessageOrigin == null))
            {
                Manager.AddMessage(String.Concat("External login ", pending.Name, ": a message completed a sign in that wasn't begun as embedded, ignored"), MessageLevels.Debug);
                pending = null;
            }
            var query = new Dictionary<String, String>(StringComparer.Ordinal);
            var vals = r.Values;
            if (vals != null)
            {
                if (vals.Length > 64)
                    return new ExternalLoginCompleteResult { Error = "failed" };
                foreach (var v in vals)
                    if ((v?.Name != null) && (v.Name.Length <= 128) && ((v.Value?.Length ?? 0) <= 8192))
                        query[v.Name] = v.Value;
            }
            var error = await context.Server.CompleteExternalLogin(context, s, pending, query).ConfigureAwait(false);
            return new ExternalLoginCompleteResult
            {
                Succeeded = error == null,
                Error = error,
            };
        }

        /// <summary>
        /// The user menu: replaces the "User/ExternalLogin" template with one item per external login (only when no user is signed in),
        /// each opens auth/ExternalLogin.html?key=[key]. The name and title are the login's text templates ("Sign in with {0}"), the provider name is
        /// <see cref="WebMenuItem.NameArg"/> (the client fills it in after the translation).
        /// </summary>
        Task<WebMenuItem[]> ExternalLoginMenu(HttpServerRequest context, WebMenuItem item)
        {
            var s = context?.Session;
            if ((s == null) || (s.Auth != null))
                return Task.FromResult<WebMenuItem[]>([]);
            var logins = Auth.GetExternalLogins();
            var ll = logins.Length;
            var items = new WebMenuItem[ll];
            for (int i = 0; i < ll; ++i)
            {
                var l = logins[i];
                items[i] = new WebMenuItem
                {
                    //  (unique among the siblings, no '/')
                    Id = String.Concat(item.Id, '_', i),
                    //  (templates: translated once, the client puts the name in place of {0})
                    Name = l.Text,
                    Title = l.Title ?? l.Text,
                    NameArg = l.Name,
                    IconClass = String.IsNullOrEmpty(l.Icon) ? item.IconClass : l.Icon,
                    Type = item.Type,
                    Data = String.Concat(item.Data, "?key=", Uri.EscapeDataString(l.Key)),
                };
            }
            return Task.FromResult(items);
        }

    }

}
