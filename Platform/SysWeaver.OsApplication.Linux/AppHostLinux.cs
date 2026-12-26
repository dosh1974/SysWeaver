using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// Runs the application in GTK 3 windows with embedded WebKitGTK web views (the "webkit2gtk-4.1" library of the OS).
    /// The main window shows a loading screen while the services load, then the start page; pages may open more windows (pop ups and new windows).
    /// WebKitGTK can't hand http(s) requests to the application (only requests for custom url schemes, which the SysWeaver web UI doesn't support),
    /// so when the manifest has no http server one is added on a loopback prefix ("http://127.0.0.1:[port]", see <see cref="AppParams.LoopbackPort"/>).
    /// </summary>
    sealed class AppHostLinux : IAppHost
    {
        public AppHostLinux(AppParams p)
        {
            Params = p;
        }

        public String Name => "GTK window with WebKitGTK";

        public readonly AppParams Params;

        /// <summary>
        /// The running host (the native signal handlers find it here)
        /// </summary>
        public static AppHostLinux Current { get; private set; }

        /// <summary>
        /// True if the browser developer tools are enabled
        /// </summary>
        public bool DevTools { get; private set; }

        /// <summary>
        /// The url of the start page (the Home button), null until the services are loaded
        /// </summary>
        public String HomeUrl { get; private set; }

        AppLoader Loader;
        GLibContext Ui;
        IntPtr Context;
        AppWindow Main;
        String IconUrl;
        Uri AppOrigin;
        Native.GdkRGBA BackColor;
        String ShellScript;
        String LastSaveFolder;
        bool AppStarted;
        bool LoadingReady;
        bool ShuttingDown;
        bool Closing;
        bool RestartAfterExit;
        int StatusPending;
        int NextWindowId;
        readonly Dictionary<int, AppWindow> Windows = new Dictionary<int, AppWindow>();
        readonly Dictionary<IntPtr, AppWindow> Views = new Dictionary<IntPtr, AppWindow>();

        static readonly String[] Args = Environment.GetCommandLineArgs().Skip(1).Select(x => x.Trim().TrimStart('-', '/').ToLowerInvariant()).ToArray();

        /// <summary>
        /// The argument that a restarted process gets (waits for the previous process to exit, instead of activating it)
        /// </summary>
        const String RestartArg = "restart";

        public int Run(AppLoader loader)
        {
            Loader = loader;
            Current = this;
            loader.CreateDefaultServer = CreateLoopbackServer;
            InstanceLock instance = null;
            if (Params.SingleInstance)
            {
                instance = InstanceLock.Acquire(EnvInfo.Executable, Args.Contains(RestartArg), out var activated);
                if (instance == null)
                {
                    if (!activated)
                        AppHost.WriteError(Params.DisplayName + " is already running, but doesn't respond.");
                    return 0;
                }
            }
            try
            {
                try
                {
                    Native.g_set_prgname(Params.Name);
                    Native.g_set_application_name(Params.DisplayName);
                    if (Native.gtk_init_check(IntPtr.Zero, IntPtr.Zero) == 0)
                    {
                        AppHost.WriteError("Couldn't open a display (GTK failed to initialize), is DISPLAY or WAYLAND_DISPLAY set?");
                        return 1;
                    }
                    var major = Native.webkit_get_major_version();
                    var minor = Native.webkit_get_minor_version();
                    if ((major < 2) || ((major == 2) && (minor < 40)))
                    {
                        ShowMessage(IntPtr.Zero, Params.DisplayName + " needs WebKitGTK 2.40 or later, this computer has " + major + "." + minor + ".", Native.GTK_MESSAGE_ERROR);
                        return 1;
                    }
                }
                catch (DllNotFoundException ex)
                {
                    AppHost.WriteError("GTK 3 and WebKitGTK (the webkit2gtk-4.1 library) must be installed, ex: \"sudo apt install libwebkit2gtk-4.1-0\" (Debian / Ubuntu) or \"sudo dnf install webkit2gtk4.1\" (Fedora)", ex);
                    Console.Error.WriteLine(Params.DisplayName + " needs GTK 3 and WebKitGTK (the webkit2gtk-4.1 library): " + ex.Message);
                    return 1;
                }
                Ui = new GLibContext(OnUiError);
                SynchronizationContext.SetSynchronizationContext(Ui);
                if (instance != null)
                    instance.Activate += () => Ui.Post(() => Main?.Activate());
                Ui.Post(Start);
                Native.gtk_main();
            }
            finally
            {
                instance?.Dispose();
            }
            if (RestartAfterExit)
                StartSelf(RestartArg);
            return 0;
        }

        static void StartSelf(String args)
        {
            try
            {
                var exe = Environment.ProcessPath;
                var p = new ProcessStartInfo { UseShellExecute = false };
                //  "dotnet MyApp.dll"
                if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    args = String.Concat('"', EnvInfo.Executable, "\" ", args);
                p.FileName = exe;
                p.Arguments = args;
                Process.Start(p);
            }
            catch (Exception ex)
            {
                AppHost.WriteError("Failed to restart the application", ex);
            }
        }

        public void OnUiError(Exception ex)
        {
            AppHost.WriteError("Unhandled exception in the UI", ex);
            try
            {
                Loader?.Manager?.AddMessage(MessageLevels.Error, $"[{nameof(AppHostLinux)}] Unhandled exception in the UI", ex);
            }
            catch
            {
            }
        }

        #region Windows and views

        public int AddWindow(AppWindow w)
        {
            var id = ++NextWindowId;
            Windows[id] = w;
            return id;
        }

        public void RemoveWindow(AppWindow w)
        {
            Windows.Remove(w.Id);
            //  The main window was closed by the window manager without asking (or failed): end the application
            if ((w == Main) && !ShuttingDown)
                BeginShutdown(false, "the main window was destroyed");
        }

        public AppWindow GetWindow(int id) => Windows.TryGetValue(id, out var w) ? w : null;

        public void RemoveView(IntPtr view) => Views.Remove(view);

        /// <summary>
        /// Create a web view of the application (its own context, the shell script runs in its pages)
        /// </summary>
        IntPtr CreateView(bool app)
        {
            var v = Native.webkit_web_view_new_with_context(Context);
            if (app)
            {
                var script = Native.webkit_user_script_new(ShellScript, Native.WEBKIT_USER_CONTENT_INJECT_TOP_FRAME, Native.WEBKIT_USER_SCRIPT_INJECT_AT_DOCUMENT_START, IntPtr.Zero, IntPtr.Zero);
                Native.webkit_user_content_manager_add_script(Native.webkit_web_view_get_user_content_manager(v), script);
                Native.webkit_user_script_unref(script);
            }
            return v;
        }

        /// <summary>
        /// Settings and signals of a web view (a related view of a pop up shares the settings and the scripts of its opener)
        /// </summary>
        public void SetupView(AppWindow w, IntPtr view, bool app)
        {
            Views[view] = w;
            var c = BackColor;
            Native.webkit_web_view_set_background_color(view, ref c);
            var s = Native.webkit_web_view_get_settings(view);
            Native.webkit_settings_set_enable_developer_extras(s, DevTools ? 1 : 0);
            Native.webkit_settings_set_javascript_can_open_windows_automatically(s, 1);
            Native.webkit_settings_set_javascript_can_access_clipboard(s, 1);
            Native.webkit_settings_set_enable_back_forward_navigation_gestures(s, 0);
            var data = new IntPtr(w.Id);
            Native.Connect(view, "load-changed", Signals.LoadChanged, data);
            if (!app)
                return;
            Native.Connect(view, "notify::title", Signals.TitleChanged, data);
            Native.Connect(view, "notify::is-loading", Signals.NavigationChanged, data);
            Native.Connect(view, "notify::uri", Signals.NavigationChanged, data);
            Native.Connect(Native.webkit_web_view_get_back_forward_list(view), "changed", Signals.HistoryChanged, data);
            Native.Connect(view, "decide-policy", Signals.DecidePolicy, data);
            Native.Connect(view, "create", Signals.Create, data);
            Native.Connect(view, "close", Signals.CloseView, data);
            Native.Connect(view, "web-process-terminated", Signals.ProcessTerminated, data);
            Native.Connect(view, "permission-request", Signals.PermissionRequest, data);
            Native.Connect(view, "button-press-event", Signals.ButtonPress, data);
        }

        /// <summary>
        /// Run a script in a page, returns the result as json
        /// </summary>
        static Task<String> Evaluate(IntPtr view, String script)
        {
            var tcs = new TaskCompletionSource<String>(TaskCreationOptions.RunContinuationsAsynchronously);
            var h = GCHandle.Alloc(tcs);
            Native.webkit_web_view_evaluate_javascript(view, script, -1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, Signals.ScriptDone, GCHandle.ToIntPtr(h));
            return tcs.Task;
        }

        #endregion//Windows and views

        #region Start

        void Start()
        {
            try
            {
                DevTools = Params.DevTools ?? (Debugger.IsAttached || Args.Contains("devtools"));
                ShellScript = AppShell.BuildScript(Params, "WebKitGTK", Params.CustomTitleBar);
                ApplyTheme();
                IconUrl = SetIcon();
                Context = CreateContext();
                Native.Connect(Context, "download-started", Signals.DownloadStarted, IntPtr.Zero);
                Main = new AppWindow(this, true, true, null);
                SizeMain();
                Main.SetLoadingView(CreateView(false));
                Native.webkit_web_view_load_html(Main.LoadingView, LoadingPage.Build(Params, IconUrl), "about:blank");
                Main.Show();
                Loader.StatusChanged += OnLoaderStatus;
                Loader.RestartRequested += () => Ui.Post(() => BeginShutdown(true, "a restart was requested"));
                Loader.Start();
            }
            catch (Exception ex)
            {
                OnUiError(ex);
                ShowMessage(Main?.Window ?? IntPtr.Zero, "Failed to start: " + ex.Message, Native.GTK_MESSAGE_ERROR);
                BeginShutdown(false, "the start failed");
            }
        }

        /// <summary>
        /// The browser context: website data (local storage etc) and cookies are kept in the user folder of the application
        /// </summary>
        IntPtr CreateContext()
        {
            var root = Path.Combine(Folders.UserAppFolders[0], "WebKit");
            var data = Path.Combine(root, "Data");
            var cache = Path.Combine(root, "Cache");
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(cache);
            var dm = Native.NewWithStrings(Native.webkit_website_data_manager_get_type(), ("base-data-directory", data), ("base-cache-directory", cache));
            var ctx = Native.webkit_web_context_new_with_website_data_manager(dm);
            Native.g_object_unref(dm);
            Native.webkit_cookie_manager_set_persistent_storage(Native.webkit_web_context_get_cookie_manager(ctx), Path.Combine(root, "Cookies.sqlite"), Native.WEBKIT_COOKIE_PERSISTENT_STORAGE_SQLITE);
            return ctx;
        }

        /// <summary>
        /// The icon of the windows: "[Executable].png", ".svg" or ".ico" next to the executable (the first that exists), returns it as a data url for the loading screen
        /// </summary>
        String SetIcon()
        {
            foreach (var (ext, mime) in new[] { (".png", "image/png"), (".svg", "image/svg+xml"), (".ico", "image/x-icon") })
            {
                var f = EnvInfo.ExecutableBase + ext;
                if (!File.Exists(f))
                    continue;
                try
                {
                    if (Native.gtk_window_set_default_icon_from_file(f, out var error) == 0)
                        AppHost.WriteError("Failed to load the icon " + f.ToQuoted() + ": " + Native.TakeError(error));
                    return "data:" + mime + ";base64," + Convert.ToBase64String(File.ReadAllBytes(f));
                }
                catch (Exception ex)
                {
                    AppHost.WriteError("Failed to load the icon " + f.ToQuoted(), ex);
                }
            }
            return null;
        }

        String PlacementFile => Path.Combine(Folders.UserAppFolders[0], "Window.txt");

        /// <summary>
        /// The size of the main window: the size it had (the position is up to the window manager), else the parameters (at most 90% of the screen is left to the window manager)
        /// </summary>
        void SizeMain()
        {
            int w = Params.Width, h = Params.Height;
            bool max = false;
            if (Params.RememberPlacement)
            {
                try
                {
                    var f = PlacementFile;
                    if (File.Exists(f))
                    {
                        var v = File.ReadAllText(f).Split(',').Select(x => int.Parse(x.Trim(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                        if ((v.Length >= 3) && (v[0] >= 100) && (v[1] >= 100))
                        {
                            w = v[0];
                            h = v[1];
                            max = v[2] != 0;
                        }
                    }
                }
                catch
                {
                }
            }
            Native.gtk_window_set_default_size(Main.Window, w, h);
            if (max)
                Native.gtk_window_maximize(Main.Window);
        }

        void SavePlacement()
        {
            if ((!Params.RememberPlacement) || (Main == null) || (Main.NormalWidth < 100) || (Main.NormalHeight < 100))
                return;
            try
            {
                var f = PlacementFile;
                Directory.CreateDirectory(Path.GetDirectoryName(f));
                File.WriteAllText(f, String.Join(",", Main.NormalWidth, Main.NormalHeight, Main.IsMaximized ? 1 : 0));
            }
            catch (Exception ex)
            {
                AppHost.WriteError("Failed to save the window size", ex);
            }
        }

        /// <summary>
        /// Use the dark variant of the GTK theme when the desktop prefers dark (the pages follow: prefers-color-scheme), the background matches the loading screen
        /// </summary>
        void ApplyTheme()
        {
            bool dark = false;
            try
            {
                var env = Environment.GetEnvironmentVariable("GTK_THEME");
                if (!String.IsNullOrWhiteSpace(env))
                    dark = env.Contains(":dark", StringComparison.OrdinalIgnoreCase) || env.EndsWith("-dark", StringComparison.OrdinalIgnoreCase);
                else
                {
                    var scheme = Native.ReadSetting("org.gnome.desktop.interface", "color-scheme");
                    if (scheme != null)
                        dark = scheme.Equals("prefer-dark", StringComparison.OrdinalIgnoreCase);
                    if (!dark)
                        dark = Native.GetString(Native.gtk_settings_get_default(), "gtk-theme-name")?.EndsWith("-dark", StringComparison.OrdinalIgnoreCase) ?? false;
                    if (dark)
                        Native.SetBool(Native.gtk_settings_get_default(), "gtk-application-prefer-dark-theme", true);
                }
            }
            catch (Exception ex)
            {
                AppHost.WriteError("Failed to read the theme", ex);
            }
            //  Same as the loading page
            var c = dark ? 0x20 / 255.0 : 0xf3 / 255.0;
            BackColor = new Native.GdkRGBA { Red = c, Green = c, Blue = c, Alpha = 1 };
        }

        #endregion//Start

        #region Loopback http server

        /// <summary>
        /// The manifest has no http server: serve the web UI on "http://127.0.0.1:[port]" (only this computer can connect)
        /// </summary>
        void CreateLoopbackServer(ServiceManager man)
        {
            var port = GetLoopbackPort();
            var p = new NetHttpServerServiceParams
            {
                ListenOn = [new HttpServerPrefix { Prefix = "http://127.0.0.1:" + port }],
            };
            var s = new NetHttpServerService(man, p);
            man.Register(s, p.InstanceName, true, typeof(NetHttpServerServiceParams));
        }

        /// <summary>
        /// <see cref="AppParams.LoopbackPort"/>, or a port derived from the name of the application (20000 - 59999, the same on every run), or any free port if that is in use
        /// </summary>
        int GetLoopbackPort()
        {
            var port = Params.LoopbackPort;
            if (port <= 0)
            {
                var h = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Params.Name.ToLowerInvariant()));
                port = 20000 + (int)(BitConverter.ToUInt32(h, 0) % 40000);
            }
            if (IsFree(port))
                return port;
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var free = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            AppHost.WriteError("The port " + port + " is in use, using " + free + " (the sign in and settings of the web UI are kept per port)");
            return free;
        }

        static bool IsFree(int port)
        {
            try
            {
                var l = new TcpListener(IPAddress.Loopback, port);
                l.Start();
                l.Stop();
                return true;
            }
            catch
            {
                return false;
            }
        }

        #endregion//Loopback http server

        #region Loading

        void OnLoaderStatus()
        {
            if (Interlocked.Exchange(ref StatusPending, 1) == 0)
                Ui.Post(ShowStatus);
        }

        void ShowStatus()
        {
            Interlocked.Exchange(ref StatusPending, 0);
            if (ShuttingDown || (Main == null) || Main.Destroyed || AppStarted)
                return;
            var s = Loader.Status;
            if (s.Loaded)
            {
                NavigateToApp(s.Url);
                return;
            }
            var lv = Main.LoadingView;
            if (LoadingReady && (lv != IntPtr.Zero))
                _ = Evaluate(lv, LoadingPage.UpdateScript(s)).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        void NavigateToApp(String url)
        {
            AppStarted = true;
            AppOrigin = new Uri(url);
            HomeUrl = url;
            var v = CreateView(true);
            Main.SetView(v);
            Native.webkit_web_view_load_uri(v, url);
        }

        public void OnLoadChanged(AppWindow w, IntPtr view, int ev)
        {
            if ((w == Main) && (view == w.LoadingView) && (ev == Native.WEBKIT_LOAD_FINISHED) && !LoadingReady)
            {
                LoadingReady = true;
                ShowStatus();
                return;
            }
            if (view == w.View)
                w.UpdateNavigation();
        }

        #endregion//Loading

        #region Navigation

        /// <summary>
        /// True if the url is on the site of the application (same scheme, host and port as the start page)
        /// </summary>
        public bool IsAppOrigin(String url)
        {
            var o = AppOrigin;
            if ((o == null) || !Uri.TryCreate(url, UriKind.Absolute, out var u))
                return false;
            return String.Equals(u.Scheme, o.Scheme, StringComparison.OrdinalIgnoreCase)
                && String.Equals(u.Host, o.Host, StringComparison.OrdinalIgnoreCase)
                && (u.Port == o.Port);
        }

        static bool IsHttp(String url) => url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        void OpenExternal(String url, AppWindow from)
        {
            try
            {
                if (Native.gtk_show_uri_on_window(from?.Window ?? IntPtr.Zero, url, 0, out var error) != 0)
                    return;
                AppHost.WriteError("Failed to open " + url.ToQuoted() + ": " + Native.TakeError(error));
                Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false });
            }
            catch (Exception ex)
            {
                AppHost.WriteError("Failed to open " + url.ToQuoted(), ex);
            }
        }

        /// <summary>
        /// The windows stay on the site of the application: a link (that the user clicks) to another site opens in the default browser.
        /// Other navigations to other sites are allowed (ex: a sign in that redirects to a provider and back).
        /// </summary>
        /// <returns>True if handled (the decision is made), false for the default handling</returns>
        public bool OnDecidePolicy(AppWindow w, IntPtr view, IntPtr decision, int type)
        {
            if (!AppStarted)
                return false;
            if ((type != Native.WEBKIT_POLICY_DECISION_TYPE_NAVIGATION_ACTION) && (type != Native.WEBKIT_POLICY_DECISION_TYPE_NEW_WINDOW_ACTION))
                return false;
            var action = Native.webkit_navigation_policy_decision_get_navigation_action(decision);
            var url = Native.Str(Native.webkit_uri_request_get_uri(Native.webkit_navigation_action_get_request(action))) ?? "";
            if (IsAppOrigin(url) || !IsHttp(url) || !Params.ExternalLinksInBrowser)
                return false;
            //  A link to another site that the user clicks (in the page, or with a target)
            if ((Native.webkit_navigation_action_get_navigation_type(action) != Native.WEBKIT_NAVIGATION_TYPE_LINK_CLICKED) || (Native.webkit_navigation_action_is_user_gesture(action) == 0))
                return false;
            Native.webkit_policy_decision_ignore(decision);
            OpenExternal(url, w);
            return true;
        }

        /// <summary>
        /// Web views that a page opened, that aren't shown yet (until "ready-to-show", when the requested size is known)
        /// </summary>
        readonly Dictionary<IntPtr, (AppWindow Opener, String Url)> Pending = new Dictionary<IntPtr, (AppWindow, String)>();

        /// <summary>
        /// A page opens a window (window.open, a link with a target): it opens in a new window of the application (that shares the session and keeps window.opener).
        /// When the window is ready to show: a pop up (a requested size) stays on top of its opener, a window for another site that isn't a pop up opens in the default browser instead.
        /// </summary>
        /// <returns>The new web view (or null to not open a window)</returns>
        public IntPtr OnCreate(AppWindow opener, IntPtr view, IntPtr action)
        {
            if (ShuttingDown)
                return IntPtr.Zero;
            var url = Native.Str(Native.webkit_uri_request_get_uri(Native.webkit_navigation_action_get_request(action))) ?? "";
            var nv = Native.webkit_web_view_new_with_related_view(view);
            //  Kept alive until it gets a window
            Native.g_object_ref_sink(nv);
            Native.Connect(nv, "ready-to-show", Signals.ReadyToShow, IntPtr.Zero);
            Pending[nv] = (opener, url);
            return nv;
        }

        public void OnReadyToShow(IntPtr view)
        {
            if (!Pending.Remove(view, out var p))
                return;
            try
            {
                //  A pop up (window.open with features, ex: a size or "popup") has no location bar and tool bar, a plain new window (or a link with a target) has them
                var props = Native.webkit_web_view_get_window_properties(view);
                Native.webkit_window_properties_get_geometry(props, out var g);
                bool popup = (Native.webkit_window_properties_get_locationbar_visible(props) == 0) && (Native.webkit_window_properties_get_toolbar_visible(props) == 0);
                var url = Native.Str(Native.webkit_web_view_get_uri(view));
                if (String.IsNullOrEmpty(url) || (url == "about:blank"))
                    url = p.Url;
                var opener = p.Opener.Destroyed ? Main : p.Opener;
                if (ShuttingDown || (opener == null) || ((!popup) && Params.ExternalLinksInBrowser && IsHttp(url ?? "") && !IsAppOrigin(url)))
                {
                    Native.gtk_widget_destroy(view);
                    if (!ShuttingDown)
                        OpenExternal(url, opener);
                    return;
                }
                var w = new AppWindow(this, false, !popup, popup ? opener : null);
                if (popup && (g.Width > 0) && (g.Height > 0))
                    Native.gtk_window_set_default_size(w.Window, Math.Max(g.Width, Params.MinWidth), Math.Max(g.Height, Params.MinHeight));
                else if (!popup)
                {
                    Native.gtk_window_get_size(opener.Window, out var ow, out var oh);
                    Native.gtk_window_set_default_size(w.Window, Math.Max(ow * 3 / 4, Params.MinWidth), Math.Max(oh * 3 / 4, Params.MinHeight));
                }
                w.SetView(view);
                w.Show();
            }
            finally
            {
                Native.g_object_unref(view);
            }
        }
        /// <summary>
        /// A page closes its window (window.close)
        /// </summary>
        public void OnViewClose(AppWindow w)
        {
            if (w == Main)
                OnCloseRequested(w);
            else
                w.Close();
        }

        /// <summary>
        /// The web process of a page crashed or was killed: reload the page (the main window shows the start page again if the page was the loading screen)
        /// </summary>
        public void OnProcessTerminated(AppWindow w, IntPtr view, int reason)
        {
            if (ShuttingDown)
                return;
            AppHost.WriteError("The web process of a page ended (reason " + reason + "), reloading the page");
            Ui.Post(() =>
            {
                if (!w.Destroyed && (view == w.View))
                    Native.webkit_web_view_reload(view);
            });
        }

        /// <summary>
        /// The application's own pages may read the clipboard (paste buttons) without asking
        /// </summary>
        public bool OnPermissionRequest(IntPtr view, IntPtr request)
        {
            if (Native.TypeName(request) != "WebKitClipboardPermissionRequest")
                return false;
            if (!IsAppOrigin(Native.Str(Native.webkit_web_view_get_uri(view))))
                return false;
            Native.webkit_permission_request_allow(request);
            return true;
        }

        #endregion//Navigation

        #region Downloads

        public void OnDownloadStarted(IntPtr download)
        {
            Native.Connect(download, "decide-destination", Signals.DecideDestination, IntPtr.Zero);
            Native.Connect(download, "failed", Signals.DownloadFailed, IntPtr.Zero);
        }

        AppWindow DownloadWindow(IntPtr download)
        {
            var v = Native.webkit_download_get_web_view(download);
            return ((v != IntPtr.Zero) && Views.TryGetValue(v, out var w) && !w.Destroyed) ? w : Main;
        }

        /// <summary>
        /// Ask where to save a download (<see cref="AppParams.SaveAsDialog"/>): the save dialog of the desktop, starting in the folder last saved to (else the downloads folder)
        /// </summary>
        /// <returns>True if handled, false to save it to the downloads folder under the suggested name</returns>
        public bool OnDecideDestination(IntPtr download, String suggested)
        {
            if (!Params.SaveAsDialog)
                return false;
            var name = Path.GetFileName(suggested ?? "");
            if (String.IsNullOrWhiteSpace(name))
                name = "download";
            var owner = DownloadWindow(download);
            var path = (ShuttingDown || (owner == null)) ? null : SaveDialog.Show(owner.Window, name, LastSaveFolder);
            if (path == null)
            {
                Native.webkit_download_cancel(download);
                return true;
            }
            LastSaveFolder = Path.GetDirectoryName(path);
            var uri = Native.TakeStr(Native.g_filename_to_uri(path, IntPtr.Zero, out var error));
            if (uri == null)
            {
                ShowMessage(owner.Window, "Couldn't save \"" + path + "\":\n" + Native.TakeError(error), Native.GTK_MESSAGE_ERROR);
                Native.webkit_download_cancel(download);
                return true;
            }
            //  The dialog asked before replacing a file
            Native.webkit_download_set_allow_overwrite(download, 1);
            Native.webkit_download_set_destination(download, uri);
            return true;
        }

        public void OnDownloadFailed(IntPtr download, int code, String message)
        {
            if (ShuttingDown || (code == Native.WEBKIT_DOWNLOAD_ERROR_CANCELLED_BY_USER) || !Params.SaveAsDialog)
                return;
            var owner = DownloadWindow(download);
            Ui.Post(() => ShowMessage(owner?.Window ?? IntPtr.Zero, "The download failed:\n" + (message ?? "Unknown error"), Native.GTK_MESSAGE_ERROR));
        }

        #endregion//Downloads

        #region Dialogs

        /// <summary>
        /// Show a modal message box
        /// </summary>
        /// <returns>The response (ex: <see cref="Native.GTK_RESPONSE_YES"/>)</returns>
        public static int ShowMessage(IntPtr parent, String text, int type, bool yesNo = false)
        {
            var d = Native.gtk_message_dialog_new(parent, Native.GTK_DIALOG_MODAL | Native.GTK_DIALOG_DESTROY_WITH_PARENT, type, yesNo ? Native.GTK_BUTTONS_YES_NO : Native.GTK_BUTTONS_OK, IntPtr.Zero);
            Native.gtk_message_dialog_set_markup(d, Native.TakeStr(Native.g_markup_escape_text(text ?? "", -1)));
            var app = Current?.Params.DisplayName;
            if (app != null)
                Native.gtk_window_set_title(d, app);
            if (yesNo)
                Native.gtk_dialog_set_default_response(d, Native.GTK_RESPONSE_NO);
            var r = Native.gtk_dialog_run(d);
            Native.gtk_widget_destroy(d);
            return r;
        }

        #endregion//Dialogs

        #region Close

        static async Task<String[]> GetDirtyTexts(IntPtr view)
        {
            try
            {
                var t = Evaluate(view, AppShell.DirtyTextsScript);
                if (await Task.WhenAny(t, Task.Delay(2000)) != t)
                    return [];
                return AppShell.ParseDirtyTexts(await t);
            }
            catch
            {
                return [];
            }
        }

        /// <summary>
        /// A window is closed by the user: a window opened by a page closes, the main window closes the application (asks first if the page has unsaved edits)
        /// </summary>
        public async void OnCloseRequested(AppWindow w)
        {
            if (w != Main)
            {
                w.Close();
                return;
            }
            if (ShuttingDown || Closing)
                return;
            Closing = true;
            try
            {
                var view = Main.View;
                if (AppStarted && Params.ConfirmCloseWhenDirty && (view != IntPtr.Zero))
                {
                    var texts = await GetDirtyTexts(view);
                    if ((texts.Length > 0) && !Main.Destroyed)
                    {
                        if (ShowMessage(Main.Window, AppShell.CloseWithoutSavingText(texts), Native.GTK_MESSAGE_WARNING, true) != Native.GTK_RESPONSE_YES)
                            return;
                    }
                }
                BeginShutdown(false, "the main window was closed");
            }
            catch (Exception ex)
            {
                OnUiError(ex);
                BeginShutdown(false, "closing failed");
            }
            finally
            {
                Closing = false;
            }
        }

        /// <summary>
        /// Close all windows, dispose the services (on a background thread) and end the main loop, optionally start the application again
        /// </summary>
        void BeginShutdown(bool restart, String reason)
        {
            if (ShuttingDown)
                return;
            ShuttingDown = true;
            try
            {
                Loader?.Manager?.AddMessage((restart ? "Restarting, " : "Closing, ") + reason, MessageLevels.Info);
            }
            catch
            {
            }
            RestartAfterExit = restart;
            SavePlacement();
            foreach (var w in Windows.Values.ToArray())
                w.Close();
            var loader = Loader;
            var ui = Ui;
            Task.Run(async () =>
            {
                var stop = loader.Stop();
                //  Services that don't dispose within a minute are left behind (the process exits)
                if (await Task.WhenAny(stop, Task.Delay(60_000)).ConfigureAwait(false) != stop)
                    AppHost.WriteError("The services didn't stop within a minute");
                ui.Post(Native.gtk_main_quit);
            });
        }

        #endregion//Close
    }
}
