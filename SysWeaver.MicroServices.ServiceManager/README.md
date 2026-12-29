# SysWeaver.MicroServices.ServiceManager

[⬆ SysWeaver overview](../README.md)

> The composition root and runtime registry of every SysWeaver application: it reads the service manifest, constructs services through constructor injection, owns their lifetime, routes messages between them, and exposes the running system for diagnostics.

| | |
|---|---|
| **Layer** | Runtime |
| **Kind** | Library with micro services |

## Purpose

In SysWeaver an application is *configured*, not *coded*: the executable is little more than a host, and the set of running services is described in a JSON manifest. The `ServiceManager` turns that manifest into a live object graph and keeps track of it for the lifetime of the process.

## How it fits into SysWeaver

```mermaid
flowchart TB
  Host["Host: ServiceHost.Run or ServiceManager.Run"] --> SM["ServiceManager"]
  Manifest["Executable.Services.json<br/>or .Services.Windows.json / .Linux.json"] --> SM
  SM --> Registry["Registry of instances<br/>local and remote"]
  Registry --> A["Service A"]
  Registry --> B["Service B"]
  Registry --> Http["HTTP and API services"]
  SM -->|OnServiceAdded / Removed| Http
  SM -->|log messages| Handlers["Message handlers<br/>console, file, ..."]
```

Startup: the manager attaches console/debugger log handlers, locates the manifest (`<Executable>.Services.<Os>.json` first, then `<Executable>.Services.json`), and for each entry in file order resolves the type string, picks the richest satisfiable constructor, constructs the service and raises `OnServiceAdded`. On dispose, owned services are disposed in reverse registration order.

## Key features

- **Manifest** — an ordered JSON array of entries `{ Type, Name, Params }`; comments and trailing commas are allowed
- **Constructor injection** — constructors are tried from most to fewest parameters; parameters are satisfied from already registered services (single instances, arrays or collections of all matching instances), the manager itself and the entry's `Params` object; unresolved reference-type parameters receive `null`
- **Special entry kinds** — serializer (`ISerializerType`) and compressor (`ICompType`) plug-ins are *registered* statically instead of instantiated; an interface type with `RemoteConnection` parameters becomes a generated remote proxy, and an interface with `[IpcApi]` methods a client of another process on the machine (`IpcConnection` parameters, optional); the connection types are found by name (`IInterfaceConnection`), so the application must reference [SysWeaver.Remote.Connection](../SysWeaver.Remote.Connection/README.md) or [SysWeaver.Ipc.Connection](../SysWeaver.Ipc.Connection/README.md) to use such an entry
- **Lookups** — `Get` / `TryGet` / `GetAll` by type, optionally filtered by instance name, local vs. remote and oldest/newest
- **Events and messaging** — `OnServiceAdded` / `OnServiceRemoved` let infrastructure services attach to services registered later; `PostMessage` delivers keyed messages to all `IServiceMessageListener` instances (the listener list is copied only when a listener is added or removed, not per message); the manager is also the central logging hub (`MessageHost`)
- **Process control** — pause/resume propagated to `IServicePausable` services and a controlled process restart (when the host supports it)
- **Diagnostics** — statistics and performance data from all services, published under the *Monitoring* menu (loaded services, performance, performance monitors, scheduled tasks and problems as web tables, statistics as a page) and the text files of all `IHaveTextFiles` services; the problems and scheduled tasks tables have card templates in [`srcWeb/services/cards.html`](srcWeb/services/cards.html)
- **Statistics page** — [`srcWeb/services/stats.html`](srcWeb/services/stats.html): a tab "All" with the table of every value, and a tab for every statistics plugin. A plugin is a script `srcData/Plugins/Services/<Name>.js`, embedded as `data.Plugins.Services.<Name>.js.br` in the assembly of a service (or of one of its base classes); the manager finds it when the service is registered. The manager supplies `EnvInfo` and `ServiceManager`, SysWeaver.HttpServer supplies `HttpServer` (the contract: [srcWeb "Statistics plugins"](srcWeb/README.md#statistics-plugins))
- **Home page cards** — services add cards to the home page (SysWeaver.HttpServer `app/Home.html`) with a script `srcData/Plugins/Home/<Name>.js` and a json `<Name>.json` (title, description, icon, auth, shown by default, the size range in dashboard cells `Size: { W, H, MinW, MaxW, MinH, MaxH }` (powers of two from 1 to 16, `HomeCardSizeRange`), order; embedded as `data.Plugins.Home.<Name>.js.br` / `.json.br`), found the same way: `Api/HomeCardPlugins` lists those of running services that the user may get, `Api/HomeCard.js?"<Name>"` serves a script (any signed in user, then the `Auth` of the json). `Api/GetHomeLayout` / `Api/SetHomeLayout` keep the user's dashboard layout (`{ Order, Hidden, Sizes }`, sizes `"<id>=<columns>x<rows>"` with powers of two only, per application and user in `KeyValueStore.UserApp`). The manager supplies the `Memory` card (the contract: [SysWeaver.HttpServer app "Home card plugins"](../SysWeaver.HttpServer/srcWeb/app/README.md#home-card-plugins))
- **Custom home cards** — a user adds a table or a chart to the home page from its page ("Add to home page"); the card shows it live and the link in its head opens the page it was made from. APIs ([`ServiceManager.HomeCards.cs`](ServiceManager.HomeCards.cs); all need a signed in user): `GetHomeCustomCardRights` → `{ CanAdd, CanGlobal, MaxTitle }`; `GetHomeCustomCards` → the user's own cards and the global cards whose data the user may read, each with `CanDelete`; `AddHomeCustomCard(HomeCustomCardRequest { Kind, Title, Global, Data[], Open, Config, Size })` (audited "Home"; `Global` needs the Admin or Debug role; the creator must be able to read every data url; `Size` the widths, heights and default size the card may take, `HomeCardSizeRange`, powers of two from 1 to 16 with the default in the range, else 400); `DeleteHomeCustomCard(id)` (audited; a global card needs the Admin or Debug role). A card id is `U.<32 hex>` (own) or `G.<32 hex>` (global).
  - **Storage:** global cards in `KeyValueStore.AllApp` (key `HomeGlobalCards`), a user's cards in `KeyValueStore.UserApp` (key `HomeCards_<user guid>`, removed when the user's last card is deleted).
  - **Auth follows the data:** a card stores root relative data urls, not an auth list. Every read checks the current auth of the handler of each url (`HttpServerBase.GetUrlAuth`, cached per url for the life of the process), so a global card is only listed for users who may read its data and cards follow auth changes of services.
  - **Limits:** 64 cards per user and 64 global cards, a title of 1-80 characters (no line breaks), a kind of 1-32 letters, digits or `_`, 1-4 data urls (at most 4096 characters each), a page url of at most 16384 characters, a configuration of at most 32768 characters of valid json; every url must be relative to this site's root (no scheme, host, leading slash or `..`). Invalid input is refused with 400, rights problems and limits with 409 (`HttpResponseException.Refused`). The card title is translated from the creator's language (`[AutoTranslate(false)]` with `[AutoTranslateDynLanguage]`).
- **Problems** — the exception trackers of all services as one table (`Api/debug/ProblemsTable`, latest failure first), and in the log: every part that starts failing is logged as a Warning ("[ServiceManager] Problem in \"System\" Source: message", the full exception once per message); while it keeps failing it is logged at most once per hour with the number of failures since the last report, so a flood of failures can't flood the log. A service that implements `IHaveProblemActions` can add buttons to the rows of its problems (at most `MaxProblemActions` = 4, a GET of an API that must check the tokens itself, ex: *Allow IP* on an intruder alert of the server manager)
- **Handler tables** — what is registered with the manager, as web tables in the menu *Data / Handlers* (`Roles.DevAdmin`): extension viewers, editors, converters, validators and beautifiers, web page plugins and home cards (the ones of services and the global ones; a user's own cards aren't listed)
- **Manifest editing** — `ReadManifest` / `BuildManifest` convert the manifest to typed entries and back, used by the web admin UI to view and edit server configuration
- **Text validators, beautifiers and format converters** — a registered instance that is an `IValidator`, `IBeautifier` or `IFormatConverter` (SysWeaver.Common `TextFormats/`), or a service that implements `IHaveValidators` / `IHaveBeautifiers` / `IHaveFormatConverters`, has them registered by file extension when it is registered, and removed with it (`AddValidator`, `AddBeautifier`, `AddFormatConverter` for others); so a converter is added by naming its type in a `*_Services.json` manifest (ex: `SysWeaver.Media.SvgFormatConverter, SysWeaver.Media.Svg`). `GetFormatConverter(from, to)` is the first converter registered for a pair of extensions and `Convert(data, from, to, options)` runs it on the thread pool with the same time limit (null when there is none). `Validate(text, extension)` runs every validator of the extension at the same time and merges their problems (errors first, then by line); a validator that fails or takes longer than `DefaultTextFormatTimeout` (10 s) adds a warning. `RunValidators(validators, text, extension)` does the same with any list of validators (ex: those of an AI chat with those of the manager). `Beautify(text, extension)` uses the first beautifier of the extension. Both answer null when the extension has none ([`ServiceManager.TextFormats.cs`](ServiceManager.TextFormats.cs)). Used by the AI document tools, so a service only references the formats it adds
- **Shared helpers** — one-time pads, a file extension editor/viewer registry and text-file access used by other framework services
- **Built-in services** — `CpuService` (priority class, affinity mask or core slicing) and `NetworkService` (wait until the machine has a LAN address)
- **Messaging contracts** — interfaces and data types for text message senders/receivers (`ITextMessageSender`, `ITextMessageReceiverService`, `ITextMessageStatusService`, `TextMessageQueue<T>`) and e-mail receivers (`IEmailReceiverService`)

## Key components

- [`ServiceManager`](ServiceManager.cs) — manifest loading, registry, lifetime, events, statistics
- [`ServiceManager.Plugins`](ServiceManager.Plugins.cs) — finds the web page plugins of registered services (`data.Plugins.<Kind>.<Name>.js` and the optional `<Name>.json`, `PluginConfig`: `Services` for the statistics page, `Home` for the home page) and serves them (`Api/debug/StatsPlugins`, `StatsPlugin.js`, `StatsValues`; `Api/HomeCardPlugins`, `HomeCard.js`), and stores the users' home page layouts (`Api/GetHomeLayout`, `SetHomeLayout`)
- [`ServiceManager.Handlers`](ServiceManager.Handlers.cs) — the tables of the registered handlers (`Api/debug/ExtensionViewersTable`, `ExtensionEditorsTable`, `ExtensionConvertersTable`, `ExtensionValidatorsTable`, `ExtensionBeautifiersTable`, `PluginsTable`, `HomeCardsTable`)
- [`ServiceManager.HomeCards`](ServiceManager.HomeCards.cs) — the custom home cards users add from table and chart pages (`GetHomeCustomCardRights`, `GetHomeCustomCards`, `AddHomeCustomCard`, `DeleteHomeCustomCard`)
- [`ServiceManifest`](ServiceManifest.cs) — one manifest entry and the conversion of its `Params`
- [`CpuService`](Services/CpuService.cs) / [`NetworkService`](Services/NetworkService.cs) — built-in services

## Using it

```csharp
// Console host: runs until Ctrl+C / SIGTERM, loading <exe>.Services.json
await SysWeaver.MicroService.ServiceManager.Run("MyApp");
```

```json
[
  { "Type": "SysWeaver.MicroService.FileLogService, SysWeaver.MicroServices.Log" },
  { "Type": "SysWeaver.MicroService.CpuService, SysWeaver.MicroServices.ServiceManager", "Params": { "SliceCount": 2, "SliceIndex": 0 } },
  { "Type": "MyApp.OrderService, MyApp", "Name": "orders", "Params": { } }
]
```

Inside a service:

```csharp
public OrderService(ServiceManager manager, OrderParams p)
{
    var mail = manager.TryGet<IEmailSender>();       // optional dependency
    manager.OnServiceAdded += (s, info) => { /* react to late services */ };
}
```

## Limitations and considerations

- **Order matters.** Services are created strictly in manifest order and a constructor only sees services registered before it. Infrastructure that looks up dependencies once in its constructor (e.g. the HTTP server and the auth manager) must come after those dependencies. See the ordering rules in the [SysWeaver overview](../README.md).
- A failing entry (unknown type, no satisfiable constructor, constructor exception) aborts manifest loading; the error lists the types that could not be resolved. Combine with the auto-recovery of [SysWeaver.OsServices](../SysWeaver.OsServices/README.md) for resilience.
- Constructor selection is by parameter count and resolvability, not by attributes; ambiguous constructors can pick an unexpected overload.
- Type strings should be assembly-qualified (`"Namespace.Type, Assembly"`), otherwise the type is only found if its assembly happens to be loaded already.

## Folder layout

| Folder | Content |
|---|---|
| [`Services/`](Services/README.md) | Built-in `CpuService` and `NetworkService`, text message and e-mail receiver contracts and data types |
| [`srcData/`](srcData/README.md) | Embedded data: the statistics plugins `EnvInfo` and `ServiceManager` (`Plugins/Services/*.js`) and the home card plugin `Memory` (`Plugins/Home/Memory.js` + `.json`) |
| [`srcWeb/`](srcWeb/README.md) | Embedded web assets: the statistics page (`services/stats.html`) and the card templates of the monitoring tables (`services/cards.html`) |

## Relationships

- **Project:** [`SysWeaver.MicroServices.ServiceManager.csproj`](SysWeaver.MicroServices.ServiceManager.csproj)
- **Builds on:** [SysWeaver.CommandLine](../SysWeaver.CommandLine/README.md), [SysWeaver.Common](../SysWeaver.Common/README.md), [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md), [SysWeaver.MicroServices](../SysWeaver.MicroServices/README.md), [SysWeaver.Remote](../SysWeaver.Remote/README.md), [SysWeaver.TableData](../SysWeaver.TableData/README.md)
- **Used by:** [SysWeaver.AI](../SysWeaver.AI/README.md), [SysWeaver.AI.ComfyUi](../SysWeaver.AI.ComfyUi/README.md), [SysWeaver.AI.McpService](../SysWeaver.AI.McpService/README.md), [SysWeaver.AI.OpenAI](../SysWeaver.AI.OpenAI/README.md), [SysWeaver.Chat](../SysWeaver.Chat/README.md), [SysWeaver.Email.Fake](../Communication/SysWeaver.Email.Fake/README.md), [SysWeaver.EmailReader.Imap](../Communication/SysWeaver.EmailReader.Imap/README.md), [SysWeaver.EmailReader.Pop3](../Communication/SysWeaver.EmailReader.Pop3/README.md), [SysWeaver.ExchangeRate](../SysWeaver.ExchangeRate/README.md), [SysWeaver.HttpBench](../SysWeaver.HttpBench/README.md), [SysWeaver.IpLocation](../SysWeaver.IpLocation/README.md), [SysWeaver.MicroService.AspHttpServer](../SysWeaver.MicroService.AspHttpServer/README.md), [SysWeaver.MicroService.Auth](../SysWeaver.MicroService.Auth/README.md), [SysWeaver.MicroService.ChartJs](../SysWeaver.MicroService.ChartJs/README.md), [SysWeaver.MicroService.ChartJs.Excel](../SysWeaver.MicroService.ChartJs.Excel/README.md), [SysWeaver.MicroService.Edit](../SysWeaver.MicroService.Edit/README.md), [SysWeaver.MicroService.FileUploader](../SysWeaver.MicroService.FileUploader/README.md), [SysWeaver.MicroService.FolderSync](../SysWeaver.MicroService.FolderSync/README.md), [SysWeaver.MicroService.HttpServer](../SysWeaver.MicroService.HttpServer/README.md), [SysWeaver.MicroService.LanCertificateManager](../SysWeaver.MicroService.LanCertificateManager/README.md), [SysWeaver.MicroService.Media](../SysWeaver.MicroService.Media/README.md), [SysWeaver.MicroService.MediaThumbnail](../SysWeaver.MicroService.MediaThumbnail/README.md), [SysWeaver.MicroService.MySqlAudit](../SysWeaver.MicroService.MySqlAudit/README.md), [SysWeaver.MicroService.NetHttpServer](../SysWeaver.MicroService.NetHttpServer/README.md), [SysWeaver.MicroService.QR](../SysWeaver.MicroService.QR/README.md), [SysWeaver.MicroService.ServerManager](../SysWeaver.MicroService.ServerManager/README.md), [SysWeaver.MicroService.Thumbnail](../SysWeaver.MicroService.Thumbnail/README.md), [SysWeaver.MicroService.Thumbnail.Web](../SysWeaver.MicroService.Thumbnail.Web/README.md), [SysWeaver.MicroService.Translation](../SysWeaver.MicroService.Translation/README.md), [SysWeaver.MicroService.TranslationDbCache](../SysWeaver.MicroService.TranslationDbCache/README.md), [SysWeaver.MicroService.UserManager](../SysWeaver.MicroService.UserManager/README.md), [SysWeaver.MicroService.UserStorage](../SysWeaver.MicroService.UserStorage/README.md), [SysWeaver.MicroServices.Log](../SysWeaver.MicroServices.Log/README.md), [SysWeaver.OsServices](../SysWeaver.OsServices/README.md), [SysWeaver.OsServices.ServiceHostFactoryUnix](../Platform/SysWeaver.OsServices.ServiceHostFactoryUnix/README.md), [SysWeaver.OsServices.ServiceHostFactoryWin32NT](../Platform/SysWeaver.OsServices.ServiceHostFactoryWin32NT/README.md), [SysWeaver.ReverseProxy](../SysWeaver.ReverseProxy/README.md), [SysWeaver.TextMessage.AmazonEndUserMessaging](../Communication/SysWeaver.TextMessage.AmazonEndUserMessaging/README.md), [SysWeaver.TextMessage.Fake](../Communication/SysWeaver.TextMessage.Fake/README.md), [SysWeaver.TextMessage.Router](../Communication/SysWeaver.TextMessage.Router/README.md), [SysWeaver.TextMessage.Twilio](../Communication/SysWeaver.TextMessage.Twilio/README.md), [SysWeaver.TextMessage.WhatsApp](../Communication/SysWeaver.TextMessage.WhatsApp/README.md); services [ExchangeRateService](https://github.com/dosh1974/SysWeaver.Services/blob/main/ExchangeRateService/README.md), [HttpBenchService](https://github.com/dosh1974/SysWeaver.Services/blob/main/HttpBenchService/README.md), [IpLocationService](https://github.com/dosh1974/SysWeaver.Services/blob/main/IpLocationService/README.md), [SwServerManager](https://github.com/dosh1974/SysWeaver.Services/blob/main/SwServerManager/README.md), [TranslationService](https://github.com/dosh1974/SysWeaver.Services/blob/main/TranslationService/README.md)
