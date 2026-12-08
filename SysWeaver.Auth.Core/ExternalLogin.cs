using System;
using System.Collections.Generic;

namespace SysWeaver.Auth
{
    /// <summary>
    /// How the sign in page opens the page of an external login provider (<see cref="ExternalLogin"/>).
    /// </summary>
    public enum ExternalLoginModes
    {
        /// <summary>
        /// A pop up window, the sign in page stays open and continues when the pop up is done (the pop up closes itself).
        /// Falls back to <see cref="Redirect"/> if the browser blocks the pop up.
        /// </summary>
        Popup,
        /// <summary>
        /// The window navigates to the provider, and comes back to the page it came from when done.
        /// </summary>
        Redirect,
    }

    /// <summary>
    /// Describes one way of signing in using an external login provider (ex: an OAuth / OpenID Connect provider like Janus, Google, Facebook ...).
    /// An authorizer returns these from <see cref="AuthorizerBase.ExternalLogins"/>, the sign in page shows a button for each of them.
    /// </summary>
    /// <remarks>
    /// The flow (all handled by the framework, the authorizer only implements the two provider specific steps):
    /// 1. The sign in page asks the server to begin (Api/auth/BeginExternalLogin), the framework creates a random state, remembers it in the
    ///    session and calls <see cref="AuthorizerBase.BeginExternalLogin"/> that returns the url of the provider (and optional private data, ex: a PKCE verifier).
    /// 2. The browser opens the url (pop up or redirect, see <see cref="Mode"/>), the user signs in at the provider.
    /// 3. The provider redirects the browser to the callback url of this site ("auth/external", see <see cref="ExternalLoginBegin.CallbackUrl"/>),
    ///    with the state as a query parameter named "state" (the OAuth 2.0 name).
    /// 4. The framework finds (and removes, it's one time use) the state in the session and calls <see cref="AuthorizerBase.CompleteExternalLogin"/>
    ///    that validates the callback (ex: exchange an authorization code for a token) and returns the authorization.
    /// Embedded (<see cref="Embeddable"/>, only for providers that allow their page in an iframe of this site, Google and Facebook don't):
    /// the sign in page shows the provider page in an iframe in a dialog instead of a pop up window (no pop up blocker, the user stays on the page).
    /// Step 3 is then either the same redirect (the iframe ends on a page that tells the sign in page), or, if the authorizer sets
    /// <see cref="ExternalLoginStart.MessageOrigin"/>, a message that the provider page posts to the sign in page (window.postMessage),
    /// the sign in page sends the values of the message to the server (Api/auth/CompleteExternalLogin) that continues with step 4.
    /// </remarks>
    public sealed class ExternalLogin
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat(Id, ": ", Text);

        /// <summary>
        /// Create an external login description.
        /// </summary>
        /// <param name="id">An id that is unique within the authorizer, ex: "Janus", "Google"</param>
        /// <param name="text">The text of the button, ex: "Sign in with {0}" ({0} is replaced with <see cref="Name"/> by the client, after the text is translated)</param>
        /// <param name="title">The tool tip of the button, may contain {0} too</param>
        /// <param name="icon">The icon of the button: a SysWeaver icon class (ex: "IconUser") or an url relative to the site root (ex: "icons/key.svg"), see <see cref="IconAsIs"/></param>
        /// <param name="mode">How the provider page is opened</param>
        public ExternalLogin(String id, String text, String title = null, String icon = null, ExternalLoginModes mode = ExternalLoginModes.Popup)
        {
            if (String.IsNullOrEmpty(id))
                throw new ArgumentNullException(nameof(id));
            if (id.IndexOfAny(['/', ':', '?', '&', '#']) >= 0)
                throw new ArgumentException("The id may not contain any of the chars '/', ':', '?', '&' or '#', found " + id.ToQuoted(), nameof(id));
            Id = id;
            Text = text ?? id;
            Title = title;
            Icon = icon;
            Mode = mode;
        }

        /// <summary>
        /// An id that is unique within the authorizer, ex: "Janus", "Google"
        /// </summary>
        public readonly String Id;

        /// <summary>
        /// The text of the button, ex: "Sign in with {0}". It's translated to the language of the user, then the client replaces {0} with <see cref="Name"/>
        /// (so the text is translated once, not once per name).
        /// </summary>
        public readonly String Text;

        /// <summary>
        /// The tool tip of the button (optional), ex: "Sign in using your {0} account", {0} is replaced with <see cref="Name"/> as in <see cref="Text"/>.
        /// </summary>
        public readonly String Title;

        /// <summary>
        /// The icon of the button: a SysWeaver icon class (ex: "IconUser") or an url relative to the site root (ex: "icons/key.svg"), see <see cref="IconAsIs"/>.
        /// </summary>
        public readonly String Icon;

        /// <summary>
        /// The name of the provider that users see (ex: "Google", "Solidicon"), put in place of {0} in <see cref="Text"/> and <see cref="Title"/> by the client.
        /// Never translated. Null for the id.
        /// </summary>
        public String Name
        {
            get => InternalName ?? Id;
            init => InternalName = value;
        }
        readonly String InternalName;

        /// <summary>
        /// If true, an <see cref="Icon"/> that is an url is shown as is (in it's own colors, ex: a brand logo), else it's colored by the theme like the other icons (a mask).
        /// Menus are always monochrome (the theme color).
        /// </summary>
        public bool IconAsIs { get; init; }

        /// <summary>
        /// How the provider page is opened.
        /// </summary>
        public readonly ExternalLoginModes Mode;

        /// <summary>
        /// The width of the pop up window (in css pixels)
        /// </summary>
        public int PopupWidth { get; init; } = 480;

        /// <summary>
        /// The height of the pop up window (in css pixels)
        /// </summary>
        public int PopupHeight { get; init; } = 720;

        /// <summary>
        /// The order of the button, lower values are shown first
        /// </summary>
        public int Order { get; init; }

        /// <summary>
        /// If true, a page that supports it (ex: a page that only want to show the preferred login) may show this as the main way to sign in
        /// </summary>
        public bool Preferred { get; init; }

        /// <summary>
        /// If true, the provider page may be shown in an iframe on this site (the provider allows it to be framed by this site, see the remarks of
        /// <see cref="ExternalLogin"/>), the sign in page then shows it in a dialog instead of opening a pop up window (or navigating to it), <see cref="Mode"/> is ignored.
        /// Most public providers (ex: Google, Facebook) forbid framing, keep this false for them.
        /// The size of the dialog is <see cref="PopupWidth"/> x <see cref="PopupHeight"/> (at most the size of the window).
        /// </summary>
        public bool Embeddable { get; init; }
    }

    /// <summary>
    /// The input to <see cref="AuthorizerBase.BeginExternalLogin"/>.
    /// </summary>
    public sealed class ExternalLoginBegin
    {
        /// <summary>
        /// Create the input.
        /// </summary>
        /// <param name="callbackUrl">The absolute url that the provider must redirect to when done</param>
        /// <param name="state">The random one time state, must be passed to the provider so that it comes back to the callback url as a query parameter named "state"</param>
        /// <param name="language">The language of the user (ex: "en-US"), null if unknown</param>
        public ExternalLoginBegin(String callbackUrl, String state, String language)
        {
            CallbackUrl = callbackUrl;
            State = state;
            Language = language;
        }

        /// <summary>
        /// The absolute url that the provider must redirect to when done (ex: "https://host/auth/external").
        /// The url never have a query or a fragment (so it can be registered as is in the provider).
        /// </summary>
        public readonly String CallbackUrl;

        /// <summary>
        /// The random one time state, must be passed to the provider so that it comes back to the callback url as a query parameter named "state".
        /// </summary>
        public readonly String State;

        /// <summary>
        /// The language of the user (ex: "en-US"), null if unknown
        /// </summary>
        public readonly String Language;

        /// <summary>
        /// True if the provider page is shown in an iframe on this site (only for an <see cref="ExternalLogin.Embeddable"/> login), the authorizer may then
        /// ask the provider to report the result with a message to the parent window (see <see cref="ExternalLoginStart.MessageOrigin"/>) instead of a redirect.
        /// </summary>
        public bool Embedded { get; init; }
    }

    /// <summary>
    /// The result of <see cref="AuthorizerBase.BeginExternalLogin"/>.
    /// </summary>
    public sealed class ExternalLoginStart
    {
        /// <summary>
        /// Create the result.
        /// </summary>
        /// <param name="url">The absolute url of the provider page to open</param>
        /// <param name="privateData">Optional data that is kept on the server (in the session) and passed to <see cref="AuthorizerBase.CompleteExternalLogin"/>, ex: a PKCE code verifier</param>
        public ExternalLoginStart(String url, String privateData = null)
        {
            Url = url;
            PrivateData = privateData;
        }

        /// <summary>
        /// The absolute url of the provider page to open
        /// </summary>
        public readonly String Url;

        /// <summary>
        /// Optional data that is kept on the server (in the session) and passed to <see cref="AuthorizerBase.CompleteExternalLogin"/>, ex: a PKCE code verifier.
        /// Never sent to the client.
        /// </summary>
        public readonly String PrivateData;

        /// <summary>
        /// Only for an embedded login (<see cref="ExternalLoginBegin.Embedded"/>): if set, the provider page reports the result by posting a message to the parent
        /// window (window.postMessage) instead of redirecting to the callback url. This is the origin of the provider page (ex: "https://auth.example.com"), messages from
        /// any other origin (or window) are ignored. The message data must be an object, it's top level values (strings, numbers and booleans) are the
        /// <see cref="ExternalLoginCallback.Query"/>, a "state" value (if present) must be the state of this login.
        /// Null to use the callback url (the provider redirects the iframe to it, as in a pop up).
        /// </summary>
        public String MessageOrigin { get; init; }

        /// <summary>
        /// Only used with <see cref="MessageOrigin"/>: if set, only messages with a "type" value equal to this are used (the provider may post other messages, ex: Janus
        /// posts "janus.auth.authorization.complete" when done and "janus.auth.password.reset.requested" when the user asks for a new password).
        /// </summary>
        public String MessageType { get; init; }
    }

    /// <summary>
    /// The input to <see cref="AuthorizerBase.CompleteExternalLogin"/>.
    /// </summary>
    public sealed class ExternalLoginCallback
    {
        /// <summary>
        /// Create the input.
        /// </summary>
        /// <param name="callbackUrl">The callback url (the same as <see cref="ExternalLoginBegin.CallbackUrl"/>)</param>
        /// <param name="query">The query parameters that the provider sent to the callback url (case sensitive names)</param>
        /// <param name="privateData">The <see cref="ExternalLoginStart.PrivateData"/> returned by <see cref="AuthorizerBase.BeginExternalLogin"/></param>
        public ExternalLoginCallback(String callbackUrl, IReadOnlyDictionary<String, String> query, String privateData)
        {
            CallbackUrl = callbackUrl;
            Query = query;
            PrivateData = privateData;
        }

        /// <summary>
        /// The callback url (the same as <see cref="ExternalLoginBegin.CallbackUrl"/>, some providers require it again when exchanging a code)
        /// </summary>
        public readonly String CallbackUrl;

        /// <summary>
        /// The query parameters that the provider sent to the callback url (case sensitive names), the state have already been validated.
        /// For a login that reported with a message (<see cref="ExternalLoginStart.MessageOrigin"/>): the top level values of the message.
        /// </summary>
        public readonly IReadOnlyDictionary<String, String> Query;

        /// <summary>
        /// The <see cref="ExternalLoginStart.PrivateData"/> returned by <see cref="AuthorizerBase.BeginExternalLogin"/>
        /// </summary>
        public readonly String PrivateData;
    }

}
