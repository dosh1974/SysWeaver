# SysWeaver.MicroService.Edit

[⬆ SysWeaver overview](../README.md)

> The generic object editor: type metadata and default instances for a browser-based editor that can edit any serializable object, plus a text/code editor and ISO reference data for the web UI.

| | |
|---|---|
| **Layer** | Administration |
| **Kind** | Micro services with a large web front-end |

## Purpose

Configuration and request objects in SysWeaver are plain classes documented with XML comments and `Edit*` attributes. `TypeService` describes those types to the browser, which renders appropriate editors (numbers with ranges, sliders, passwords, multi-line text, enums and flags, collections and maps, languages, countries, currencies, …). The same web front-end is used wherever the UI needs to fill in an object, e.g. API parameter forms in the API explorer and pop-up dialogs in [SysWeaver.MicroService.ServerManager](../SysWeaver.MicroService.ServerManager/README.md).

## How it fits into SysWeaver

```mermaid
flowchart LR
  Types["classes<br/>XML docs and Edit attributes"] --> TS["TypeService"]
  TS --> Info["type info and default instances"]
  Info --> Editor["browser object editor<br/>edit/Edit.js"]
  Iso["IsoDataService"] --> Editor
  Files["text files in the UI"] --> Text["edit/text.html<br/>Ace code editor"]
```

## Key features

- `GetTypeInfo` / `GetDefaultInstance`: type descriptions (members, flags, ranges, documentation) and default instances, cached per type; the `Edit*` attributes of a member are also found on an overridden or hidden member of a base type and on the interface member a property implements (`EditAttributeLookup`)
- `GetTypeInfoTable`: the members of a type as a data table
- A type information page (`edit/type.html`) linked from type names in tables, and `GetApiInfo` (`Api/debug/GetApiInfo`, Dev) for detailed API documentation; `GetApiIoInfo` (`Api/debug/GetApiIoInfo`, Dev) lists the enabled input / output serializers, the request compression methods, the binary GET argument types and the size limits (`ApiIoInfo`, used by explore/apihelp.html and the Curl tab of explore/api.html)
- A text/code editor (`edit/text.html`, based on Ace) registered as the extension editor for common text file types (`.txt`, `.json`, `.cs`, `.js`, `.xml`, `.log`, …)
- `IsoDataService` registers the ISO data module (languages, countries, currencies, phone prefixes) used by the editor's lookups

## Key components

- [`TypeService`](TypeService.cs) — the type metadata micro service, served under `edit/`; parameters: [`TypeParams`](TypeParams.cs) (`InstanceName`, `PerMon`)
- [`IsoDataService`](IsoDataService.cs) — hosts the `IsoDataHttpServerModule`
- [`TypeDesc`](TypeDesc.cs), [`TypeMemberDesc`](TypeMemberDesc.cs), [`TypeMemberFlags`](TypeMemberFlags.cs) — the type and member descriptions sent to the browser
- [`ApiInfo`](ApiInfo.cs), [`ApiIoInfo`](ApiIoInfo.cs) — the results of `GetApiInfo` and `GetApiIoInfo`
- [`EditAttributeLookup`](EditAttributeLookup.cs) — finds the `Edit*` attributes of a member, also on base and interface members

## Using it

```json
[
  { "Type": "SysWeaver.MicroService.TypeService, SysWeaver.MicroService.Edit" },
  { "Type": "SysWeaver.MicroService.IsoDataService, SysWeaver.MicroService.Edit" }
]
```

## Limitations and considerations

- Editing quality depends on the XML documentation and edit attributes on the types.
- `GetTypeInfo` / `GetDefaultInstance` are anonymous and a name that isn't cached resolves a client supplied type name, so uncached lookups are rate limited: 40 per 10 seconds per client address (the address the server resolves: forwarded addresses only from trusted proxies, IPv6 by /64) and 200 per 10 seconds server wide, over the limit is 429. Answers served from the caches are not counted; unknown or disallowed names are not cached by `GetTypeInfo`.
- Only public types accepted by the data-type rules of `TypeFinder` are described; sessions with the debug role get additional details.

## Folder layout

| Folder | Content |
|---|---|
| [`srcWeb/`](srcWeb/README.md) | Embedded web assets: object editor, type information page, text / code editor, vendored Ace and Prettier |

## Relationships

- **Project:** [`SysWeaver.MicroService.Edit.csproj`](SysWeaver.MicroService.Edit.csproj)
- **Builds on:** [SysWeaver.Docs](../SysWeaver.Docs/README.md), [SysWeaver.HttpServer.IsoDataModule](../SysWeaver.HttpServer.IsoDataModule/README.md), [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md), [SysWeaver.MicroServices](../SysWeaver.MicroServices/README.md)
- **Used by:** [SysWeaver.Services](https://github.com/dosh1974/SysWeaver.Services) applications: ComfyUiService, ExchangeRateService, FakeEmailService, FakeTextService, HttpBenchService, IpLocationService, ReverseProxyClient, ReverseProxyServer, SwLanCertManager, SwServerManager, ThumbnailService, TranslationService, WebServerService
- **Third-party:** Ace editor and Prettier (bundled browser scripts)
