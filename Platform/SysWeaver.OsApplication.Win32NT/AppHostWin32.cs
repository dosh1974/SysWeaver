using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// Runs the application in Win32 windows with embedded WebView2 browsers (the Evergreen runtime of the OS, or a fixed version runtime in a "WebView2" folder next to the executable).
    /// The main window shows a loading screen while the services load, then the start page; pages may open more windows (pop ups and new windows).
    /// </summary>
    sealed class AppHostWin32 : IAppHost
    {
        public AppHostWin32(AppParams p)
        {
            Params = p;
        }

        public String Name => "Win32 window with WebView2";

        public readonly AppParams Params;

        /// <summary>
        /// The windows by handle
        /// </summary>
        public readonly Dictionary<IntPtr, AppWindow> Windows = new Dictionary<IntPtr, AppWindow>();

        public IntPtr Instance { get; private set; }

        /// <summary>
        /// True if the browser developer tools are enabled
        /// </summary>
        public bool DevTools { get; private set; }

        /// <summary>
        /// True if the OS uses dark mode for applications
        /// </summary>
        public bool Dark { get; private set; }

        /// <summary>
        /// The background color of the windows (the loading page has the same)
        /// </summary>
        public System.Drawing.Color BackColor { get; private set; }

        /// <summary>
        /// <see cref="BackColor"/> as a COLORREF (0x00BBGGRR)
        /// </summary>
        public uint BackColorRef { get; private set; }

        /// <summary>
        /// The script that runs first in every page (see <see cref="AppParams.ShellParams"/>)
        /// </summary>
        public String ShellScript { get; private set; }

        /// <summary>
        /// True when the main window shows the application (not the loading screen)
        /// </summary>
        public bool IsAppStarted => AppStarted;

        /// <summary>
        /// The url of the start page (the Home button), null until the services are loaded
        /// </summary>
        public String HomeUrl { get; private set; }

        /// <summary>
        /// The origin of the in process http server, null if there is none (the web UI is served by a http server that listens on a port) or the services aren't loaded yet
        /// </summary>
        public String InProcessOrigin => Loader?.InProcessServer?.Origin;

        AppLoader Loader;
        UiContext Ui;
        IntPtr IpcHwnd;
        uint ActivateMessage;
        String IpcClass;
        CoreWebView2Environment Env;
        AppWindow Main;
        String IconUrl;
        Uri AppOrigin;
        bool AppStarted;
        bool ClearHistoryPending;
        bool LoadingReady;
        bool ShuttingDown;
        bool Closing;
        bool Recovering;
        bool RestartAfterExit;
        int StatusPending;

        //  Kept alive for the process lifetime (native code calls them)
        static Win32.WndProc WindowProc;
        static Win32.WndProc IpcProc;
        static AppHostWin32 Current;

        static readonly String[] Args = Environment.GetCommandLineArgs().Skip(1).Select(x => x.Trim().TrimStart('-', '/').ToLowerInvariant()).ToArray();

        /// <summary>
        /// The argument that a restarted process gets (waits for the previous process to exit, instead of activating it)
        /// </summary>
        const String RestartArg = "restart";

        public int Run(AppLoader loader)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
                return RunUi(loader);
            //  WebView2 needs a STA thread (the Main of the application isn't [STAThread])
            int code = 1;
            var t = new Thread(() => code = RunUi(loader));
            t.SetApartmentState(ApartmentState.STA);
            t.Name = "UI";
            t.Start();
            t.Join();
            return code;
        }

        int RunUi(AppLoader loader)
        {
            Loader = loader;
            Current = this;
            Win32.SetProcessDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            Instance = Win32.GetModuleHandleW(null);
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(EnvInfo.Executable.ToUpperInvariant())), 0, 16);
            IpcClass = "SysWeaver.OsApplication.Ipc." + key;
            ActivateMessage = Win32.RegisterWindowMessageW("SysWeaver.OsApplication.Activate");
            Mutex instance = null;
            if (Params.SingleInstance)
            {
                instance = AcquireInstance(key, Args.Contains(RestartArg));
                if (instance == null)
                    return 0;
            }
            try
            {
                RegisterClasses();
                IpcHwnd = Win32.CreateWindowExW(0, IpcClass, IpcClass, 0, 0, 0, 0, 0, Win32.HWND_MESSAGE, IntPtr.Zero, Instance, IntPtr.Zero);
                if (IpcHwnd == IntPtr.Zero)
                    throw new Exception("Failed to create the message window, error: " + Marshal.GetLastWin32Error());
                Ui = new UiContext(IpcHwnd, OnUiError);
                SynchronizationContext.SetSynchronizationContext(Ui);
                Ui.Post(() => _ = Start());
                while (Win32.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    Win32.TranslateMessage(ref msg);
                    Win32.DispatchMessageW(ref msg);
                }
                Win32.DestroyWindow(IpcHwnd);
            }
            finally
            {
                if (instance != null)
                {
                    try
                    {
                        instance.ReleaseMutex();
                    }
                    catch
                    {
                    }
                    instance.Dispose();
                }
            }
            if (RestartAfterExit)
                StartSelf(RestartArg);
            return 0;
        }

        #region Single instance

        /// <summary>
        /// Become the only instance of this application in this session: when another instance runs it is brought to the front (and null is returned),
        /// a restarted process (or when the other instance is closing) waits for it to exit
        /// </summary>
        Mutex AcquireInstance(String key, bool isRestart)
        {
            var m = new Mutex(false, "Local\\SysWeaver.OsApplication." + key);
            var giveUpAt = DateTime.UtcNow.AddSeconds(90);
            for (int i = 0; ; ++i)
            {
                try
                {
                    if (m.WaitOne(i == 0 ? 0 : 250))
                        return m;
                }
                catch (AbandonedMutexException)
                {
                    return m;
                }
                if ((!isRestart) && ActivateRunning())
                {
                    m.Dispose();
                    return null;
                }
                if (DateTime.UtcNow > giveUpAt)
                {
                    m.Dispose();
                    Win32.MessageBoxW(IntPtr.Zero, Params.DisplayName + " is already running, but doesn't respond.", Params.DisplayName, Win32.MB_OK | Win32.MB_ICONERROR);
                    return null;
                }
            }
        }

        /// <summary>
        /// Ask a running instance to bring its window to the front
        /// </summary>
        /// <returns>True if it did, false if there is none (yet), or it is closing</returns>
        bool ActivateRunning()
        {
            var w = Win32.FindWindowExW(Win32.HWND_MESSAGE, IntPtr.Zero, IpcClass, null);
            if (w == IntPtr.Zero)
                return false;
            Win32.GetWindowThreadProcessId(w, out var pid);
            Win32.AllowSetForegroundWindow(pid);
            if (Win32.SendMessageTimeoutW(w, ActivateMessage, IntPtr.Zero, IntPtr.Zero, Win32.SMTO_ABORTIFHUNG, 5000, out var r) == IntPtr.Zero)
                return false;
            return r == new IntPtr(1);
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

        #endregion//Single instance

        #region Window procedures

        void RegisterClasses()
        {
            WindowProc = (h, m, w, l) =>
            {
                try
                {
                    var c = Current;
                    if ((c != null) && c.Windows.TryGetValue(h, out var win))
                        return win.WndProc(m, w, l);
                }
                catch (Exception ex)
                {
                    Current?.OnUiError(ex);
                }
                return Win32.DefWindowProcW(h, m, w, l);
            };
            IpcProc = (h, m, w, l) =>
            {
                try
                {
                    var c = Current;
                    if (c != null)
                    {
                        if (m == UiContext.RunMessage)
                        {
                            c.Ui?.RunQueued();
                            return IntPtr.Zero;
                        }
                        if (m == c.ActivateMessage)
                        {
                            var main = c.Main;
                            if (c.ShuttingDown || (main == null))
                                return IntPtr.Zero;
                            main.Activate();
                            return new IntPtr(1);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Current?.OnUiError(ex);
                }
                return Win32.DefWindowProcW(h, m, w, l);
            };
            var wc = new Win32.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEX>(),
                style = 0x0003, // CS_HREDRAW | CS_VREDRAW
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(WindowProc),
                hInstance = Instance,
                hCursor = Win32.LoadCursorW(IntPtr.Zero, Win32.IDC_ARROW),
                lpszClassName = AppWindow.ClassName,
            };
            Win32.RegisterClassExW(ref wc);
            var ic = new Win32.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(IpcProc),
                hInstance = Instance,
                lpszClassName = IpcClass,
            };
            Win32.RegisterClassExW(ref ic);
        }

        void OnUiError(Exception ex)
        {
            AppHost.WriteError("Unhandled exception in the UI", ex);
            try
            {
                Loader?.Manager?.AddMessage(MessageLevels.Error, $"[{nameof(AppHostWin32)}] Unhandled exception in the UI", ex);
            }
            catch
            {
            }
        }

        #endregion//Window procedures

        #region Start

        async Task Start()
        {
            try
            {
                DevTools = Params.DevTools ?? (Debugger.IsAttached || Args.Contains("devtools"));
                ShellScript = BuildShellScript();
                ReadTheme();
                IconUrl = ExeIcon.GetDataUrl();
                Main = new AppWindow(this, true, IntPtr.Zero, null, true);
                ShowMain();
                Loader.StatusChanged += OnLoaderStatus;
                Loader.RestartRequested += () => Ui.Post(() => BeginShutdown(true));
                Loader.Start();
                Env = await CreateEnvironment();
                if (Env == null)
                {
                    BeginShutdown(false);
                    return;
                }
                await InitMainBrowser();
            }
            catch (Exception ex)
            {
                OnUiError(ex);
                Win32.MessageBoxW(Main?.Hwnd ?? IntPtr.Zero, "Failed to start: " + ex.Message, Params.DisplayName, Win32.MB_OK | Win32.MB_ICONERROR);
                BeginShutdown(false);
            }
        }

        String PlacementFile => Path.Combine(Folders.UserAppFolders[0], "Window.txt");

        void ShowMain()
        {
            if (Params.RememberPlacement && TryLoadPlacement(out var r, out var max))
            {
                Main.SetNormalPlacement(r, max);
                return;
            }
            //  Centered on the primary monitor, at most 90% of its work area
            var mon = Win32.MonitorFromWindow(IntPtr.Zero, Win32.MONITOR_DEFAULTTOPRIMARY);
            var mi = new Win32.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfoW(mon, ref mi))
            {
                uint dpi = 96;
                if ((Win32.GetDpiForMonitor(mon, 0, out var dx, out var _) == 0) && (dx > 0))
                    dpi = dx;
                var wa = mi.rcWork;
                var w = Math.Min((int)(Params.Width * (long)dpi / 96), wa.Width * 9 / 10);
                var h = Math.Min((int)(Params.Height * (long)dpi / 96), wa.Height * 9 / 10);
                var x = wa.Left + (wa.Width - w) / 2;
                var y = wa.Top + (wa.Height - h) / 2;
                Main.SetNormalPlacement(new Win32.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h }, false);
                return;
            }
            Main.Show(Win32.SW_SHOWNORMAL);
        }

        bool TryLoadPlacement(out Win32.RECT r, out bool maximized)
        {
            r = default;
            maximized = false;
            try
            {
                var f = PlacementFile;
                if (!File.Exists(f))
                    return false;
                var v = File.ReadAllText(f).Split(',').Select(x => int.Parse(x.Trim(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                if (v.Length < 5)
                    return false;
                r = new Win32.RECT { Left = v[0], Top = v[1], Right = v[2], Bottom = v[3] };
                maximized = v[4] != 0;
                //  Must be (partly) on a monitor that still exists
                return (r.Width >= 100) && (r.Height >= 100) && (Win32.MonitorFromRect(ref r, Win32.MONITOR_DEFAULTTONULL) != IntPtr.Zero);
            }
            catch
            {
                return false;
            }
        }

        void SavePlacement()
        {
            if ((!Params.RememberPlacement) || (Main == null))
                return;
            try
            {
                var r = Main.GetNormalPlacement(out var max);
                var f = PlacementFile;
                Directory.CreateDirectory(Path.GetDirectoryName(f));
                File.WriteAllText(f, String.Join(",", r.Left, r.Top, r.Right, r.Bottom, max ? 1 : 0));
            }
            catch (Exception ex)
            {
                AppHost.WriteError("Failed to save the window position", ex);
            }
        }

        async Task<CoreWebView2Environment> CreateEnvironment()
        {
            var fixedRuntime = Path.Combine(EnvInfo.ExecutableDir, "WebView2");
            String browserFolder = File.Exists(Path.Combine(fixedRuntime, "msedgewebview2.exe")) ? fixedRuntime : null;
            var userData = Path.Combine(Folders.UserAppFolders[0], "WebView2");
            try
            {
                Directory.CreateDirectory(userData);
                //  The options would replace the arguments of the standard WebView2 variable (ex: "--remote-debugging-port=9222" for automated tests), so pass them on
                var o = new CoreWebView2EnvironmentOptions();
                var args = Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS");
                if (!String.IsNullOrWhiteSpace(args))
                    o.AdditionalBrowserArguments = args;
                return await CoreWebView2Environment.CreateAsync(browserFolder, userData, o);
            }
            catch (WebView2RuntimeNotFoundException)
            {
                var r = Win32.MessageBoxW(Main?.Hwnd ?? IntPtr.Zero,
                    Params.DisplayName + " needs the Microsoft Edge WebView2 Runtime, which isn't installed.\n\nOpen the download page?",
                    Params.DisplayName, Win32.MB_YESNO | Win32.MB_ICONERROR);
                if (r == Win32.IDYES)
                    OpenExternal("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
                return null;
            }
            catch (Exception ex)
            {
                AppHost.WriteError("Failed to create the WebView2 environment", ex);
                Win32.MessageBoxW(Main?.Hwnd ?? IntPtr.Zero, "Failed to start the web browser: " + ex.Message, Params.DisplayName, Win32.MB_OK | Win32.MB_ICONERROR);
                return null;
            }
        }

        async Task InitMainBrowser()
        {
            AppStarted = false;
            LoadingReady = false;
            var core = await Main.CreateBrowser(Env);
            if (ShuttingDown)
                return;
            if (Win32.IsWindowVisible(Main.Hwnd))
                Main.Controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
            var s = Loader.Status;
            if (s.Loaded)
                NavigateToApp(s.Url);
            else
                core.NavigateToString(LoadingPage.Build(Params, IconUrl));
        }

        String BuildShellScript() => AppShell.BuildScript(Params, "WebView2", Params.CustomTitleBar);

        #endregion//Start

        #region Loading

        void OnLoaderStatus()
        {
            if (Interlocked.Exchange(ref StatusPending, 1) == 0)
                Ui.Post(ShowStatus);
        }

        void ShowStatus()
        {
            Interlocked.Exchange(ref StatusPending, 0);
            var core = Main?.Core;
            if (ShuttingDown || (core == null) || AppStarted)
                return;
            var s = Loader.Status;
            if (s.Loaded)
            {
                NavigateToApp(s.Url);
                return;
            }
            if (LoadingReady)
                _ = core.ExecuteScriptAsync(LoadingPage.UpdateScript(s));
        }

        void NavigateToApp(String url)
        {
            AppStarted = true;
            ClearHistoryPending = true;
            AppOrigin = new Uri(url);
            HomeUrl = url;
            Main.ServeInProcess();
            Main.Core.Navigate(url);
            Main.UpdateNavigation();
        }

        public void OnNavigationCompleted(AppWindow w, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (w != Main)
                return;
            if (AppStarted)
            {
                //  The loading screen is the first history entry: remove it when the start page is shown (Back is disabled on the start page)
                if (ClearHistoryPending && IsAppOrigin(w.Core?.Source))
                {
                    ClearHistoryPending = false;
                    _ = w.ClearHistory();
                }
                return;
            }
            if (LoadingReady)
                return;
            LoadingReady = true;
            ShowStatus();
        }

        #endregion//Loading

        #region In process http server

        /// <summary>
        /// A request of the browser for the origin of the in process server: read it (on the UI thread), process it on the thread pool and respond on the UI thread
        /// (the browser waits, other requests go on meanwhile, ex: long polls for push messages)
        /// </summary>
        public void OnWebResourceRequested(AppWindow w, CoreWebView2WebResourceRequestedEventArgs e)
        {
            var server = Loader.InProcessServer;
            if ((server == null) || ShuttingDown)
                return;
            var r = e.Request;
            var method = r.Method;
            var url = r.Uri;
            if (!server.IsOwnUrl(url))
                return;
            var headers = new List<KeyValuePair<String, String>>();
            foreach (var h in r.Headers)
                headers.Add(h);
            var content = r.Content;
            var deferral = e.GetDeferral();
            _ = Task.Run(async () =>
            {
                AppHttpResponse res;
                MemoryStream body = null;
                try
                {
                    if (content != null)
                    {
                        body = new MemoryStream();
                        content.CopyTo(body);
                        body.Position = 0;
                    }
                    res = await server.Process(method, url, headers, body).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppHost.WriteError("Failed to process " + method + " " + url, ex);
                    res = new AppHttpResponse { Status = 500 };
                }
                finally
                {
                    body?.Dispose();
                }
                Ui.Post(() =>
                {
                    try
                    {
                        var env = Env;
                        if ((env != null) && !ShuttingDown)
                            e.Response = env.CreateWebResourceResponse(res.Body, res.Status, res.ReasonPhrase, GetHeaders(res, method));
                    }
                    catch (Exception ex)
                    {
                        //  The browser (or window) was closed meanwhile
                        AppHost.WriteError("Failed to respond to " + method + " " + url, ex);
                    }
                    finally
                    {
                        try
                        {
                            deferral.Complete();
                        }
                        catch
                        {
                        }
                    }
                });
            });
        }

        /// <summary>
        /// The response headers as WebView2 wants them ("name: value" lines), Content-Length is the length of the body (except for HEAD)
        /// </summary>
        static String GetHeaders(AppHttpResponse res, String method)
        {
            var isHead = String.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
            var sb = new System.Text.StringBuilder();
            foreach (var h in res.Headers)
            {
                if ((!isHead) && String.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (String.IsNullOrEmpty(h.Key) || (h.Value == null) || (h.Value.IndexOfAny(['\r', '\n']) >= 0))
                    continue;
                sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
            }
            if (!isHead)
                sb.Append("Content-Length: ").Append(res.Body?.Length ?? 0).Append("\r\n");
            return sb.ToString();
        }

        #endregion//In process http server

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

        static void OpenExternal(String url)
        {
            try
            {
                Win32.ShellExecuteW(IntPtr.Zero, "open", url, null, null, Win32.SW_SHOWNORMAL);
            }
            catch
            {
            }
        }

        /// <summary>
        /// The main window stays on the site of the application: a link (that the user clicks) to another site opens in the default browser.
        /// Other navigations to other sites are allowed (ex: a sign in that redirects to a provider and back), going back to the loading screen isn't.
        /// </summary>
        public void OnNavigationStarting(AppWindow w, CoreWebView2NavigationStartingEventArgs e)
        {
            if ((w != Main) || !AppStarted)
                return;
            var url = e.Uri ?? "";
            if (IsAppOrigin(url))
                return;
            if (IsHttp(url))
            {
                if (e.IsUserInitiated && Params.ExternalLinksInBrowser)
                {
                    e.Cancel = true;
                    OpenExternal(url);
                }
                return;
            }
            //  The loading page is the first history entry (data:), never go back to it
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
                e.Cancel = true;
        }

        /// <summary>
        /// A page opens a window (window.open, a link with a target, "Open link in new window"): pages of the application and pop ups (ex: an external sign in)
        /// open in a new window of the application (that shares the session and keeps window.opener), other sites in the default browser.
        /// </summary>
        public async void OnNewWindow(AppWindow opener, CoreWebView2NewWindowRequestedEventArgs e)
        {
            if (ShuttingDown || (Env == null))
            {
                e.Handled = true;
                return;
            }
            var url = e.Uri ?? "";
            var f = e.WindowFeatures;
            bool popup = f.HasPosition || f.HasSize;
            if ((!popup) && Params.ExternalLinksInBrowser && IsHttp(url) && !IsAppOrigin(url))
            {
                e.Handled = true;
                OpenExternal(url);
                return;
            }
            var deferral = e.GetDeferral();
            try
            {
                var w = new AppWindow(this, false, popup ? opener.Hwnd : IntPtr.Zero, GetNewWindowRect(opener, f), !popup);
                var core = await w.CreateBrowser(Env);
                e.NewWindow = core;
                e.Handled = true;
                w.Show(Win32.SW_SHOW);
            }
            catch (Exception ex)
            {
                OnUiError(ex);
                e.Handled = true;
            }
            finally
            {
                deferral.Complete();
            }
        }

        /// <summary>
        /// Downloads waiting for their "Save as" dialog (one dialog at a time)
        /// </summary>
        readonly Queue<Action> PendingSaves = new Queue<Action>();

        /// <summary>
        /// A "Save as" dialog is open
        /// </summary>
        bool SaveDialogOpen;

        /// <summary>
        /// The folder that a download was last saved to (this run, the OS remembers it between runs)
        /// </summary>
        String LastSaveFolder;

        /// <summary>
        /// Show the queued "Save as" dialogs, one after the other (a download that starts while a dialog is open waits for it)
        /// </summary>
        void ShowPendingSaves()
        {
            if (SaveDialogOpen)
                return;
            SaveDialogOpen = true;
            try
            {
                while (PendingSaves.TryDequeue(out var a))
                    a();
            }
            finally
            {
                SaveDialogOpen = false;
            }
        }

        /// <summary>
        /// A download starts (<see cref="AppParams.SaveAsDialog"/>): ask where to save it, like "Save as" in a native application.
        /// The browser's download list isn't shown; a download that fails is reported in a message box.
        /// </summary>
        public void OnDownloadStarting(AppWindow win, CoreWebView2DownloadStartingEventArgs e)
        {
            e.Handled = true;
            var deferral = e.GetDeferral();
            var suggested = e.ResultFilePath;
            var op = e.DownloadOperation;
            PendingSaves.Enqueue(() =>
            {
                try
                {
                    var path = (ShuttingDown || win.Destroyed) ? null : SaveDialog.Show(win.Hwnd, suggested, LastSaveFolder);
                    if (path == null)
                    {
                        e.Cancel = true;
                        return;
                    }
                    LastSaveFolder = Path.GetDirectoryName(path);
                    e.ResultFilePath = path;
                    op.StateChanged += (o, _) =>
                    {
                        if ((op.State != CoreWebView2DownloadState.Interrupted) || ShuttingDown)
                            return;
                        var r = op.InterruptReason;
                        if ((r == CoreWebView2DownloadInterruptReason.UserCanceled) || (r == CoreWebView2DownloadInterruptReason.UserShutdown))
                            return;
                        var owner = (win.Destroyed ? Main : win)?.Hwnd ?? IntPtr.Zero;
                        Win32.MessageBoxW(owner, "Couldn't save \"" + path + "\":\n" + GetInterruptText(r), Params.DisplayName, Win32.MB_OK | Win32.MB_ICONERROR);
                    };
                }
                catch (Exception ex)
                {
                    e.Cancel = true;
                    OnUiError(ex);
                }
                finally
                {
                    deferral.Complete();
                }
            });
            //  Show the modal dialog after the browser event has returned
            Ui.Post(ShowPendingSaves);
        }

        /// <summary>
        /// A readable reason why a download failed
        /// </summary>
        static String GetInterruptText(CoreWebView2DownloadInterruptReason r)
        {
            switch (r)
            {
                case CoreWebView2DownloadInterruptReason.FileAccessDenied: return "Access is denied.";
                case CoreWebView2DownloadInterruptReason.FileNoSpace: return "There isn't enough free space on the disk.";
                case CoreWebView2DownloadInterruptReason.FileNameTooLong: return "The file name is too long.";
                case CoreWebView2DownloadInterruptReason.FileTooLarge: return "The file is too large for the disk.";
                case CoreWebView2DownloadInterruptReason.FileTransientError: return "The file is in use or the disk is busy.";
                case CoreWebView2DownloadInterruptReason.FileBlockedByPolicy:
                case CoreWebView2DownloadInterruptReason.FileSecurityCheckFailed:
                case CoreWebView2DownloadInterruptReason.FileMalicious: return "The file was blocked by a security check.";
                case CoreWebView2DownloadInterruptReason.NetworkFailed:
                case CoreWebView2DownloadInterruptReason.NetworkTimeout:
                case CoreWebView2DownloadInterruptReason.NetworkDisconnected:
                case CoreWebView2DownloadInterruptReason.NetworkServerDown: return "The connection to the server failed.";
                case CoreWebView2DownloadInterruptReason.ServerUnauthorized:
                case CoreWebView2DownloadInterruptReason.ServerForbidden: return "The server refused the download.";
                case CoreWebView2DownloadInterruptReason.ServerBadContent: return "The server doesn't have the file.";
                default: return "The download failed (" + r + ").";
            }
        }

        /// <summary>
        /// The window rectangle of a new window: the requested size and position (css pixels of the content) or centered over the opener
        /// </summary>
        static Win32.RECT? GetNewWindowRect(AppWindow opener, CoreWebView2WindowFeatures f)
        {
            if (!(f.HasSize || f.HasPosition))
                return null;
            var dpi = Win32.GetDpiForWindow(opener.Hwnd);
            if (dpi == 0)
                dpi = 96;
            int S(uint v) => (int)((v * (long)dpi + 48) / 96);
            Win32.GetWindowRect(opener.Hwnd, out var o);
            var r = new Win32.RECT { Right = f.HasSize ? S(f.Width) : o.Width * 3 / 4, Bottom = f.HasSize ? S(f.Height) : o.Height * 3 / 4 };
            Win32.AdjustWindowRectExForDpi(ref r, Win32.WS_OVERLAPPEDWINDOW, false, 0, dpi);
            int w = r.Width, h = r.Height;
            int x, y;
            if (f.HasPosition)
            {
                x = S(f.Left);
                y = S(f.Top);
            }
            else
            {
                x = o.Left + (o.Width - w) / 2;
                y = o.Top + (o.Height - h) / 2;
            }
            return new Win32.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
        }

        public async void OnProcessFailed(AppWindow w, CoreWebView2ProcessFailedEventArgs e)
        {
            if (ShuttingDown)
                return;
            try
            {
                switch (e.ProcessFailedKind)
                {
                    case CoreWebView2ProcessFailedKind.RenderProcessExited:
                    case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
                        w.Core?.Reload();
                        break;
                    case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                        if (w != Main)
                        {
                            w.Close();
                            break;
                        }
                        if (Recovering)
                            break;
                        //  The browser is gone: start a new one (at the start page)
                        Recovering = true;
                        try
                        {
                            Main.CloseBrowser();
                            Env = await CreateEnvironment();
                            if (Env == null)
                            {
                                BeginShutdown(false);
                                break;
                            }
                            await InitMainBrowser();
                        }
                        finally
                        {
                            Recovering = false;
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                OnUiError(ex);
            }
        }

        #endregion//Navigation

        #region Theme

        void ReadTheme()
        {
            bool dark = false;
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                dark = (k?.GetValue("AppsUseLightTheme") is int v) && (v == 0);
            }
            catch
            {
            }
            Dark = dark;
            //  Same as the loading page
            BackColor = dark ? System.Drawing.Color.FromArgb(0x20, 0x20, 0x20) : System.Drawing.Color.FromArgb(0xf3, 0xf3, 0xf3);
            BackColorRef = (uint)(BackColor.R | (BackColor.G << 8) | (BackColor.B << 16));
        }

        /// <summary>
        /// The OS theme changed: update the windows
        /// </summary>
        public void UpdateTheme()
        {
            var was = Dark;
            ReadTheme();
            if (was == Dark)
                return;
            foreach (var w in Windows.Values.ToArray())
                w.ApplyTheme();
        }

        #endregion//Theme

        #region Close

        /// <summary>
        /// Get the descriptions of the unsaved edits of the page (Sw.Page.DirtyTexts, includes the pages in frames)
        /// </summary>
        static async Task<String[]> GetDirtyTexts(CoreWebView2 core)
        {
            try
            {
                var t = core.ExecuteScriptAsync(AppShell.DirtyTextsScript);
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
                var core = Main.Core;
                if (AppStarted && Params.ConfirmCloseWhenDirty && (core != null))
                {
                    var texts = await GetDirtyTexts(core);
                    if (texts.Length > 0)
                    {
                        var msg = AppShell.CloseWithoutSavingText(texts);
                        if (Win32.MessageBoxW(Main.Hwnd, msg, Params.DisplayName, Win32.MB_YESNO | Win32.MB_ICONWARNING | Win32.MB_DEFBUTTON2) != Win32.IDYES)
                            return;
                    }
                }
                BeginShutdown(false);
            }
            catch (Exception ex)
            {
                OnUiError(ex);
                BeginShutdown(false);
            }
            finally
            {
                Closing = false;
            }
        }

        /// <summary>
        /// Close all windows, dispose the services (on a background thread) and end the message loop, optionally start the application again
        /// </summary>
        void BeginShutdown(bool restart)
        {
            if (ShuttingDown)
                return;
            ShuttingDown = true;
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
                ui.Post(() => Win32.PostQuitMessage(0));
            });
        }

        #endregion//Close
    }
}
