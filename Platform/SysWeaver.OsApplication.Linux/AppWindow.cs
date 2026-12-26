using System;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// A GTK window with a WebKitGTK web view.
    /// With <see cref="AppParams.CustomTitleBar"/> the window has a header bar (client side decorations, in the colors of the GTK theme) with Back, Forward, Reload and Home buttons
    /// next to the window buttons; otherwise the window manager draws a standard title bar.
    /// The main window shows the loading screen in a web view of its own, that is replaced by the view of the application (so the loading screen isn't in the history).
    /// </summary>
    sealed class AppWindow
    {
        /// <summary>
        /// Create a window (not shown)
        /// </summary>
        /// <param name="host">The application host</param>
        /// <param name="isMain">True for the main window</param>
        /// <param name="navigation">True to show the navigation buttons in the header bar</param>
        /// <param name="parent">The window that opened this one (a pop up stays on top of it), or null</param>
        public AppWindow(AppHostLinux host, bool isMain, bool navigation, AppWindow parent)
        {
            Host = host;
            IsMain = isMain;
            Id = host.AddWindow(this);
            var data = new IntPtr(Id);
            var w = Native.gtk_window_new(0 /* GTK_WINDOW_TOPLEVEL */);
            Window = w;
            var p = host.Params;
            Native.gtk_widget_set_size_request(w, Math.Max(200, p.MinWidth), Math.Max(150, p.MinHeight));
            if (parent != null)
            {
                Native.gtk_window_set_transient_for(w, parent.Window);
                Native.gtk_window_set_destroy_with_parent(w, 1);
                Native.gtk_window_set_position(w, Native.GTK_WIN_POS_CENTER_ON_PARENT);
            }
            else
                Native.gtk_window_set_position(w, Native.GTK_WIN_POS_CENTER);
            if (p.CustomTitleBar)
            {
                var bar = Native.gtk_header_bar_new();
                Native.gtk_header_bar_set_show_close_button(bar, 1);
                if (navigation)
                {
                    BtnBack = AddButton(bar, "go-previous-symbolic", "Back (Alt+Left)", Signals.BackClicked, data);
                    BtnForward = AddButton(bar, "go-next-symbolic", "Forward (Alt+Right)", Signals.ForwardClicked, data);
                    BtnReload = AddButton(bar, "view-refresh-symbolic", "Reload (F5)", Signals.ReloadClicked, data);
                    BtnHome = AddButton(bar, "go-home-symbolic", "Home (Alt+Home)", Signals.HomeClicked, data);
                }
                Native.gtk_window_set_titlebar(w, bar);
            }
            //  After the header bar is set (it shows the title of the window from then on)
            Native.gtk_window_set_title(w, host.Params.DisplayName);
            Stack = Native.gtk_stack_new();
            Native.gtk_stack_set_transition_type(Stack, 1 /* GTK_STACK_TRANSITION_TYPE_CROSSFADE */);
            Native.gtk_container_add(w, Stack);
            Native.Connect(w, "delete-event", Signals.DeleteEvent, data);
            Native.Connect(w, "destroy", Signals.Destroy, data);
            Native.Connect(w, "key-press-event", Signals.KeyPress, data);
            Native.Connect(w, "window-state-event", Signals.WindowState, data);
            Native.Connect(w, "configure-event", Signals.Configure, data);
            UpdateNavigation();
        }

        static IntPtr AddButton(IntPtr bar, String icon, String tip, IntPtr handler, IntPtr data)
        {
            var b = Native.gtk_button_new_from_icon_name(icon, Native.GTK_ICON_SIZE_BUTTON);
            Native.gtk_widget_set_tooltip_text(b, tip);
            Native.gtk_widget_set_can_focus(b, 0);
            Native.Connect(b, "clicked", handler, data);
            Native.gtk_header_bar_pack_start(bar, b);
            return b;
        }

        public readonly AppHostLinux Host;

        /// <summary>
        /// The id of this window (the user data of its signal handlers)
        /// </summary>
        public readonly int Id;

        /// <summary>
        /// The GtkWindow
        /// </summary>
        public readonly IntPtr Window;

        /// <summary>
        /// True for the main window (closing it ends the application)
        /// </summary>
        public readonly bool IsMain;

        /// <summary>
        /// The web view of the page (null until created), the main window starts with <see cref="LoadingView"/>
        /// </summary>
        public IntPtr View { get; private set; }

        /// <summary>
        /// The web view of the loading screen (main window only, null when the application is shown)
        /// </summary>
        public IntPtr LoadingView { get; private set; }

        /// <summary>
        /// True when the window is destroyed
        /// </summary>
        public bool Destroyed { get; private set; }

        /// <summary>
        /// True while the window is maximized
        /// </summary>
        public bool IsMaximized { get; private set; }

        /// <summary>
        /// True while the window is full screen (F11, or a page element)
        /// </summary>
        public bool IsFullScreen { get; private set; }

        /// <summary>
        /// The size of the window when it is not maximized or full screen
        /// </summary>
        public int NormalWidth { get; private set; }

        /// <summary>
        /// The size of the window when it is not maximized or full screen
        /// </summary>
        public int NormalHeight { get; private set; }

        readonly IntPtr Stack;
        readonly IntPtr BtnBack;
        readonly IntPtr BtnForward;
        readonly IntPtr BtnReload;
        readonly IntPtr BtnHome;
        bool ShowsStop;

        /// <summary>
        /// Show the loading screen (main window)
        /// </summary>
        public void SetLoadingView(IntPtr view)
        {
            LoadingView = view;
            Host.SetupView(this, view, false);
            Native.gtk_stack_add_named(Stack, view, "loading");
            Native.gtk_widget_show(view);
            Native.gtk_stack_set_visible_child(Stack, view);
        }

        /// <summary>
        /// Set the web view of the page (replaces the loading screen)
        /// </summary>
        public void SetView(IntPtr view)
        {
            var old = View;
            View = view;
            Host.SetupView(this, view, true);
            Native.gtk_stack_add_named(Stack, view, "page" + view.ToInt64().ToString("x"));
            Native.gtk_widget_show(view);
            Native.gtk_stack_set_visible_child(Stack, view);
            if (old != IntPtr.Zero)
            {
                Host.RemoveView(old);
                Native.gtk_widget_destroy(old);
            }
            var l = LoadingView;
            if (l != IntPtr.Zero)
            {
                LoadingView = IntPtr.Zero;
                Host.RemoveView(l);
                Native.gtk_widget_destroy(l);
            }
            Native.gtk_widget_grab_focus(view);
            UpdateNavigation();
        }

        public void Show()
        {
            Native.gtk_widget_show_all(Window);
            Native.gtk_window_present(Window);
        }

        /// <summary>
        /// Bring the window to the front
        /// </summary>
        public void Activate() => Native.gtk_window_present(Window);

        public void Close()
        {
            if (Destroyed)
                return;
            Native.gtk_widget_destroy(Window);
        }

        public void SetTitle(String title) => Native.gtk_window_set_title(Window, String.IsNullOrWhiteSpace(title) ? Host.Params.DisplayName : title);

        #region Navigation

        public bool CanGoBack => (View != IntPtr.Zero) && (Native.webkit_web_view_can_go_back(View) != 0);
        public bool CanGoForward => (View != IntPtr.Zero) && (Native.webkit_web_view_can_go_forward(View) != 0);
        public bool IsLoading => (View != IntPtr.Zero) && (Native.webkit_web_view_is_loading(View) != 0);
        public bool CanGoHome => (View != IntPtr.Zero) && (Host.HomeUrl != null);

        public void GoBack()
        {
            if (CanGoBack)
                Native.webkit_web_view_go_back(View);
        }

        public void GoForward()
        {
            if (CanGoForward)
                Native.webkit_web_view_go_forward(View);
        }

        public void ReloadOrStop()
        {
            if (View == IntPtr.Zero)
                return;
            if (IsLoading)
                Native.webkit_web_view_stop_loading(View);
            else
                Native.webkit_web_view_reload(View);
        }

        public void Reload()
        {
            if (View != IntPtr.Zero)
                Native.webkit_web_view_reload(View);
        }

        public void GoHome()
        {
            var u = Host.HomeUrl;
            if ((View != IntPtr.Zero) && (u != null))
                Native.webkit_web_view_load_uri(View, u);
        }

        /// <summary>
        /// Update the navigation buttons (history and loading state changed)
        /// </summary>
        public void UpdateNavigation()
        {
            if (Destroyed || (BtnBack == IntPtr.Zero))
                return;
            Native.gtk_widget_set_sensitive(BtnBack, CanGoBack ? 1 : 0);
            Native.gtk_widget_set_sensitive(BtnForward, CanGoForward ? 1 : 0);
            Native.gtk_widget_set_sensitive(BtnReload, View != IntPtr.Zero ? 1 : 0);
            Native.gtk_widget_set_sensitive(BtnHome, CanGoHome ? 1 : 0);
            var stop = IsLoading;
            if (stop != ShowsStop)
            {
                ShowsStop = stop;
                Native.gtk_button_set_image(BtnReload, Native.gtk_image_new_from_icon_name(stop ? "process-stop-symbolic" : "view-refresh-symbolic", Native.GTK_ICON_SIZE_BUTTON));
                Native.gtk_widget_set_tooltip_text(BtnReload, stop ? "Stop" : "Reload (F5)");
            }
        }

        #endregion//Navigation

        #region Window

        public void ToggleFullScreen()
        {
            if (IsFullScreen)
                Native.gtk_window_unfullscreen(Window);
            else
                Native.gtk_window_fullscreen(Window);
        }

        /// <summary>
        /// Handle a key press before the page gets it, return true if handled
        /// </summary>
        public bool OnKeyPress(uint state, uint key)
        {
            var mods = state & (Native.GDK_SHIFT_MASK | Native.GDK_CONTROL_MASK | Native.GDK_MOD1_MASK);
            bool alt = mods == Native.GDK_MOD1_MASK;
            bool none = mods == 0;
            bool ctrl = mods == Native.GDK_CONTROL_MASK;
            bool ctrlShift = mods == (Native.GDK_CONTROL_MASK | Native.GDK_SHIFT_MASK);
            switch (key)
            {
                case Native.GDK_KEY_Left when alt:
                case Native.GDK_KEY_Back:
                    GoBack();
                    return true;
                case Native.GDK_KEY_Right when alt:
                case Native.GDK_KEY_Forward:
                    GoForward();
                    return true;
                case Native.GDK_KEY_Home when alt:
                    if (CanGoHome)
                        GoHome();
                    return true;
                case Native.GDK_KEY_F5 when none:
                case Native.GDK_KEY_r when ctrl:
                    Reload();
                    return true;
                case Native.GDK_KEY_F11 when none:
                    ToggleFullScreen();
                    return true;
                case Native.GDK_KEY_F12 when none && Host.DevTools:
                case Native.GDK_KEY_I when ctrlShift && Host.DevTools:
                case Native.GDK_KEY_i when ctrlShift && Host.DevTools:
                    if (View != IntPtr.Zero)
                        Native.webkit_web_inspector_show(Native.webkit_web_view_get_inspector(View));
                    return true;
            }
            return false;
        }

        public void OnWindowState(uint state)
        {
            IsMaximized = (state & Native.GDK_WINDOW_STATE_MAXIMIZED) != 0;
            IsFullScreen = (state & Native.GDK_WINDOW_STATE_FULLSCREEN) != 0;
        }

        public void OnConfigure()
        {
            if (IsMaximized || IsFullScreen)
                return;
            Native.gtk_window_get_size(Window, out var w, out var h);
            NormalWidth = w;
            NormalHeight = h;
        }

        public void OnDestroyed()
        {
            Destroyed = true;
            if (View != IntPtr.Zero)
                Host.RemoveView(View);
            if (LoadingView != IntPtr.Zero)
                Host.RemoveView(LoadingView);
            View = IntPtr.Zero;
            LoadingView = IntPtr.Zero;
            Host.RemoveWindow(this);
        }

        #endregion//Window
    }
}
