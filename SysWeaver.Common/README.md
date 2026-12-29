# SysWeaver.Common

[⬆ SysWeaver overview](../README.md)

> The foundation every other SysWeaver project stands on: environment and configuration, folders, messaging/logging, async and collection primitives, and — importantly — the shared *vocabulary* of contracts and attributes that the rest of the framework implements.

| | |
|---|---|
| **Layer** | Foundation |
| **Kind** | Library (no external dependencies) |

## Purpose

`SysWeaver.Common` exists so that higher layers never have to agree on anything except this assembly. It serves three roles:

1. **Runtime environment** – where am I running, which files and folders belong to this application, how is it configured, where do log messages go.
2. **General purpose toolbox** – high performance collections, string and memory helpers, hashing, caching, scheduling and async coordination primitives that are reused throughout the framework.
3. **Contract hub** – interfaces and attributes that let independent projects cooperate without referencing each other (translation, language identification, certificates, firewalls, table data and chart export, inspection, text search, object editing, AI tools, platform tools, …).

It is cross-platform; OS specific functionality is delegated to `IPlatformTools` implementations in separate assemblies.

## How it fits into SysWeaver

```mermaid
flowchart TB
  subgraph Common["SysWeaver.Common"]
    Env["Environment and config<br/>EnvInfo, Config, Folders, PathTemplate"]
    Msg["Messaging<br/>MessageHost, MessageHandler"]
    Tools["Toolbox<br/>collections, memory, hashing, async"]
    Contracts["Contracts and attributes<br/>ITranslator, ICertificateProvider, IFirewallHandler,<br/>IPlatformTools, ITableDataExporter, IChartExporter,<br/>IInspector, ITextSearch, TableData, Edit, AI"]
  end
  Win["SysWeaver.Common.Windows"] -.->|implements IPlatformTools| Contracts
  Lin["SysWeaver.Common.Linux"] -.->|implements IPlatformTools| Contracts
  SM["ServiceManager"] -->|is a| Msg
  Http["HTTP server"] -->|uses| Contracts
  Features["Feature services"] -->|implement| Contracts
```

The `ServiceManager` *is* a `MessageHost`, so every service logs through the same pipeline. Feature projects implement the contracts defined here and consumers discover them at runtime through the service manager — neither side references the other:

| Area | Contracts / vocabulary | Implemented or consumed by |
|---|---|---|
| Translation | `ITranslator`, `TranslateRequest`, `AutoTranslate*` attributes | Translation services and caches, TableData |
| Language identification | `ILanguageIdentifier` | LanguageIdentifier.FastText, LanguageIdentifier.Llm |
| Security | `ICertificateProvider`, `IFirewallHandler`, `CertificateTools` | Security, Security.Acme, HTTP servers |
| Table data | `TableData`, `TableDataRequest`, `TableData*` attributes, `ITableDataExporter` | TableData, Excel, HTTP server explorer |
| Charts | `IChartExporter`, `ChartExportOptions` | ChartJs, ChartJs.Excel |
| Inspection | `IInspector`, `IReadInspector`, `IWriteInspector`, `IDescribable` | Inspection and its binary serializer |
| Text search | `ITextSearch`, `ITextRanker`, `SimpleTextSearch` | TableData, Media.Svg |
| Object editing | `Edit*` attributes | MicroService.Edit |
| AI tools | `AiToolAttribute` / `AiUseAttribute`, `AiToolPrefixAttribute`, `AiToolNameAttribute`, `AiIgnoreAttribute`, `AiOptionalAttribute`, `AiDescriptionAttribute`, `AiHideMcpAttribute`, `AiTableRowTypeAttribute`, `IHaveAiTools`, `IAiToolContext`, `IAiFileStore` / `IAiFileStores` | AI chat services and the MCP service |
| Text formats | `IValidator`, `IBeautifier`, `IFormatConverter`, `IHaveValidators`, `IHaveBeautifiers`, `IHaveFormatConverters`, `ValidationProblem`, `FormatConvertOptions`, `ImageConvertOptions`, `MarkdownFormatConverter` | ServiceManager (registry), AI document tools, svg agent |
| Platform | `IPlatformTools`, `PlatformTools.Current` | Common.Windows, Common.Linux |
| Inter process communication | `IpcApiAttribute`, `IpcApiPrefixAttribute`, `IpcContext`, `IIpcServer`, `IIpcClient`, `IPlatformTools.CreateIpcPipe` | MicroService.Ipc, IpcConnection |
| Monitoring | `IPerfMonitored` / `PerfMonitor`, `IHaveStats` / `Stats` | ServiceManager |

## Key features

- **Untrusted urls (server side request forgery):** `WebTools.PublicHttpClient` only connects to public internet addresses (`WebTools.IsPublicAddress`: not loopback, private, shared, link local with the cloud metadata address, site local, multicast, reserved or documentation ranges; IPv4 inside IPv6 checked as IPv4), checked on the address it really connects to, so redirects (at most 5) and names that change their address can't reach the server, the LAN or a metadata service; no proxy, 30 s. `WebTools.GetPublicBytesAsync(url, maxBytes)` reads a body with a size limit, `WebTools.IsPublicUrlAsync(url)` checks an url before it goes to something that fetches it by itself (ffmpeg, a browser). Used for urls from users and AI models (AI image tools, thumbnails, the web thumbnail CORS proxy). `WebTools.UntrustedUrls()` starts a scope (an async flow) where `WebTools.HttpClient` and `WebTools.GetHttpClient` return the public client, for code that downloads with the shared clients; `WebTools.InUntrustedUrlScope` tells code that opens urls itself (the video decoder) to refuse them
- **Environment** (`EnvInfo`): executable location and base name (which drives the names of the config, manifest and log files), OS platform, application identity and native library folder conventions
- **Application identity** (`AppInfo`, `AppInfoParams` in the `SysWeaver.AppInfo` manifest entry): `AppName`, `AppDisplayName`, `AppDescription`, `AppSeed` (with the name, the only source of the generated Application theme colors, icon and logo, `HashColors.AppColors`) and `AppVersion` (shown to users, `PathTemplate` variables allowed; default the executable's informational version, `EnvInfo.AppVersion`); see [_docs/WebBranding.md](../_docs/WebBranding.md)
- **Layered configuration** (`Config`): machine-wide defaults (`DefaultSystemConfig.json`), the application's `<ExecutableBase>.Config.json` and machine-wide enforced values (`ForcedSystemConfig.json`); `Config.ApplyConfig` maps a JSON file onto a parameter object
- **Folders and path templates** (`Folders`, `PathTemplate`): standard data locations (all users / per user, shared / per application, key folder) and `$(Variable)` path expansion used by almost every configurable path in the framework
- **Json formatting** (`JsonPretty`): indents existing json text or UTF-8 (the values are kept exactly as written), json that is cut off is formatted as far as it goes and ends with "…", null if it isn't json
- **Messaging** (`MessageHost`, `MessageHandler`): a hub distributing log/status messages to any number of handlers (debug output, size-limited log file, console, …), synchronously or asynchronously
- **Text templates** (`TextTemplate`, `LanguageTemplate`): `$(Variable)` templates with transforms, and per-extension handlers used for localized web files
- **Plug-in loading** (`TypeFinder`, `PlatformTools`, `DataTypePolicy`): resolve types by name from loaded assemblies or the executable folder — the basis of manifest-driven composition — with a deny list for types named in serialized data
- **Roles** (`Roles`): the standard auth tokens (Admin, Ops, Dev, Debug, Service and combinations) used by `[WebApiAuth]`
- **Toolbox**: fast string helpers and validators, prefix lookup trees, read-optimised and low-allocation collections, caches (`FastMemCache`), pooled streams and memory, file and path helpers with retries and change watching, hashing (`GxHash`, `QuickHash`, `FileHash`), a pooled CSPRNG (`SecureRng`), human-friendly code generators
- **Async coordination**: async locks and signals, long-poll change notification, concurrency and rate limiters, object pools, periodic tasks, a scheduler and retry helpers
- **Web and net helpers** (`WebTools`, `NetworkTools`, `MimeTypeMap`): shared `HttpClient`s (optionally via Tor when SysWeaver.Tor is deployed), markdown to HTML / e-mail HTML / Slack, LAN address and connectivity probing, MIME types
- **Safe exception texts** (`ExceptionExt.SafeMessage()` / `SafeText()`): exception messages with paths, secrets, tokens and internal addresses masked, used wherever exception text is sent to clients
- **Performance and statistics** (`IPerfMonitored`, `IHaveStats`, `ExceptionTracker`): collected and displayed automatically by the service manager

## Key components

- [`Config`](Config.cs) — layered configuration files and mapping of JSON onto parameter objects
- [`PathTemplate`](PathTemplate.cs) / [`Folders`](Folders.cs) — path variables and the standard data folders
- [`MessageHost`](MessageHost.cs) — the message/logging hub that the service manager derives from
- [`SpanStringCache` / `SpanStringCacheTable`](SpanStringCache.cs) — bounded, lock free caches that turn a span (chars or ASCII bytes) into a shared string, so parsers allocate a value that repeats only once (used by the json and binary readers and for the local url of http requests). A string is cached the second time it is seen (one-off values such as ids and tokens are never kept) and the content is compared on every hit. `SpanStringCache.Enabled = false` turns all of them off (never keeps a parsed string alive after its result is gone)
- [`TypeFinder`](TypeFinder.cs) — type resolution by name for manifests and plug-ins
- [`PlatformTools`](PlatformTools.cs) — the `IPlatformTools` contract and its runtime resolution

## Using it

You rarely reference it explicitly; it arrives transitively. Typical direct uses:

```csharp
using SysWeaver;

// Read an application setting (merged from default, app and forced config files)
if (Config.TryGetString("KeyFolder", out var keys)) { /* … */ }

// Expand a path template used in service parameters
var dataFile = PathTemplate.Resolve("$(CommonApplicationData)/MyApp/data.bin");

// OS specific helpers, implementation chosen at runtime
if (PlatformTools.Current.GetCpuUsage(out var cpu)) { /* … */ }
```

Deploy `SysWeaver.Common.Windows` and/or `SysWeaver.Common.Linux` next to the executable so the platform tools can be resolved (SysWeaver.Storage references both, so they are usually copied automatically).

## Limitations and considerations

- It is a large, broad assembly; everything depends on it, so changes here ripple through the whole framework
- Optional assemblies are resolved at runtime (platform tools, Tor, SysWeaver.Docs for config file comments); when missing the code silently falls back (e.g. to `DummyPlatformTools`), which can hide deployment mistakes
- The attribute vocabularies only *describe*; they have no effect without the corresponding processing project (table data, editor, translation, AI)
- Several helpers use unsafe code and raw memory for performance. `GxHash` (and comparers using it) requires AES-NI or ARM AES and throws `PlatformNotSupportedException` otherwise
- Hashes from `QuickHash`, `ObjectHash` and `FileHash` are for in-process or caching use, not security
- Not everything is thread safe (e.g. `DictionaryList`, `StringTree`; use the frozen variants for concurrent reads)
- Data folders shared by all users are made writable by everyone (`PathExt.CreateDataFolder`): Everyone full control on Windows, mode bits plus a POSIX default ACL on Linux (needs `setfacl`, package `acl`)
- Relative names from someone else (a peer, a server, a request) are combined with `PathExt.TryCombineRelative(out path, folder, name)`: refuses rooted names, ".." segments, NUL (and ':' on Windows), too long names and a result outside the folder (compared with a trailing separator; case insensitive on Windows)
- On Linux `$(CommonApplicationData)` is `/var/lib`, where only root can create folders; until the application has run once as root (or `/var/lib/SysWeaver` is created with `sudo mkdir -p /var/lib/SysWeaver && sudo chmod 1777 /var/lib/SysWeaver`), the all-user folders fall back to per-user folders
- Path validation and file helpers follow the rules of the OS they run on (e.g. on Linux `\` is a valid file name character); files are memory mapped only on Windows and read into pooled memory elsewhere
- The `Inspection` contracts live in a folder spelled `Inpsection`; the namespace is `SysWeaver.Inspection`. The public `SysWeaver.ReadOnlyDictionary<K,V>` clashes with `System.Collections.ObjectModel.ReadOnlyDictionary` when both namespaces are imported

## Folder layout

| Folder | Content |
|---|---|
| [`AI/`](AI/README.md) | AI tool attributes, the tool invocation context and the file store contracts (`AiToolAttribute`, `IHaveAiTools`, `IAiToolContext`, `IAiFileStore`) |
| [`TextFormats/`](TextFormats/ITextValidator.cs) | Text validator and beautifier contracts (`IValidator`, `IBeautifier`, `IHaveValidators`, `IHaveBeautifiers`) and format converters ([`IFormatConverter`](TextFormats/IFormatConverter.cs), `IHaveFormatConverters`: a file of one format to another, with options as an object or json, `FormatConvertOptions.Of<T>`; `ImageConvertOptions` for image targets: size, checker, jpeg quality), registered by file extension in the ServiceManager; [`MarkdownFormatConverter`](TextFormats/MarkdownFormatConverter.cs) converts md to html (a fragment, or a document with `MarkdownConvertOptions.Document`) |
| [`Chart/`](Chart/README.md) | Chart exporter contract (`IChartExporter`, `IHaveChartExporters`) |
| [`Collections/`](Collections/README.md) | `CompactAsciiStringSet`, a memory compact sorted string set |
| [`Data/`](Data/README.md) | Table data format, requests, filters, exporter contract and `TableData*` attributes |
| [`Edit/`](Edit/README.md) | `Edit*` attributes for generated object editors |
| [`IO/`](IO/README.md) | Endianness aware binary readers and a length limited stream view |
| [`Inpsection/`](Inpsection/README.md) | Inspection contracts (`IInspector`, `IDescribable`, `DescVersionAttribute`); the folder name is misspelled, the namespace is `SysWeaver.Inspection` |
| [`ManagedFile/`](ManagedFile/README.md) | Local or http(s) files kept current with change notification |
| [`Markdown/`](Markdown/README.md) | Internal markdown parser and HTML / Slack renderers behind `WebTools` |
| [`Net/`](Net/README.md) | `HttpResponseException`, network connections, `IIpLocation` / `Location`, `IMcpService` |
| [`Search/`](Search/README.md) | Text search contracts and `SimpleTextSearch` |
| [`Security/`](Security/README.md) | `CertificateTools`, `ICertificateProvider`, `IFirewallHandler` |
| [`Translation/`](Translation/README.md) | Translator and language identifier contracts, translation requests and options |

## Relationships

- **Project:** [`SysWeaver.Common.csproj`](SysWeaver.Common.csproj)
- **Builds on:** —
- **Used by:** [SysWeaver.Auth.Core](../SysWeaver.Auth.Core/README.md), [SysWeaver.CommandLine](../SysWeaver.CommandLine/README.md), [SysWeaver.Common.Linux](../Platform/SysWeaver.Common.Linux/README.md), [SysWeaver.Common.Windows](../Platform/SysWeaver.Common.Windows/README.md), [SysWeaver.Compression](../SysWeaver.Compression/README.md), [SysWeaver.Db](../Db/SysWeaver.Db/), [SysWeaver.Email.AmazonSes](../Communication/SysWeaver.Email.AmazonSes/README.md), [SysWeaver.Email.Fake](../Communication/SysWeaver.Email.Fake/README.md), [SysWeaver.Email.MicrosoftAcs](../Communication/SysWeaver.Email.MicrosoftAcs/README.md), [SysWeaver.Email.Smtp](../Communication/SysWeaver.Email.Smtp/README.md), [SysWeaver.EmailReader.Imap](../Communication/SysWeaver.EmailReader.Imap/README.md), [SysWeaver.EmailReader.Pop3](../Communication/SysWeaver.EmailReader.Pop3/README.md), [SysWeaver.Excel](../SysWeaver.Excel/README.md), [SysWeaver.ExpressionEvaluator](../SysWeaver.ExpressionEvaluator/README.md), [SysWeaver.FileTranslation](../SysWeaver.FileTranslation/README.md), [SysWeaver.FolderSync](../SysWeaver.FolderSync/README.md), [SysWeaver.HttpBench.Core](../SysWeaver.HttpBench.Core/README.md), [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md), [SysWeaver.HttpServer.ExploreModule](../SysWeaver.HttpServer.ExploreModule/README.md), [SysWeaver.Inspection](../SysWeaver.Inspection/README.md), [SysWeaver.IsoData](../SysWeaver.IsoData/README.md), [SysWeaver.Knowledge](../SysWeaver.Knowledge/README.md), [SysWeaver.LanguageIdentifier.FastText](../SysWeaver.LanguageIdentifier.FastText/README.md), [SysWeaver.Map](../SysWeaver.Map/README.md), [SysWeaver.Math](../SysWeaver.Math/README.md), [SysWeaver.Media.Png](../SysWeaver.Media.Png/README.md), [SysWeaver.Media.Psd](../SysWeaver.Media.Psd/README.md), [SysWeaver.Media.Svg](../SysWeaver.Media.Svg/README.md), [SysWeaver.MicroService.FileUploader](../SysWeaver.MicroService.FileUploader/README.md), [SysWeaver.MicroService.Map](../SysWeaver.MicroService.Map/README.md), [SysWeaver.MicroService.Media](../SysWeaver.MicroService.Media/README.md), [SysWeaver.MicroService.Translation](../SysWeaver.MicroService.Translation/README.md), [SysWeaver.MicroService.TranslationDbCache](../SysWeaver.MicroService.TranslationDbCache/README.md), [SysWeaver.MicroService.UserManager](../SysWeaver.MicroService.UserManager/README.md), [SysWeaver.MicroService.UserStorage](../SysWeaver.MicroService.UserStorage/README.md), [SysWeaver.MicroServices](../SysWeaver.MicroServices/README.md), [SysWeaver.MicroServices.Log](../SysWeaver.MicroServices.Log/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md), [SysWeaver.Minifier.Svg](../SysWeaver.Minifier.Svg/README.md), [SysWeaver.Remote.Connection](../SysWeaver.Remote.Connection/README.md), [SysWeaver.Remote.Services](../SysWeaver.Remote.Services/README.md), [SysWeaver.Security](../SysWeaver.Security/README.md), [SysWeaver.Serialization](../SysWeaver.Serialization/README.md), [SysWeaver.Storage](../SysWeaver.Storage/README.md), [SysWeaver.TableData](../SysWeaver.TableData/README.md), [SysWeaver.TextMessage.AmazonEndUserMessaging](../Communication/SysWeaver.TextMessage.AmazonEndUserMessaging/README.md), [SysWeaver.TextMessage.Fake](../Communication/SysWeaver.TextMessage.Fake/README.md), [SysWeaver.TextMessage.Router](../Communication/SysWeaver.TextMessage.Router/README.md), [SysWeaver.TextMessage.Twilio](../Communication/SysWeaver.TextMessage.Twilio/README.md), [SysWeaver.TextMessage.WhatsApp](../Communication/SysWeaver.TextMessage.WhatsApp/README.md), [SysWeaver.Tor](../SysWeaver.Tor/README.md), [SysWeaver.Translation.Google](../SysWeaver.Translation.Google/README.md), [SysWeaver.Translation.Mock](../SysWeaver.Translation.Mock/README.md), [SysWeaver.WebBrowser.Cef](../Internet/SysWeaver.WebBrowser.Cef/README.md), [SysWeaver.WebBrowser.Playwright](../Internet/SysWeaver.WebBrowser.Playwright/README.md), [SysWeaver.WebBrowser.WebView2](../Internet/SysWeaver.WebBrowser.WebView2/README.md); tools [ComfyApiToCs](https://github.com/dosh1974/SysWeaver.Tools/blob/main/ComfyApiToCs/README.md), [Compress](https://github.com/dosh1974/SysWeaver.Tools/blob/main/Compress/README.md), [Decompress](https://github.com/dosh1974/SysWeaver.Tools/blob/main/Decompress/README.md), [JsConvert](https://github.com/dosh1974/SysWeaver.Tools/blob/main/JsConvert/README.md), [RunComfyUi](https://github.com/dosh1974/SysWeaver.Tools/blob/main/RunComfyUi/README.md), [SearchAndReplaceAll](https://github.com/dosh1974/SysWeaver.Tools/blob/main/SearchAndReplaceAll/README.md), [SeedMatch](https://github.com/dosh1974/SysWeaver.Tools/blob/main/SeedMatch/README.md), [SvgOpt](https://github.com/dosh1974/SysWeaver.Tools/blob/main/SvgOpt/README.md), [SwSyncTool](https://github.com/dosh1974/SysWeaver.Tools/blob/main/SwSyncTool/README.md), [VsClean](https://github.com/dosh1974/SysWeaver.Tools/blob/main/VsClean/README.md)
