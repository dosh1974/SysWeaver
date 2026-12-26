# SysWeaver.OsApplication

[⬆ SysWeaver overview](../README.md)

> Runs a SysWeaver application as a native desktop application: an OS window with an embedded web browser that shows a loading screen while the services load, then their web UI.

| | |
|---|---|
| **Layer** | Runtime |
| **Kind** | Library (OS hosting) |
| **Platform** | Any (the window comes from an OS specific back-end: Windows and Linux) |

## Purpose

The third way to host the services of a manifest, next to an OS service and a command line program ([SysWeaver.OsServices](../SysWeaver.OsServices/README.md)): a windowed application for the desktop. The executable only calls `AppHost.Run`; the services come from the manifest as usual. The manifest needs no http server: then the web UI is served in process to the window, no port is opened.

## How it fits into SysWeaver

```mermaid
sequenceDiagram
  participant Exe as MyApp.exe
  participant Host as AppHost (OS back-end)
  participant Loader as AppLoader (background thread)
  participant Web as Embedded browser
  Exe->>Host: AppHost.Run(params)
  Host->>Web: window with the loading screen
  Host->>Loader: Start
  Loader-->>Host: status (last log line, progress)
  Host->>Web: update the loading screen
  Loader-->>Host: loaded, url of the web UI
  Host->>Web: navigate to the start page
  Web->>Host: requests for the app origin (in process server)
  Host-->>Web: responses (AppHttpServer.Process)
```

`AppHost.Run` finds the OS back-end by name, like `ServiceHost.Run` does: an `IAppHostFactory` named `SysWeaver.OsApplication.AppHostFactory[Platform]` in the assembly `SysWeaver.OsApplication.[Platform]`: [Win32NT](../Platform/SysWeaver.OsApplication.Win32NT/README.md) (a Win32 window with WebView2) and [Linux](../Platform/SysWeaver.OsApplication.Linux/README.md) (a GTK window with WebKitGTK; on Linux "Linux" is tried first, then "Unix"). An application that targets both (`net11.0-windows;net11.0`) runs the same `Program` on both.

## Key features

- `AppLoader` creates the `ServiceManager` on a background thread and reports the last message (info and above), the progress (manifest entries created) and the last warnings and errors; the window stays responsive while services load
- **No port needed**: when the manifest has no http server, `AppLoader` creates an `AppHttpServerService` after the manifest is loaded: an `AppHttpServer` without a listener that serves a made up origin (`https://[name].localhost/`, see `AppParams.InProcessServer`). The back-end hands every request of the embedded browser for that origin to `AppHttpServer.Process`; the requests run through the normal server pipeline (modules, api's, sessions, caching, authentication). No certificate, firewall rule, url reservation or elevation, and nothing else on the computer can connect
- **Linux**: WebKitGTK can't be served in process (only custom url schemes, which the web UI doesn't support), so the Linux back-end adds a http server on `http://127.0.0.1:[port]` instead (`AppLoader.CreateDefaultServer`, `AppParams.LoopbackPort`)
- **Or a public server**: a http server in the manifest (ex: `NetHttpServerService`) is used as is (no in process server is created), so the web UI and api's are also reachable from other applications or computers. An `AppHttpServerService` entry in the manifest is used as the in process server (to set its parameters)
- Finds the url of the web UI: `AppParams.StartUrl`, the in process server, or the best prefix of the http servers (loopback host first, then a wildcard host with http, then https) followed by `AppParams.StartPage` (`index.html`), and waits until the port accepts connections
- A failed load (an exception, no http server, a port that is in use) is shown on the loading screen with the reason and the last problems
- `LoadingPage`: the self contained loading screen (icon, name, description, busy indicator, progress bar, last log line; light and dark)
- **Downloads** like `Save as` in a native application (`AppParams.SaveAsDialog`, default on): every download asks where to save it with the save dialog of the OS, instead of saving to the downloads folder under the suggested name
- `AppShell`: the script that runs first in every page (`window.SysWeaverHost`, `window.SysWeaverAppParams`) and the unsaved edits check, the same for every back-end
- `AppParams.ShellParams`: defaults for the app shell parameters (`window.SysWeaverAppParams`), by default none when the title bar has the navigation buttons (`AppParams.CustomTitleBar`), else `{"Navigation":true}` so the shell's back button is shown; values the page sets win
- `ServiceManager.RestartProcess` is supported (the back-end starts the application again)
- Errors are appended to `[Executable].err` (an application has no console)

## Key components

- [`AppHost`](AppHost.cs) — the entry point (`Run`) and the error file
- [`AppParams`](AppParams.cs) — name, start page, in process server, loopback port (Linux), single instance, window size, title bar with navigation buttons, Save as downloads, developer tools, external links, shell parameters
- [`AppLoader`](AppLoader.cs) — loads and disposes the services (creates the in process server when needed), `AppLoadStatus`
- [`AppHttpServer`](AppHttpServer.cs) — the http server without a listener (`Process`) and `AppHttpResponse`
- [`AppHttpServerRequest`](AppHttpServerRequest.cs) — its request (the response is shared with internal redirects)
- [`AppHttpServerService`](AppHttpServerService.cs) / [`AppHttpServerParams`](AppHttpServerParams.cs) — the micro service that wires it to the service manager (modules, raw modules, transformers) and its parameters (origin)
- [`AppShell`](AppShell.cs) — the scripts the back-ends run in the pages (shell parameters, unsaved edits)
- [`IAppHost`](IAppHost.cs) — `IAppHost` and `IAppHostFactory`, the contract of the OS back-ends
- [`LoadingPage`](LoadingPage.cs) — the loading screen

## Using it

Reference the back-end of the OS (it references this project), give the executable an icon and a manifest with the services (no http server needed):

```csharp
[STAThread]
static int Main() => AppHost.Run(new AppParams { Name = "MyApp", DisplayName = "My App" });
```

To make the web UI reachable from other applications or computers too, add a http server to the manifest (the window then uses it):

```json
{
  "Type": "SysWeaver.MicroService.NetHttpServerService, SysWeaver.MicroService.NetHttpServer",
  "Params": { "ListenOn": [ { "Prefix": "http://localhost:47811" } ] }
}
```

See [WebServerApp](https://github.com/dosh1974/SysWeaver.Services/blob/main/Apps/WebServerApp/README.md) for a complete application.

## Limitations and considerations

- The browser keeps the sign in, settings and local storage per origin (scheme, host and port): keep the origin (or the port of a manifest server) the same between versions.
- In process (Windows): responses are buffered in memory (the embedded browser delivers a response when it is complete, a response that is written bit by bit isn't shown progressively; push messages are long polls and work), the server isn't told when the page stops waiting for a response.
- In process (Windows): nothing outside the window can reach the server, so links that leave the application (ex: e-mail verification links, which use `ExternalRootUri`), external api / MCP clients and services that point another process at the server's url (ex: `MediaThumbnailService`, which renders pages in a separate browser) need a http server in the manifest. External sign in providers must accept the origin as the return url.
- With a loopback prefix in the manifest, other processes of the computer can connect too; the services' own authentication applies as usual.
- No auto recovery to the last good manifest (as `ServiceHost` has), and no service verbs (install, hash, seal ...): use the service host of the same manifest for those.

## Relationships

- **Project:** [`SysWeaver.OsApplication.csproj`](SysWeaver.OsApplication.csproj)
- **Builds on:** [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md), [SysWeaver.MicroService.HttpServer](../SysWeaver.MicroService.HttpServer/README.md)
- **Back-ends:** [SysWeaver.OsApplication.Win32NT](../Platform/SysWeaver.OsApplication.Win32NT/README.md), [SysWeaver.OsApplication.Linux](../Platform/SysWeaver.OsApplication.Linux/README.md)
- **See also:** [SysWeaver.OsServices](../SysWeaver.OsServices/README.md) (the same services as an OS service or command line program)
