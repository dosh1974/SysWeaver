# srcWeb

[⬆ SysWeaver.MicroServices.ServiceManager](../README.md)

> Source of the embedded statistics page and of the card templates used by the service manager's monitoring tables.

| | |
|---|---|
| **Project** | [SysWeaver.MicroServices.ServiceManager](../README.md) |
| **Kind** | Embedded web assets |

## Purpose

This folder only contains the `services/` sub folder. The `EmbedLocal` target in [`SysWeaver.MicroServices.ServiceManager.csproj`](../SysWeaver.MicroServices.ServiceManager.csproj) runs `Compress.exe -Methods br .\srcWeb\services\* .\web\services` before each build. The generated `web/**/*.br` files (not in git) are embedded as resources and served as `services/...` relative to the site root.

## Contents

| Item | Description |
|---|---|
| [`services/cards.html`](services/cards.html) | Card templates for the table viewer (not a page): `problem` (rows of `ProblemsTable`, shown as cards by default) and `task` (rows of `SchedulerTable`, shown as a table by default) |
| [`services/stats.html`](services/stats.html), [`stats.js`](services/stats.js), [`stats.css`](services/stats.css) | The statistics page (menu *Monitoring / Statistics*, role `ops`): a tab "All" with the live table of every value (`Api/debug/StatsTable`) and one tab per statistics plugin |

## Statistics plugins

A service adds a tab to the statistics page by embedding a script named `data.Plugins.Services.<Name>.js` (compressed: `.js.br`) in its assembly, or in the assembly of one of its base classes:

1. Put the script in `srcData/Plugins/Services/<Name>.js` of the project. `<Name>` is the tab id (the url hash `#<Name>` opens the tab) and may only contain letters, digits and `_`. An optional `srcData/Plugins/Services/<Name>.json` next to it (`ServiceManager.PluginConfig`) gives the tab text and tool tip and who gets the tab: `{ "Title": "Web server", "Desc": "Requests, traffic, ...", "Icon": "speed", "Auth": "Ops,Debug", "Order": 1000 }` (`Title` default the name, translated by the server; `Auth` comma separated tokens, any one is enough; `Order` the place, lower first, then the order they were found).
2. Compress it into `data/` in the `EmbedLocal` target of the project and embed `data\**\*.br`:
   ```xml
   <Exec Command="..\_tools\compress\Compress.exe -Methods br .\srcData\Plugins\*+ .\data\Plugins" />
   <EmbeddedResource Include="data\**\*.br" Visible="false" />
   ```
3. When the service is registered, the service manager finds the script and its json (`ServiceManager.Plugins.cs`). The first assembly that supplies a name wins; a duplicate name is logged as a warning and ignored.

The script defines one global function, named `swStatsPlugin_<Name>` so that plugins never collide:

```js
/**
 * @param {StatsPluginContext} ctx - The page context (services/stats.js).
 * @returns {{Update: function(StatsPluginContext):void, Interval?: number, Dispose?: function():void} | function(StatsPluginContext):void}
 */
function swStatsPlugin_MyService(ctx) {
    const requests = Sw.Kpi({ Label: _TF("Requests", "..."), Icon: "speed", Span: 3 });
    const list = ctx.ValueList({ Title: _TF("All values", "..."), Rows: c => c.List("MyService") });
    ctx.Element.append(Sw.Grid({ Content: [requests, list.Card] }).E);
    return {
        Interval: 2000,
        Update: c => {
            requests.Set({ Value: c.Number(c.Value("MyService", "Requests per second", 0), 1), Unit: "/s" });
            list.Update(c);
        },
    };
}
```

- The script is loaded when its tab is shown for the first time. The function builds the view in `ctx.Element` and returns the view (or only its update function). It may be async.
- While the tab is shown and the window is visible, the page gets `Api/debug/StatsValues` every `Interval` ms (default 2000, at least 500) and calls `Update(ctx)`, with the new values in `ctx.Stats`.
- The page includes `sw/core.js`, `sw/ui.js` and `explore/table.js`, so a plugin builds its view from the shared page parts (`Sw.Grid`, `Sw.Card`, `Sw.Kpi`, `Sw.Facts`, `Sw.ListCard`, `Sw.Meter` ...) and the `st-*` classes of `stats.css`. It has no style sheet of its own.

`StatsPluginContext` (`stats.js`):

| Member | Description |
|---|---|
| `Name`, `Info` | The plugin name and its description from the server (`Name`, `Title`, `Assembly`, `Services`, `Script`) |
| `Element` | The element to build the view in |
| `Stats`, `Time` | The current values (`{ System, Name, Value, TF, Description }`, C# `Stats`) and when they were received (`Date.now()`) |
| `Get(system, name)`, `Value(system, name, fallback)` | A value, or its raw value |
| `List(system, prefix)`, `Systems()` | The values of a system (optionally only names with a prefix), the systems that have values |
| `Errors(system)` | The exception trackers of a system that counted failures (`{ Prefix, Count, Time, Exception }`, the latest first) |
| `Text(s)`, `Cell(el, s, flash)` | A value as text, or rendered into an element like a table cell (`Sw.Format.Value` / `Sw.Cells.Update` with the type and format of its `TF`) |
| `Label(name, prefix)`, `Number(v, decimals)` | A readable label for a name ("LockContentionCount" -> "Lock contention count"), a number with grouping |
| `ValueList(o)` | A card that lists values as rows: `{ Title, Sub, Span, Rows, Strip, Empty }` -> `{ Card, Update(ctx) }`; `Rows` is a function of the context that returns values, or an array of `[system, name, label]` |
| `Trend(o)` | A sparkline of the latest values of a number: `{ Max, Label }` -> `{ E, Push(value), Values }` |
| `Select(name)` | Show another tab (`"All"` or a plugin name) |

Server api (`ServiceManager.Plugins.cs`, role `ops`):

| Api | Description |
|---|---|
| `Api/debug/StatsPlugins` | The plugins of the running services that the user may get (the `Auth` of their json), by their `Order`: `Name`, `Title` (the tab text), `Desc`, `Icon`, `Tip` (the services and the assembly; the tab tool tip with `Desc`), `Assembly`, `Services`, `Script` |
| `Api/debug/StatsPlugin.js?"<Name>"` | The script of a plugin (`text/javascript`; the site's script policy only runs scripts from the site; an empty script for a plugin the user may not get) |
| `Api/debug/StatsValues` | The current values of every system, the rows of `Api/debug/StatsTable` as a list |

The framework plugins: `EnvInfo` and `ServiceManager` ([`../srcData`](../srcData/README.md)), `HttpServer` ([SysWeaver.HttpServer `srcData`](../../SysWeaver.HttpServer/srcData/README.md)).

## Relationships

- **Part of:** [SysWeaver.MicroServices.ServiceManager](../README.md)
- **Referenced by:** `ServiceManager.ProblemRow` (`[TableDataCard("problem@services/cards")]`), `ServiceManager.SchedulerTable` (`WithCard("+task@services/cards")`) and the menu item of `ServiceManager` (`[WebMenuEmbedded(..., "services/stats.html", ...)]`)
