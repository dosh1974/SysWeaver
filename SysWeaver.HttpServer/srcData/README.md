# srcData

[⬆ SysWeaver.HttpServer](../README.md)

> Embedded data files of the web server: the built-in probe urls of the probe trap, the `HttpServer` tab of the statistics page and the *Web server* card of the home page.

| | |
|---|---|
| **Project** | [SysWeaver.HttpServer](../README.md) |
| **Kind** | Embedded data |

## How it is built

The `EmbedLocal` target of [`SysWeaver.HttpServer.csproj`](../SysWeaver.HttpServer.csproj) compresses the files into the generated `data/` folder (not in git), whose `**/*.br` files are embedded:

- `Compress.exe -OptimizeWebFiles false -Methods br .\srcData\* .\data`: the data files in this folder, as they are,
- `Compress.exe -Methods br .\srcData\Plugins\*+ .\data\Plugins`: the web page plugins (statistics page and home page), minified.

## Contents

| Item | Description |
|---|---|
| [`ProbeUrls.txt`](ProbeUrls.txt) | The built-in probe urls of the probe trap (`.env*`, `.git/*`, cloud and docker credentials, terraform state, keys, dumps), see "Probe trap" in the [project README](../README.md) |
| [`Plugins/Services/HttpServer.js`](Plugins/Services/HttpServer.js), [`HttpServer.json`](Plugins/Services/HttpServer.json) (tab *Web server*) | `swStatsPlugin_HttpServer`, the `HttpServer` tab of the statistics page of the service manager: the KPI tiles *Requests*, *Traffic*, *Sessions* (with sparklines) and *Cache hits* (a meter), the traffic and session values, the failures of the server (its exception trackers) and the security values (intrusion reports, probe trap, script policy reports). The service manager finds it with every web server, since they all derive from `HttpServerBase` (the plugin contract: [SysWeaver.MicroServices.ServiceManager srcWeb "Statistics plugins"](../../SysWeaver.MicroServices.ServiceManager/srcWeb/README.md#statistics-plugins)) |
| [`Plugins/Home/HttpServer.js`](Plugins/Home/HttpServer.js), [`HttpServer.json`](Plugins/Home/HttpServer.json) | `swHomeCard_HttpServer`, the *Web server* card of the home page (card id `P.HttpServer`, sizes 2x4, 4x2 and 1x6): requests per second with a sparkline, traffic, sessions (signed in) and cache hits, updated every 5 s; *Statistics* opens the HttpServer tab of the statistics page; only for users who may read the statistics (the contract: [app "Home card plugins"](../srcWeb/app/README.md#home-card-plugins)) |

## Relationships

- **Part of:** [SysWeaver.HttpServer](../README.md)
- **Used by:** `HttpProbeTrap` (`ProbeUrls.txt`), the statistics page of [SysWeaver.MicroServices.ServiceManager](../../SysWeaver.MicroServices.ServiceManager/README.md) (`Plugins/Services/HttpServer.js`) and the home page ([`srcWeb/app`](../srcWeb/app/README.md), `Plugins/Home/HttpServer.js`)
