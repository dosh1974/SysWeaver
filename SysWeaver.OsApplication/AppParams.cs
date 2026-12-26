using System;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// Parameters describing a native desktop application (a window with an embedded web browser showing the web UI of the services), passed to <see cref="AppHost.Run"/>.
    /// </summary>
    public sealed class AppParams
    {
        /// <summary>
        /// Name of the application (id), if null or empty the application name (<see cref="EnvInfo.AppName"/>) is used
        /// </summary>
        public String Name;

        /// <summary>
        /// The display name of the application (window title until the page has a title, the loading screen), if null the <see cref="Name"/> is used
        /// </summary>
        public String DisplayName;

        /// <summary>
        /// Description of the application (shown on the loading screen)
        /// </summary>
        public String Description;

        /// <summary>
        /// The page to show when all services are loaded, relative to the root of the http server, the default is "index.html" (the SysWeaver app shell)
        /// </summary>
        public String StartPage = "index.html";

        /// <summary>
        /// Optional absolute url to show when all services are loaded, if null the url is the first local prefix of the http server followed by <see cref="StartPage"/>
        /// (a "localhost" / "127.0.0.1" prefix is preferred, a "*" or "+" host is shown as "localhost").
        /// </summary>
        public String StartUrl;

        /// <summary>
        /// The parameters of the in process http server (<see cref="AppHttpServer"/>), that is created when the manifest has no http server
        /// (then no port is opened, the embedded browser is the only client). If null the defaults are used, with the origin "https://[Name].localhost/".
        /// Add a http server to the manifest (ex: NetHttpServerService) to make the web UI and api's reachable from other applications or computers instead.
        /// </summary>
        public AppHttpServerParams InProcessServer;

        /// <summary>
        /// The port of the loopback http server ("http://127.0.0.1:[port]") that an OS back-end whose browser can't be served in process (Linux) adds when the manifest has no http server.
        /// If 0 a port is derived from the <see cref="Name"/> (the same on every run, the browser keeps the sign in and settings per port), if that port is in use any free port is used.
        /// </summary>
        public int LoopbackPort;

        /// <summary>
        /// Only one instance per user session: starting the application again brings the running window to the front
        /// </summary>
        public bool SingleInstance = true;

        /// <summary>
        /// Enable the browser developer tools (F12, Ctrl+Shift+I and "Inspect" in the context menu).
        /// If null they are enabled when a debugger is attached or the application was started with the "devtools" argument.
        /// </summary>
        public bool? DevTools;

        /// <summary>
        /// Width of the main window (device independent pixels) the first time it opens
        /// </summary>
        public int Width = 1280;

        /// <summary>
        /// Height of the main window (device independent pixels) the first time it opens
        /// </summary>
        public int Height = 800;

        /// <summary>
        /// The smallest width of a window (device independent pixels)
        /// </summary>
        public int MinWidth = 400;

        /// <summary>
        /// The smallest height of a window (device independent pixels)
        /// </summary>
        public int MinHeight = 300;

        /// <summary>
        /// Remember the position, size and maximized state of the main window between runs
        /// </summary>
        public bool RememberPlacement = true;

        /// <summary>
        /// Links to other sites that the user clicks (and new windows for other sites that aren't pop ups) open in the default browser of the OS
        /// </summary>
        public bool ExternalLinksInBrowser = true;

        /// <summary>
        /// A json object with the defaults of the app shell parameters (window.SysWeaverAppParams of the top level page, see Sw.Shell.Params).
        /// Values that the page sets itself win.
        /// If null: none when the title bar has the navigation buttons (<see cref="CustomTitleBar"/>), else {"Navigation":true} (shows the back button of the shell, as there is no other).
        /// </summary>
        public String ShellParams;

        /// <summary>
        /// The application draws the title bar of its windows (in the colors of the OS light / dark mode) with Back, Forward, Reload and Home buttons
        /// next to the window icon (pop ups get none). If false the windows have the standard title bar of the OS.
        /// </summary>
        public bool CustomTitleBar = true;

        /// <summary>
        /// Downloads work like "Save as" in a native application: every download asks where to save the file (the OS save dialog, starting in the folder last saved to,
        /// with the name the page suggests), and the browser's download list isn't shown.
        /// If false the browser's own handling is used (saved to the downloads folder under the suggested name, shown in the download list).
        /// </summary>
        public bool SaveAsDialog = true;

        /// <summary>
        /// Ask "Close without saving?" when the main window is closed while the page has unsaved edits (Sw.Page.DirtyTexts)
        /// </summary>
        public bool ConfirmCloseWhenDirty = true;
    }
}
