# SysWeaver.OsApplication.Win32NT

[⬆ SysWeaver overview](../../README.md)

> Windows back-end for `AppHost`: the application in a plain Win32 window with an embedded Microsoft Edge WebView2 browser.

| | |
|---|---|
| **Layer** | Runtime |
| **Kind** | Library (platform adapter, resolved by name at runtime) |
| **Platform** | Windows only (x64, x86, arm64) |

## Purpose

Implements the application host contract (`IAppHostFactory` / `IAppHost`) of [SysWeaver.OsApplication](../../SysWeaver.OsApplication/README.md). `AppHost.Run` finds it by name (`SysWeaver.OsApplication.AppHostFactoryWin32NT`), so the executable only has to reference it.

Dependencies are kept low: only the core WebView2 api (`Microsoft.Web.WebView2`, its Windows Forms and WPF controls are removed, also for the applications that reference this project) and Win32 calls, no Windows Forms or WPF. The browser is the Evergreen WebView2 runtime of the OS (part of Windows 11), or a fixed version runtime in a `WebView2` folder next to the executable when there is one.

## Key features

- **Window**: per monitor DPI aware (v2), the executable's icon at every DPI, title bar in the OS light / dark mode (follows changes), the window position, size and maximized state are remembered (`Window.txt` in the user's application folder), minimum size, no flash of white (the background matches the loading screen)
- **Loading**: the loading screen shows while the services load (on a background thread) and the browser starts; then the start page. A failure stays on the loading screen with the reason
- **In process http server**: when the manifest has no http server, every window hands the requests for the origin of the `AppHttpServer` (ex: `https://myapp.localhost/`) to it (`WebResourceRequested`, also for workers and pop ups): the request is read on the UI thread, processed on the thread pool and answered on the UI thread, so the window stays responsive and requests run in parallel (long polls for push messages don't block other requests). No port is opened
- **Title bar** (`AppParams.CustomTitleBar`): drawn by the application in the colors of the OS light / dark mode, with **Back**, **Forward**, **Reload** (Stop while loading) and **Home** buttons next to the window icon, then the page title and the minimize, maximize and close buttons (with tooltips). Moving, double click to maximize, the system menu (icon, right click), resizing from the top edge, Aero snap and the snap layouts of Windows 11 (hover the maximize button) work as with the title bar of the OS. Pop ups only get the window buttons; full screen has no title bar
- **Navigation**: no address bar; the shell's back button is hidden (it is shown with the title bar of the OS, see `AppParams.ShellParams`). Back (the button, Alt+Left, the mouse back button) works within the application but never returns to the loading screen (it is removed from the history when the start page shows), Home (the button, Alt+Home) shows the start page; a link to another site that the user clicks opens in the default browser, script navigations to other sites (ex: a sign in provider) are allowed
- **New windows**: pages of the application and pop ups (ex: the external sign in pop up, which needs `window.opener`) open in new windows of the application that share the session; `window.close()` closes them; other sites open in the default browser
- **Context menu**: the page's own menus (Sw.Menu) as usual; the browser's menu without the browser items (Back, Forward, Reload, Save as, Print, QR code, Share, Screenshot, View source), editing, links, images and spell checking stay
- **Keys**: the browser's keys work (find, zoom, print, reload, editing); F11 toggles full screen; Alt+F4 closes; Tab stays in the page; F12 / Ctrl+Shift+I only with the developer tools
- **Downloads** (`AppParams.SaveAsDialog`): every download asks where to save it, like `Save as` in a native application: the Windows save dialog (the suggested name, the file type, the folder last saved to; the OS remembers it per application), one dialog at a time, replacing a file asks first; the browser's download list isn't shown, a failed download is reported in a message box. The application's own pages may start several downloads without asking for the permission
- **Full screen**: an element shown full screen (the shell's Full screen item, videos) makes the window full screen (no frame, covers the monitor) and back
- **Closing**: asks "Close without saving?" when the page has unsaved edits (`Sw.Page.DirtyTexts`), closes the windows and disposes the services (the process exits when they are disposed, at most a minute)
- **Single instance** per session (`AppParams.SingleInstance`): starting it again brings the window to the front; a restarted process (`ServiceManager.RestartProcess`) or a start while the previous one closes waits for it
- **Robustness**: a crashed or hung page is reloaded, a lost browser process is restarted; a missing WebView2 runtime offers the download page
- **Developer tools**: `AppParams.DevTools`, or automatically with a debugger attached or the `devtools` argument; the standard `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` variable is passed on (ex: `--remote-debugging-port=9222` for automated tests)
- Pages can tell that they run in the application: `window.SysWeaverHost` is `{ Type: "WebView2", Native: true }` in top level pages

## Key components

- [`AppHostFactoryWin32NT`](AppHostFactoryWin32NT.cs) — the factory found by name
- [`AppHostWin32`](AppHostWin32.cs) — message loop, single instance, loading, navigation and new window rules, close and restart
- [`AppWindow`](AppWindow.cs) — a top level window with a WebView2 controller (main window and new windows), its navigation state and actions
- [`TitleBar`](TitleBar.cs) — the title bar drawn by the application: layout, drawing, hit testing, buttons and tooltips
- [`UiContext`](UiContext.cs) — the synchronization context of the UI thread
- [`SaveDialog`](SaveDialog.cs) — the Windows `Save as` dialog (IFileSaveDialog)
- [`ExeIcon`](ExeIcon.cs) — the executable's icon (window icons, the loading screen image)
- [`Win32`](Win32.cs) — the Win32 api used

## Limitations and considerations

- The user data of the browser (cookies, local storage, cache) is in `WebView2` in the user's application folder (`Folders.UserAppFolders`), shared by all copies of the same application; WebView2 can't start two copies with different browser arguments on it.
- Windows 10 or later with the WebView2 runtime (always installed on Windows 11).

## Relationships

- **Project:** [`SysWeaver.OsApplication.Win32NT.csproj`](SysWeaver.OsApplication.Win32NT.csproj)
- **Builds on:** [SysWeaver.OsApplication](../../SysWeaver.OsApplication/README.md)
- **See also:** [SysWeaver.OsApplication.Linux](../SysWeaver.OsApplication.Linux/README.md) (the same on Linux)
- **Third-party:** Microsoft.Web.WebView2 (core api and loader only)
