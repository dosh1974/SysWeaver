using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace SysWeaver.Auth
{

    /// <summary>
    /// An external login as seen by a client (see <see cref="ExternalLogin"/>), returned by <see cref="AuthManager.GetExternalLogins"/>.
    /// </summary>
    public sealed class ExternalLoginInfo
    {
        /// <summary>
        /// The key that identifies the login (and the authorizer that provides it) in <see cref="AuthManager.BeginExternalLogin"/>.
        /// </summary>
        public String Key;

        /// <summary>
        /// The text of the button, ex: "Sign in with {0}", the client replaces {0} with <see cref="Name"/> (after the text is translated)
        /// </summary>
        [AutoTranslate(false)]
        [AutoTranslateContext("This is the text of a button that signs in using another site or account provider, keep it short")]
        [AutoTranslateContext("The placeholder {0} is replaced with the name of the provider (ex: Google), keep {0} exactly as is")]
        [AutoTranslateContext("The tool tip of the button is: \"{0}\"", nameof(Title))]
        public String Text;

        /// <summary>
        /// The tool tip of the button (optional), ex: "Sign in using your {0} account", the client replaces {0} with <see cref="Name"/> (after the text is translated)
        /// </summary>
        [AutoTranslate(false)]
        [AutoTranslateContext("This is the tool tip of a button that signs in using another site or account provider")]
        [AutoTranslateContext("The placeholder {0} is replaced with the name of the provider (ex: Google), keep {0} exactly as is")]
        [AutoTranslateContext("The text of the button is: \"{0}\"", nameof(Text))]
        public String Title;

        /// <summary>
        /// The name of the provider (ex: "Google"), put in place of {0} in <see cref="Text"/> and <see cref="Title"/> by the client. Never translated.
        /// </summary>
        public String Name;

        /// <summary>
        /// The icon of the button: a SysWeaver icon class (ex: "IconUser") or an url relative to the site root (ex: "icons/key.svg")
        /// </summary>
        public String Icon;

        /// <summary>
        /// If true, an <see cref="Icon"/> that is an url is shown in it's own colors, else it's colored by the theme (see <see cref="ExternalLogin.IconAsIs"/>)
        /// </summary>
        public bool IconAsIs;

        /// <summary>
        /// True to open the provider in a pop up window, else the window navigates to the provider
        /// </summary>
        public bool Popup;

        /// <summary>
        /// The width of the pop up window (in css pixels)
        /// </summary>
        public int PopupWidth;

        /// <summary>
        /// The height of the pop up window (in css pixels)
        /// </summary>
        public int PopupHeight;

        /// <summary>
        /// If true, a page that supports it may show this as the main way to sign in
        /// </summary>
        public bool Preferred;

        /// <summary>
        /// If true, the provider page is shown in an iframe in a dialog (<see cref="ExternalLogin.Embeddable"/>), <see cref="Popup"/> is ignored
        /// </summary>
        public bool Embeddable;
    }

    /// <summary>
    /// A started external login, kept in the session (never sent to the client) until the provider redirects back to the callback url.
    /// </summary>
    public sealed class ExternalLoginPending
    {
        internal ExternalLoginPending(AuthorizerBase auth, ExternalLogin login, String state, String callbackUrl, String returnUrl, bool popup, bool embedded, ExternalLoginStart start, long expires)
        {
            Auth = auth;
            Login = login;
            State = state;
            CallbackUrl = callbackUrl;
            ReturnUrl = returnUrl;
            Popup = popup;
            Embedded = embedded;
            PrivateData = start.PrivateData;
            Url = start.Url;
            if (embedded)
            {
                MessageOrigin = start.MessageOrigin;
                MessageType = start.MessageType;
            }
            Expires = expires;
        }

        /// <summary>
        /// The key to use to store a pending login in a session.
        /// </summary>
        /// <param name="state">The state</param>
        /// <returns>The key</returns>
        public static String SessionKey(String state) => "SysWeaver.ExternalLogin:" + state;

        internal readonly AuthorizerBase Auth;
        internal readonly ExternalLogin Login;
        internal readonly String PrivateData;

        /// <summary>
        /// The one time state (a random value)
        /// </summary>
        public readonly String State;

        /// <summary>
        /// The absolute callback url
        /// </summary>
        public readonly String CallbackUrl;

        /// <summary>
        /// The (local) url to go to when done (only used when <see cref="InWindow"/> is true)
        /// </summary>
        public readonly String ReturnUrl;

        /// <summary>
        /// True if the provider was opened in a pop up window
        /// </summary>
        public readonly bool Popup;

        /// <summary>
        /// True if the provider page is shown in an iframe on the sign in page
        /// </summary>
        public readonly bool Embedded;

        /// <summary>
        /// True if the sign in page navigated to the provider (no pop up, not embedded), it comes back to <see cref="ReturnUrl"/>
        /// </summary>
        public bool InWindow => !(Popup || Embedded);

        /// <summary>
        /// The origin of the provider page that reports the result with a message to the sign in page (<see cref="ExternalLoginStart.MessageOrigin"/>), null if it redirects to the callback url
        /// </summary>
        public readonly String MessageOrigin;

        /// <summary>
        /// The type of the message that reports the result (<see cref="ExternalLoginStart.MessageType"/>), null for any
        /// </summary>
        public readonly String MessageType;

        /// <summary>
        /// When the pending login expires (Environment.TickCount64)
        /// </summary>
        public readonly long Expires;

        /// <summary>
        /// The url of the provider page to open
        /// </summary>
        public readonly String Url;

        /// <summary>
        /// True if the pending login has expired
        /// </summary>
        public bool HasExpired => Environment.TickCount64 > Expires;

        /// <summary>
        /// Name of the authorizer and the login, for logging
        /// </summary>
        public String Name => String.Concat(Auth.Name, '/', Login.Id);
    }


    public sealed partial class AuthManager
    {
        /// <summary>
        /// The time a started external login is valid (the user must complete the sign in at the provider within this time)
        /// </summary>
        public const int ExternalLoginTimeoutMs = 15 * 60 * 1000;

        static String ExternalKey(AuthorizerBase auth, ExternalLogin login) => String.Concat(auth.GuidPrefix, '/', login.Id);

        /// <summary>
        /// Get all external logins (from all authorizers, in authorizer priority order, then by <see cref="ExternalLogin.Order"/>).
        /// </summary>
        /// <returns>The external logins</returns>
        public ExternalLoginInfo[] GetExternalLogins()
        {
            int ai = 0;
            List<Tuple<int, int, ExternalLoginInfo>> sorted = null;
            foreach (var a in OrderdAuths)
            {
                ++ai;
                var logins = a.ExternalLogins;
                if ((logins == null) || (logins.Count <= 0))
                    continue;
                sorted ??= new();
                foreach (var l in logins)
                    sorted.Add(Tuple.Create(l.Order, ai, new ExternalLoginInfo
                    {
                        Key = ExternalKey(a, l),
                        Text = l.Text,
                        Title = l.Title,
                        Name = l.Name,
                        Icon = l.Icon,
                        IconAsIs = l.IconAsIs,
                        Popup = l.Mode == ExternalLoginModes.Popup,
                        PopupWidth = l.PopupWidth,
                        PopupHeight = l.PopupHeight,
                        Preferred = l.Preferred,
                        Embeddable = l.Embeddable,
                    }));
            }
            if (sorted == null)
                return [];
            return sorted.OrderBy(x => x.Item1).ThenBy(x => x.Item2).Select(x => x.Item3).ToArray();
        }

        /// <summary>
        /// Begin an external login.
        /// The caller must store the returned pending login in the session (using <see cref="ExternalLoginPending.SessionKey"/>) and open <see cref="ExternalLoginPending.Url"/>.
        /// </summary>
        /// <param name="key">The <see cref="ExternalLoginInfo.Key"/> of the login</param>
        /// <param name="callbackUrl">The absolute callback url (no query string)</param>
        /// <param name="returnUrl">The (local) url to go to when done (only used when <paramref name="popup"/> and <paramref name="embedded"/> are false)</param>
        /// <param name="popup">True if the provider page is opened in a pop up window</param>
        /// <param name="language">The language of the user, null if unknown</param>
        /// <param name="embedded">True if the provider page is shown in an iframe on the sign in page (ignored if the login isn't <see cref="ExternalLogin.Embeddable"/>)</param>
        /// <returns>The pending login, null if the key is unknown or the authorizer couldn't start a sign in</returns>
        public async Task<ExternalLoginPending> BeginExternalLogin(String key, String callbackUrl, String returnUrl, bool popup, String language, bool embedded = false)
        {
            if (String.IsNullOrEmpty(key))
                return null;
            foreach (var a in OrderdAuths)
            {
                var logins = a.ExternalLogins;
                if ((logins == null) || (logins.Count <= 0))
                    continue;
                foreach (var l in logins)
                {
                    if (!String.Equals(ExternalKey(a, l), key, StringComparison.Ordinal))
                        continue;
                    //  256 bits of randomness, url safe
                    var state = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                    embedded &= l.Embeddable;
                    var start = await a.BeginExternalLogin(l, new ExternalLoginBegin(callbackUrl, state, language) { Embedded = embedded }).ConfigureAwait(false);
                    if (String.IsNullOrEmpty(start?.Url))
                        return null;
                    return new ExternalLoginPending(a, l, state, callbackUrl, returnUrl, popup && !embedded, embedded, start, Environment.TickCount64 + ExternalLoginTimeoutMs);
                }
            }
            return null;
        }

        /// <summary>
        /// Complete an external login (the provider redirected back to the callback url).
        /// The caller must have removed the pending login from the session (it's one time use) and checked that the state matches.
        /// </summary>
        /// <param name="pending">The pending login (from the session)</param>
        /// <param name="query">The query parameters of the callback (case sensitive names)</param>
        /// <returns>The authorization, null if the login failed or expired (or if the authorizer have been removed)</returns>
        public async Task<Authorization> CompleteExternalLogin(ExternalLoginPending pending, IReadOnlyDictionary<String, String> query)
        {
            if (pending == null)
                return null;
            if (pending.HasExpired)
                return null;
            var a = pending.Auth;
            if (!Auths.ContainsKey(a))
                return null;
            var auth = await a.CompleteExternalLogin(pending.Login, new ExternalLoginCallback(pending.CallbackUrl, query, pending.PrivateData)).ConfigureAwait(false);
            if (auth == null)
                return null;
#if DEBUG
            if (auth.Auth != a)
                throw new Exception("Invalid auth!");
#endif//DEBUG
            return auth;
        }

    }
}
