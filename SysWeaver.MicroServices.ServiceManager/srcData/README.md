# srcData

[⬆ SysWeaver.MicroServices.ServiceManager](../README.md)

> The web page plugins of the systems the service manager reports itself: the `EnvInfo` and `ServiceManager` tabs of the statistics page and the *Memory* card of the home page.

| | |
|---|---|
| **Project** | [SysWeaver.MicroServices.ServiceManager](../README.md) |
| **Kind** | Embedded data (statistics page and home page plugins) |

## Purpose

The statistics page ([`srcWeb/services/stats.html`](../srcWeb/services/stats.html)) shows a tab for every statistics plugin of the running services. The service manager registers itself, so the plugins in its own assembly are always shown. They are for the values that `ServiceManager.GetStats` adds besides the services: the environment (`EnvInfo`), the manager itself, and the failures counted by every system. The plugin contract is in [srcWeb "Statistics plugins"](../srcWeb/README.md#statistics-plugins).

The home page (SysWeaver.HttpServer `app/Home.html`) shows the cards of the home card plugins of the running services; the contract is in [SysWeaver.HttpServer app "Home card plugins"](../../SysWeaver.HttpServer/srcWeb/app/README.md#home-card-plugins).

## How it is built

The `EmbedLocal` target of [`SysWeaver.MicroServices.ServiceManager.csproj`](../SysWeaver.MicroServices.ServiceManager.csproj) runs `Compress.exe -Methods br .\srcData\*+ .\data` (scripts are minified), and the generated `data/**/*.br` files (not in git) are embedded as `SysWeaver.MicroService.data.Plugins.<Kind>.<Name>.js.br` (`Services`: statistics page, `Home`: home page).

## Contents

| Item | Description |
|---|---|
| [`Plugins/Services/EnvInfo.js`](Plugins/Services/EnvInfo.js), [`EnvInfo.json`](Plugins/Services/EnvInfo.json) (tab *Environment*) | `swStatsPlugin_EnvInfo`: a facts strip (application, executable, machine, operating system, platform, processor, 64-bit process, started), the KPI tiles *Uptime* and *Working set* (with a sparkline) and every `EnvInfo` value |
| [`Plugins/Services/ServiceManager.js`](Plugins/Services/ServiceManager.js), [`ServiceManager.json`](Plugins/Services/ServiceManager.json) (tab *Service manager*) | `swStatsPlugin_ServiceManager`: the KPI tiles *Services*, *Lock contention* (per second, from the change of `Monitor.LockContentionCount`, with a sparkline), *Systems* and *Failures*; the exception trackers of every system that counted failures, the latest first; the values of `ServiceManager`, `MovingAverage` and `TaskExt` |
| [`Plugins/Home/Memory.js`](Plugins/Home/Memory.js), [`Memory.json`](Plugins/Home/Memory.json) | `swHomeCard_Memory`: the *Memory* KPI tile of the home page (card id `P.Memory`, sizes 1x2 and 2x2): the working set of the process with a sparkline, updated every 5 s, a click opens the EnvInfo tab of the statistics page; hidden until the user shows it, only for users who may read the statistics |

## Relationships

- **Part of:** [SysWeaver.MicroServices.ServiceManager](../README.md)
- **Loaded by:** the statistics page [`srcWeb/services/stats.js`](../srcWeb/services/stats.js), through `Api/debug/StatsPlugin.js`, and the home page (SysWeaver.HttpServer `app/home.js`), through `Api/HomeCard.js` ([`ServiceManager.Plugins.cs`](../ServiceManager.Plugins.cs))
