# SysWeaver.OsApplication.Linux

[⬆ SysWeaver overview](../../README.md)

> Linux back-end for `AppHost`: the application in a GTK 3 window with an embedded WebKitGTK web view.

| | |
|---|---|
| **Layer** | Runtime |
| **Kind** | Library (platform adapter, resolved by name at runtime) |
| **Platform** | Linux only (x64, arm64), with a desktop (X11 or Wayland) |

## Purpose

Implements the application host contract (`IAppHostFactory` / `IAppHost`) of [SysWeaver.OsApplication](../../SysWeaver.OsApplication/README.md), like [SysWeaver.OsApplication.Win32NT](../SysWeaver.OsApplication.Win32NT/README.md) does on Windows. `AppHost.Run` finds it by name (`SysWeaver.OsApplication.AppHostFactoryLinux`), so the executable only has to reference it: the same `Program` runs on both.

WebKitGTK is the Linux counterpart of WebView2: a system library (the browser engine of GNOME Web), no packages, no browser to bundle. GTK 3, GLib and WebKitGTK are called directly (no bindings).

## How the web UI is served

WebKitGTK can only hand requests for custom url schemes (ex: `app://`) to the application, not http(s) requests. The SysWeaver web UI expects an http(s) origin (it compares `URL.origin`, which is `"null"` for a custom scheme, and checks `http:` / `https:` in many places), so it isn't served in process as on Windows. When the manifest has no http server, the host adds a `NetHttpServerService` on `http://127.0.0.1:[port]`:

- the port is `AppParams.LoopbackPort`, or derived from the application name (20000 - 59999, the same on every run, since the browser keeps the sign in and settings per origin); a port in use falls back to any free port
- only this computer can connect (loopback, no firewall rule, no certificate, no elevation); `127.0.0.1` is a secure context for the browser
- a http server in the manifest is used as is (as on Windows)

## Key features

- **Window**: a header bar (client side decorations in the colors of the GTK theme, `AppParams.CustomTitleBar`) with **Back**, **Forward**, **Reload** (Stop while loading) and **Home** buttons next to the window buttons, with tooltips; without it the window manager's title bar (and the shell's back button). The size and maximized state are remembered (`Window.txt`, the position is up to the window manager), minimum size, no flash of white
- **Theme**: the dark variant of the GTK theme when the desktop prefers dark (`org.gnome.desktop.interface color-scheme`, a `-dark` theme or `GTK_THEME=...:dark`); the pages follow (`prefers-color-scheme`)
- **Icon**: `[Executable].png`, `.svg` or `.ico` next to the executable (the window icon and the loading screen)
- **Loading**: the loading screen shows in a web view of its own while the services load; it is replaced by the view of the application, so it is never in the history
- **Navigation**: no address bar; Back (the button, Alt+Left, the mouse back button), Forward, Home (the button, Alt+Home), Reload (F5, Ctrl+R). A link to another site that the user clicks opens in the default browser, script navigations to other sites (ex: a sign in provider) are allowed
- **New windows**: pop ups (`window.open` with features, ex: the external sign in pop up, which needs `window.opener`) open on top of their opener with only a close button; plain new windows (`window.open` without features, a link with a target) get the navigation buttons; both share the session; a new window for another site (not a pop up) opens in the default browser; `window.close()` closes them
- **Downloads** (`AppParams.SaveAsDialog`): every download asks where to save it, with the save dialog of the desktop (`GtkFileChooserNative`: the file chooser portal when there is one), starting in the folder last saved to (else the downloads folder), with the suggested name and file type; replacing a file asks first; a failed download is reported
- **Keys**: F11 full screen, F12 / Ctrl+Shift+I the developer tools (when enabled), the browser's keys (find, zoom, editing)
- **Closing**: asks "Close without saving?" when the page has unsaved edits (`Sw.Page.DirtyTexts`), closes the windows and disposes the services
- **Single instance** per user (`AppParams.SingleInstance`): a Unix domain socket in the user's runtime folder; starting it again brings the window to the front (as far as the window manager allows), a restarted process waits for the previous one
- **Robustness**: a crashed web process reloads the page
- The clipboard can be read by the application's own pages without asking; cookies and website data are kept in `WebKit` in the user's application folder
- Pages can tell that they run in the application: `window.SysWeaverHost` is `{ Type: "WebKitGTK", Native: true }` in top level pages

## Key components

- [`AppHostFactoryLinux`](AppHostFactoryLinux.cs) — the factory found by name
- [`AppHostLinux`](AppHostLinux.cs) — GTK main loop, single instance, loopback server, loading, navigation and new window rules, downloads, close and restart
- [`AppWindow`](AppWindow.cs) — a GTK window with a header bar and the web views, its navigation state and keys
- [`Signals`](Signals.cs) — the native signal handlers (unmanaged function pointers, never throw)
- [`GLibContext`](GLibContext.cs) — the synchronization context of the GTK thread
- [`SaveDialog`](SaveDialog.cs) — the save dialog of the desktop
- [`InstanceLock`](InstanceLock.cs) — single instance with a Unix domain socket
- [`Native`](Native.cs) — the GLib, GObject, GIO, GTK 3 and WebKitGTK api used

## Using it

Install the libraries (most desktops have them already):

```sh
sudo apt install libwebkit2gtk-4.1-0     # Debian 12+, Ubuntu 22.04+
sudo dnf install webkit2gtk4.1           # Fedora
```

Build the application for `net11.0` (ex: `<TargetFrameworks>net11.0-windows;net11.0</TargetFrameworks>`, referencing this project for `net11.0` and the Win32NT back-end for `net11.0-windows`), then run it (`dotnet MyApp.dll`, or the executable of a `linux-x64` publish).

## Limitations and considerations

- WebKitGTK 2.40 or later, the GTK 3 build with libsoup 3 (`webkit2gtk-4.1`); without it the error is written to `[Executable].err` and the console.
- Not in process: other processes of this computer can connect to the loopback server (the services' own authentication applies), as with a loopback prefix in the manifest on Windows.
- No custom title bar drawing as on Windows: the header bar is GTK's (the window buttons follow the desktop's layout); on desktops without client side decorations the header bar still shows.
- Wayland doesn't let an application place its windows or bring itself to the front: the position isn't remembered, and a second start may only flash the window in the task bar.
- The theme is read at start (a change of the desktop's theme applies on the next start).

## Relationships

- **Project:** [`SysWeaver.OsApplication.Linux.csproj`](SysWeaver.OsApplication.Linux.csproj)
- **Builds on:** [SysWeaver.OsApplication](../../SysWeaver.OsApplication/README.md), [SysWeaver.MicroService.NetHttpServer](../../SysWeaver.MicroService.NetHttpServer/README.md)
- **Third-party:** GTK 3, GLib and WebKitGTK (libraries of the OS)
- **See also:** [SysWeaver.OsApplication.Win32NT](../SysWeaver.OsApplication.Win32NT/README.md) (the same on Windows)
