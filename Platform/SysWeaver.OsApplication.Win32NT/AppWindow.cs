using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// A top level Win32 window that hosts a WebView2 browser: the main window or a window opened by a page (a pop up, a link to a new window).
    /// All members must be used on the UI thread.
    /// </summary>
    sealed class AppWindow
    {
        /// <summary>
        /// The window class of the application windows
        /// </summary>
        public const String ClassName = "SysWeaver.OsApplication.Window";

        /// <summary>
        /// Create the window (hidden)
        /// </summary>
        /// <param name="host">The application host</param>
        /// <param name="isMain">True for the main window</param>
        /// <param name="owner">The owner window (a pop up stays above it), zero for none</param>
        /// <param name="bounds">The window rectangle (physical pixels), null for the default</param>
        /// <param name="navigation">True to have the Back, Forward, Reload and Home buttons in the title bar (see <see cref="AppParams.CustomTitleBar"/>)</param>
        public AppWindow(AppHostWin32 host, bool isMain, IntPtr owner, Win32.RECT? bounds, bool navigation)
        {
            Host = host;
            IsMain = isMain;
            int x = Win32.CW_USEDEFAULT, y = Win32.CW_USEDEFAULT, w = Win32.CW_USEDEFAULT, h = Win32.CW_USEDEFAULT;
            if (bounds.HasValue)
            {
                var b = bounds.Value;
                x = b.Left;
                y = b.Top;
                w = b.Width;
                h = b.Height;
            }
            else
            {
                var dpi = Win32.GetDpiForSystem();
                w = Scale(host.Params.Width, dpi);
                h = Scale(host.Params.Height, dpi);
            }
            var hwnd = Win32.CreateWindowExW(0, ClassName, host.Params.DisplayName, Win32.WS_OVERLAPPEDWINDOW | Win32.WS_CLIPCHILDREN, x, y, w, h, owner, IntPtr.Zero, host.Instance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
                throw new Exception("Failed to create a window, error: " + Marshal.GetLastWin32Error());
            Hwnd = hwnd;
            host.Windows[hwnd] = this;
            UpdateIcons();
            if (host.Params.CustomTitleBar)
                Bar = new TitleBar(this, navigation);
            ApplyTheme();
            //  The window was created before its messages reached this object: compute the frame again (without the caption of the OS)
            if (Bar != null)
                Win32.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_NOOWNERZORDER | Win32.SWP_FRAMECHANGED);
        }

        public readonly AppHostWin32 Host;
        public readonly bool IsMain;
        public readonly IntPtr Hwnd;
        public CoreWebView2Controller Controller { get; private set; }
        public CoreWebView2 Core { get; private set; }

        /// <summary>
        /// The title bar drawn by the application, null for the one of the OS
        /// </summary>
        readonly TitleBar Bar;

        IntPtr BigIcon;
        public bool Destroyed { get; private set; }

        /// <summary>
        /// The small window icon (for the current DPI)
        /// </summary>
        public IntPtr SmallIcon { get; private set; }

        /// <summary>
        /// The brush of the background color
        /// </summary>
        public IntPtr BackBrush { get; private set; }

        public static int Scale(int v, uint dpi) => (int)((v * (long)dpi + 48) / 96);

        public uint Dpi
        {
            get
            {
                var d = Win32.GetDpiForWindow(Hwnd);
                return d == 0 ? 96 : d;
            }
        }

        #region Browser

        /// <summary>
        /// The context menu items that a web browser has but an application doesn't need (by name, see CoreWebView2ContextMenuItem.Name)
        /// </summary>
        static readonly HashSet<String> RemovedMenuItems = new HashSet<string>(StringComparer.Ordinal)
        {
            "back", "forward", "reload", "saveAs", "print", "createQrCode", "share", "webCapture", "viewPageSource", "copyLinkToHighlight",
        };

        /// <summary>
        /// Create the browser in this window
        /// </summary>
        /// <param name="env">The browser environment</param>
        /// <returns>The browser (not navigated)</returns>
        public async Task<CoreWebView2> CreateBrowser(CoreWebView2Environment env)
        {
            var c = await env.CreateCoreWebView2ControllerAsync(Hwnd);
            if (Destroyed)
            {
                c.Close();
                throw new ObjectDisposedException("The window was closed");
            }
            Controller = c;
            var core = c.CoreWebView2;
            Core = core;
            c.DefaultBackgroundColor = Host.BackColor;
            ResizeBrowser();
            c.IsVisible = !Win32.IsIconic(Hwnd);

            var s = core.Settings;
            s.AreDevToolsEnabled = Host.DevTools;
            s.AreDefaultContextMenusEnabled = true;
            s.AreDefaultScriptDialogsEnabled = true;
            s.AreBrowserAcceleratorKeysEnabled = true;
            s.IsStatusBarEnabled = false;
            s.IsZoomControlEnabled = true;
            s.IsPinchZoomEnabled = false;
            s.IsSwipeNavigationEnabled = false;
            s.AreHostObjectsAllowed = false;
            s.IsPasswordAutosaveEnabled = false;
            s.IsBuiltInErrorPageEnabled = true;

            await core.AddScriptToExecuteOnDocumentCreatedAsync(Host.ShellScript);

            core.DocumentTitleChanged += (o, e) =>
            {
                var t = Core?.DocumentTitle;
                Win32.SetWindowTextW(Hwnd, String.IsNullOrWhiteSpace(t) || t.StartsWith("data:", StringComparison.Ordinal) ? Host.Params.DisplayName : t);
            };
            core.ContainsFullScreenElementChanged += (o, e) =>
            {
                FullScreenByElement = Core?.ContainsFullScreenElement ?? false;
                UpdateFullScreen();
            };
            core.NewWindowRequested += (o, e) => Host.OnNewWindow(this, e);
            if (Host.Params.SaveAsDialog)
                core.DownloadStarting += (o, e) => Host.OnDownloadStarting(this, e);
            core.WindowCloseRequested += (o, e) =>
            {
                if (IsMain)
                    Win32.PostMessageW(Hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                else
                    Close();
            };
            core.NavigationStarting += (o, e) =>
            {
                Host.OnNavigationStarting(this, e);
                if (!e.Cancel)
                    SetLoading(true);
            };
            core.NavigationCompleted += (o, e) =>
            {
                SetLoading(false);
                Host.OnNavigationCompleted(this, e);
            };
            core.HistoryChanged += (o, e) => UpdateNavigation();
            core.ProcessFailed += (o, e) => Host.OnProcessFailed(this, e);
            core.PermissionRequested += (o, e) =>
            {
                //  The application's own pages may read the clipboard (paste buttons) without asking
                if ((e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead) && Host.IsAppOrigin(e.Uri))
                    e.State = CoreWebView2PermissionState.Allow;
                //  The application's own pages may start several downloads (ex: after an api call, when the click is long gone), each is confirmed with a "Save as" dialog
                if ((e.PermissionKind == CoreWebView2PermissionKind.MultipleAutomaticDownloads) && Host.Params.SaveAsDialog && Host.IsAppOrigin(e.Uri))
                    e.State = CoreWebView2PermissionState.Allow;
            };
            core.ContextMenuRequested += (o, e) => FilterMenu(e.MenuItems);
            c.AcceleratorKeyPressed += (o, e) =>
            {
                if ((e.KeyEventKind != CoreWebView2KeyEventKind.KeyDown) && (e.KeyEventKind != CoreWebView2KeyEventKind.SystemKeyDown))
                    return;
                switch (e.VirtualKey)
                {
                    case 0x7A: // F11: full screen
                        e.Handled = true;
                        if (e.PhysicalKeyStatus.WasKeyDown == 0)
                            ToggleFullScreen();
                        break;
                    case 0x24: // Alt+Home: the start page
                        if (e.KeyEventKind == CoreWebView2KeyEventKind.SystemKeyDown)
                        {
                            e.Handled = true;
                            if ((e.PhysicalKeyStatus.WasKeyDown == 0) && CanGoHome)
                                GoHome();
                        }
                        break;
                    case 0x73: // Alt+F4: close the window (the browser doesn't pass it on)
                        if (e.KeyEventKind == CoreWebView2KeyEventKind.SystemKeyDown)
                        {
                            e.Handled = true;
                            Win32.PostMessageW(Hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        }
                        break;
                }
            };
            //  Tab past the last (or before the first) element of the page: stay in the page (the browser is the only thing in the window)
            c.MoveFocusRequested += (o, e) =>
            {
                e.Handled = true;
                Controller?.MoveFocus(e.Reason);
            };
            ServeInProcess();
            return core;
        }

        String ServedOrigin;

        /// <summary>
        /// Hand the requests for the origin of the in process http server (if there is one) to the host.
        /// Called when the browser is created and when the services are loaded (the server may be created after the browser).
        /// </summary>
        public void ServeInProcess()
        {
            var core = Core;
            var origin = Host.InProcessOrigin;
            if ((core == null) || (origin == null) || (ServedOrigin == origin))
                return;
            ServedOrigin = origin;
            core.AddWebResourceRequestedFilter(origin + "*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (o, e) => Host.OnWebResourceRequested(this, e);
        }

        static void FilterMenu(IList<CoreWebView2ContextMenuItem> items)
        {
            for (int i = items.Count - 1; i >= 0; --i)
            {
                var it = items[i];
                if (RemovedMenuItems.Contains(it.Name))
                {
                    items.RemoveAt(i);
                    continue;
                }
                if (it.Kind == CoreWebView2ContextMenuItemKind.Submenu)
                    FilterMenu(it.Children);
            }
            //  No separator first, last or next to another
            for (int i = items.Count - 1; i >= 0; --i)
            {
                if (items[i].Kind != CoreWebView2ContextMenuItemKind.Separator)
                    continue;
                if ((i == 0) || (i == items.Count - 1) || (items[i - 1].Kind == CoreWebView2ContextMenuItemKind.Separator))
                    items.RemoveAt(i);
            }
        }

        /// <summary>
        /// Close the browser (the window stays)
        /// </summary>
        public void CloseBrowser()
        {
            var c = Controller;
            Controller = null;
            Core = null;
            if (c == null)
                return;
            try
            {
                c.Close();
            }
            catch
            {
            }
        }

        void ResizeBrowser()
        {
            var c = Controller;
            if (c == null)
                return;
            Win32.GetClientRect(Hwnd, out var r);
            var top = Math.Min(Bar?.Height ?? 0, r.Height);
            c.Bounds = new System.Drawing.Rectangle(0, top, r.Width, r.Height - top);
        }

        #endregion//Browser

        #region Navigation

        /// <summary>
        /// True while the page loads (the Reload button is a Stop button)
        /// </summary>
        public bool IsLoading { get; private set; }

        public bool CanGoBack { get; private set; }

        public bool CanGoForward { get; private set; }

        /// <summary>
        /// The browser shows the application (not the loading screen)
        /// </summary>
        bool ShowsApp => (Core != null) && ((!IsMain) || Host.IsAppStarted);

        public bool CanReload => ShowsApp;

        public bool CanGoHome => ShowsApp && (Host.HomeUrl != null);

        void SetLoading(bool loading)
        {
            if (IsLoading == loading)
                return;
            IsLoading = loading;
            UpdateNavigation();
        }

        /// <summary>
        /// Update the navigation buttons (the history changed, the application started ...)
        /// </summary>
        public void UpdateNavigation()
        {
            var core = Core;
            var app = ShowsApp;
            CanGoBack = app && core.CanGoBack;
            CanGoForward = app && core.CanGoForward;
            Bar?.OnNavigationChanged();
        }

        public void GoBack()
        {
            if (CanGoBack)
                Core?.GoBack();
        }

        public void GoForward()
        {
            if (CanGoForward)
                Core?.GoForward();
        }

        public void ReloadOrStop()
        {
            var core = Core;
            if (core == null)
                return;
            if (IsLoading)
                core.Stop();
            else
                core.Reload();
        }

        public void GoHome()
        {
            var url = Host.HomeUrl;
            if (CanGoHome && (url != null))
                Core.Navigate(url);
        }

        /// <summary>
        /// Remove all history entries but the current page (the loading screen before the start page)
        /// </summary>
        public async Task ClearHistory()
        {
            var core = Core;
            if (core == null)
                return;
            try
            {
                await core.CallDevToolsProtocolMethodAsync("Page.resetNavigationHistory", "{}");
            }
            catch (Exception ex)
            {
                AppHost.WriteError("Failed to clear the navigation history", ex);
            }
            UpdateNavigation();
        }

        #endregion//Navigation

        #region Window

        /// <summary>
        /// Show the window
        /// </summary>
        /// <param name="cmd">The show command, ex: <see cref="Win32.SW_SHOW"/></param>
        public void Show(int cmd) => Win32.ShowWindow(Hwnd, cmd);

        /// <summary>
        /// Bring the window to the front (restored if minimized)
        /// </summary>
        public void Activate()
        {
            if (Win32.IsIconic(Hwnd))
                Win32.ShowWindow(Hwnd, Win32.SW_RESTORE);
            else if (!Win32.IsWindowVisible(Hwnd))
                Win32.ShowWindow(Hwnd, Win32.SW_SHOW);
            Win32.SetForegroundWindow(Hwnd);
        }

        /// <summary>
        /// Close the browser and destroy the window
        /// </summary>
        public void Close()
        {
            if (Destroyed)
                return;
            CloseBrowser();
            Win32.DestroyWindow(Hwnd);
        }

        /// <summary>
        /// Use the colors of the current theme (light or dark) for the title bar and the background
        /// </summary>
        public void ApplyTheme()
        {
            int dark = Host.Dark ? 1 : 0;
            Win32.DwmSetWindowAttribute(Hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            var old = BackBrush;
            BackBrush = Win32.CreateSolidBrush(Host.BackColorRef);
            if (old != IntPtr.Zero)
                Win32.DeleteObject(old);
            var c = Controller;
            if (c != null)
                c.DefaultBackgroundColor = Host.BackColor;
            Bar?.ApplyTheme();
        }

        void UpdateIcons()
        {
            var dpi = Dpi;
            var big = ExeIcon.Create(Win32.GetSystemMetricsForDpi(Win32.SM_CXICON, dpi));
            var small = ExeIcon.Create(Win32.GetSystemMetricsForDpi(Win32.SM_CXSMICON, dpi));
            Win32.SendMessageW(Hwnd, Win32.WM_SETICON, new IntPtr(Win32.ICON_BIG), big);
            Win32.SendMessageW(Hwnd, Win32.WM_SETICON, new IntPtr(Win32.ICON_SMALL), small);
            if (BigIcon != IntPtr.Zero)
                Win32.DestroyIcon(BigIcon);
            if (SmallIcon != IntPtr.Zero)
                Win32.DestroyIcon(SmallIcon);
            BigIcon = big;
            SmallIcon = small;
            Bar?.Invalidate();
        }

        bool FullScreenByElement;
        bool FullScreenByKey;
        /// <summary>
        /// True while the window is full screen (no frame, no title bar)
        /// </summary>
        public bool IsFullScreen { get; private set; }
        IntPtr SavedStyle;
        Win32.WINDOWPLACEMENT SavedPlacement;

        void ToggleFullScreen()
        {
            if (IsFullScreen)
            {
                FullScreenByKey = false;
                if (FullScreenByElement)
                    _ = Core?.ExecuteScriptAsync("document.fullscreenElement && document.exitFullscreen()");
                FullScreenByElement = false;
            }
            else
            {
                FullScreenByKey = true;
            }
            UpdateFullScreen();
        }

        /// <summary>
        /// Full screen (no frame, covers the monitor) while the page shows an element full screen, or F11 was pressed
        /// </summary>
        void UpdateFullScreen()
        {
            var want = FullScreenByElement || FullScreenByKey;
            if (want == IsFullScreen)
                return;
            IsFullScreen = want;
            if (want)
            {
                SavedStyle = Win32.GetWindowLongPtrW(Hwnd, Win32.GWL_STYLE);
                SavedPlacement = GetPlacement();
                var mi = new Win32.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFO>() };
                Win32.GetMonitorInfoW(Win32.MonitorFromWindow(Hwnd, Win32.MONITOR_DEFAULTTONEAREST), ref mi);
                var style = ((ulong)SavedStyle & ~(ulong)Win32.WS_OVERLAPPEDWINDOW) | Win32.WS_POPUP;
                Win32.SetWindowLongPtrW(Hwnd, Win32.GWL_STYLE, (IntPtr)(long)style);
                var r = mi.rcMonitor;
                Win32.SetWindowPos(Hwnd, Win32.HWND_TOP, r.Left, r.Top, r.Width, r.Height, Win32.SWP_NOOWNERZORDER | Win32.SWP_FRAMECHANGED);
            }
            else
            {
                Win32.SetWindowLongPtrW(Hwnd, Win32.GWL_STYLE, SavedStyle);
                var p = SavedPlacement;
                Win32.SetWindowPlacement(Hwnd, ref p);
                Win32.SetWindowPos(Hwnd, IntPtr.Zero, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOOWNERZORDER | Win32.SWP_FRAMECHANGED);
            }
        }

        Win32.WINDOWPLACEMENT GetPlacement()
        {
            var p = new Win32.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<Win32.WINDOWPLACEMENT>() };
            Win32.GetWindowPlacement(Hwnd, ref p);
            return p;
        }

        /// <summary>
        /// Get the restored (normal) position of the window, and if it is maximized (the placement before full screen when full screen)
        /// </summary>
        public Win32.RECT GetNormalPlacement(out bool maximized)
        {
            var p = IsFullScreen ? SavedPlacement : GetPlacement();
            maximized = p.showCmd == Win32.SW_SHOWMAXIMIZED;
            return p.rcNormalPosition;
        }

        /// <summary>
        /// Set the restored (normal) position of the window, and show it (maximized or normal)
        /// </summary>
        public void SetNormalPlacement(Win32.RECT r, bool maximized)
        {
            var p = GetPlacement();
            p.rcNormalPosition = r;
            p.showCmd = maximized ? (uint)Win32.SW_SHOWMAXIMIZED : Win32.SW_SHOWNORMAL;
            p.flags = 0;
            Win32.SetWindowPlacement(Hwnd, ref p);
        }

        /// <summary>
        /// Handle a window message
        /// </summary>
        public IntPtr WndProc(uint msg, IntPtr wParam, IntPtr lParam)
        {
            if ((Bar != null) && Bar.OnMessage(msg, wParam, lParam, out var handled))
                return handled;
            switch (msg)
            {
                case Win32.WM_SIZE:
                    {
                        Bar?.OnSize();
                        var c = Controller;
                        if (c != null)
                        {
                            if ((int)wParam == Win32.SIZE_MINIMIZED)
                            {
                                c.IsVisible = false;
                            }
                            else
                            {
                                ResizeBrowser();
                                if (!c.IsVisible)
                                    c.IsVisible = true;
                            }
                        }
                        break;
                    }
                case Win32.WM_MOVE:
                case Win32.WM_MOVING:
                    Controller?.NotifyParentWindowPositionChanged();
                    break;
                case Win32.WM_SETFOCUS:
                    Controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
                    return IntPtr.Zero;
                case Win32.WM_ERASEBKGND:
                    {
                        Win32.GetClientRect(Hwnd, out var r);
                        r.Top = Math.Min(Bar?.Height ?? 0, r.Bottom); // The title bar is drawn when painting
                        Win32.FillRect(wParam, ref r, BackBrush);
                        return new IntPtr(1);
                    }
                case Win32.WM_GETMINMAXINFO:
                    if (!IsFullScreen)
                    {
                        var dpi = Dpi;
                        var mmi = Marshal.PtrToStructure<Win32.MINMAXINFO>(lParam);
                        mmi.ptMinTrackSize.X = Scale(Host.Params.MinWidth, dpi);
                        mmi.ptMinTrackSize.Y = Scale(Host.Params.MinHeight, dpi);
                        Marshal.StructureToPtr(mmi, lParam, false);
                        return IntPtr.Zero;
                    }
                    break;
                case Win32.WM_DPICHANGED:
                    {
                        var r = Marshal.PtrToStructure<Win32.RECT>(lParam);
                        Bar?.OnDpiChanged();
                        Win32.SetWindowPos(Hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                        UpdateIcons();
                        return IntPtr.Zero;
                    }
                case Win32.WM_SETTINGCHANGE:
                    if ((lParam != IntPtr.Zero) && (Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet"))
                        Host.UpdateTheme();
                    break;
                case Win32.WM_CLOSE:
                    Host.OnCloseRequested(this);
                    return IntPtr.Zero;
                case Win32.WM_DESTROY:
                    Destroyed = true;
                    CloseBrowser();
                    Host.Windows.Remove(Hwnd);
                    if (BigIcon != IntPtr.Zero)
                        Win32.DestroyIcon(BigIcon);
                    if (SmallIcon != IntPtr.Zero)
                        Win32.DestroyIcon(SmallIcon);
                    if (BackBrush != IntPtr.Zero)
                        Win32.DeleteObject(BackBrush);
                    BigIcon = IntPtr.Zero;
                    SmallIcon = BackBrush = IntPtr.Zero;
                    Bar?.Dispose();
                    break;
            }
            return Win32.DefWindowProcW(Hwnd, msg, wParam, lParam);
        }

        #endregion//Window
    }
}
