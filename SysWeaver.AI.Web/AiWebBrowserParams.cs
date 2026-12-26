using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// Parameters for <see cref="AiWebBrowserService"/>.
    /// </summary>
    public sealed class AiWebBrowserParams
    {
        /// <summary>
        /// The instance name of the browser service (<see cref="SysWeaver.WebBrowser.IBrowserService"/>, typically a PlaywrightBrowser) to use,
        /// null or empty for the first one of the service manager.
        /// </summary>
        public String BrowserInstance;

        /// <summary>
        /// The auth required to get (a chat lists them only for these users) and use the tools, and to create the web browser agent.
        /// null = anyone, "" = any logged in user, else a comma separated list of tokens (one is required).
        /// The browser runs on the server: it reaches what the server can reach, give it only to trusted users.
        /// </summary>
        public String Auth = Roles.Admin;

        /// <summary>
        /// The auth required to run javascript in a page (BrowserRunScript), instead of <see cref="Auth"/> for that tool.
        /// </summary>
        public String ScriptAuth = Roles.Admin;

        /// <summary>
        /// If true, the web browser agent (<see cref="WebBrowserAgent"/>, id "webbrowser") is added to every AI service of the service manager.
        /// </summary>
        public bool Agent = true;

        /// <summary>
        /// If false, pages on the local machine and the private networks (localhost, 10.x, 192.168.x, 172.16-31.x, link local and unique local
        /// addresses) can't be opened, navigated to or downloaded from by the tools (the host of an url is resolved and checked).
        /// The resources that a page loads itself aren't checked.
        /// </summary>
        public bool AllowPrivateNetworks;

        /// <summary>
        /// The most windows (popups included) that a user (an http session: a chat and its agents) can have open at a time.
        /// </summary>
        public int MaxWindowsPerUser = 6;

        /// <summary>
        /// The most windows that can be open at a time in total.
        /// </summary>
        public int MaxWindows = 24;

        /// <summary>
        /// A window that no tool has used for this number of minutes is closed.
        /// </summary>
        public int IdleCloseMinutes = 20;

        /// <summary>
        /// The width of a new window (its viewport) in css pixels.
        /// </summary>
        public int Width = 1280;

        /// <summary>
        /// The height of a new window (its viewport) in css pixels.
        /// </summary>
        public int Height = 800;

        /// <summary>
        /// The most characters of a page snapshot (the text and the elements of a page), a longer page is cut (the model can snapshot what is in view only).
        /// </summary>
        public int MaxSnapshotChars = 16000;

        /// <summary>
        /// The most characters of the result of a script (BrowserRunScript), a longer result is cut.
        /// </summary>
        public int MaxScriptResultChars = 20000;

        /// <summary>
        /// The largest file that can be downloaded (a download of a page or BrowserDownloadFile), larger files are dropped.
        /// </summary>
        public long MaxDownloadBytes = 100L << 20;

        /// <summary>
        /// The most seconds that an action (a click, a navigation) waits for the downloads it started to complete, the result tells about the
        /// ones that take longer when they complete.
        /// </summary>
        public int DownloadWaitSeconds = 60;

        /// <summary>
        /// After an action (a click, a key press, a navigation) the page is given this many ms without network requests to settle.
        /// </summary>
        public int SettleIdleMs = 500;

        /// <summary>
        /// The most ms that an action waits for the page to settle.
        /// </summary>
        public int SettleTimeoutMs = 6000;
    }
}
