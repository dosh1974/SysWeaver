# SysWeaver.MicroService.ChartJs

[⬆ SysWeaver overview](../README.md)

> Charts for SysWeaver using Chart.js: a typed chart configuration model, automatic charts from table data, performance charts, chart export and AI tool integration.

| | |
|---|---|
| **Layer** | Media |
| **Kind** | Micro service with a web front-end |

## Purpose

Let services return charts as data — and let users chart any table — with rendering done in the browser by Chart.js (bundled, v4.5.0, with the data-labels plugin).

## How it fits into SysWeaver

```mermaid
flowchart LR
  Table["table data APIs"] --> CJ["ChartJsService"]
  Perf["method performance data"] --> CJ
  AI["AI tools"] --> CJ
  CJ --> Cfg["ChartJsConfig (JSON)"]
  Cfg --> UI["chart/chart.html"]
  UI --> Exporters["chart exporters<br/>user storage links, Excel"]
```

## Key features

- Server-side model of the Chart.js configuration (`ChartJsConfig`: datasets, scales, legends, titles, tooltips, plugins) and a simpler `Chart` model (bar, line, pie, doughnut, polar area)
- `TableChart` API: charts any table-data API (key and value columns) the caller is allowed to use
- `PerformanceChart`: a debug menu item graphing active and peak method calls
- Chart export through exporters contributed by other services (`IHaveChartExporters`); when a user storage service is present, charts can also be saved as private, protected or public links
- AI tools (`BuildChart`, `DisplayChart` and the advanced variants `BuildAdvancedChart` / `DisplayAdvancedChart` taking a full `ChartJsConfig`) so assistants can produce charts in chat; only `BuildChart` is also offered to MCP clients (the others are `[AiHideMcp]`)
- `DisplayChartDocument(url)` (AI tool, not over MCP): shows the chart of a chart document (a `.chart.json` url of the chat's file store, ex: from the chart agent, or an url of Chart.js json on this server, read with the user's session) in the chat; the json is kept with the message
- Chart agent: in [SysWeaver.MicroService.ChartJs.AI](../SysWeaver.MicroService.ChartJs.AI/README.md) (`charts.ChartAgentTemplate()`); it draws charts with `Render`
- `ChartJsService.Render(json, width, height, svg, transparent, request, timeout)`: draws a chart on the server exactly as the chart page shows it: the json is put in an expiring AI file store (`IAiFileStores`, readable without a session), the browser opens `chart/chart.html?q=...` at the request's prefix and the page's own export (`Sw.Chart.RenderImage`) answers the image (`IBrowserService.EvaluateInPage`); the default theme
- Chat link handler (`IChatStoreLinkHandler.HandleLink`): a `chart/chart.html?q=...` link from a chat is stored as a chart file in the user storage (private, protected or public)

## Key components

- [`ChartJsService`](ChartJsService.cs) — the micro service: chart APIs, table charts, exporter registry and AI tools
- [`ChartJsConfig`](ChartJsConfig.cs) — root of the typed Chart.js configuration model
- [`Chart`](Chart.cs) — simplified chart description used by the AI tools
- [`TableChartParams`](TableChartParams.cs) — input of the `TableChart` API (table API, key and value columns, table request options)
- [`ChartDocument`](ChartDocument.cs) — the checks of a chart document (`Problems`: errors for what Chart.js 4 and the chart page can't draw, warnings for what draws badly); the chart agent and `DisplayChartDocument` use them
- [`UserStorageChartExporter`](UserStorageChartExporter.cs) — the private / protected / public link exporters (only with a user storage service)

## Using it

```json
{
  "Type": "SysWeaver.MicroService.ChartJsService, SysWeaver.MicroService.ChartJs"
}
```

## Limitations and considerations

- Rendering happens client-side; charts are only as capable as the bundled Chart.js version (no date adapter: no time scales). A server side render (`Render`, the chart agent) needs a browser service and an AI service (the AI file store), and loads the chart page from the server's own address (the request's prefix) with the default theme.
- Table charts need the local API module (`ApiHttpServerModule`), resolved when the service starts; `TableChartAvailable` reports whether it was found.

## Folder layout

| Folder | Content |
|---|---|
| [`srcWeb/`](srcWeb/README.md) | Embedded web assets: the chart page, chart type icons and the bundled Chart.js libraries |

## Relationships

- **Project:** [`SysWeaver.MicroService.ChartJs.csproj`](SysWeaver.MicroService.ChartJs.csproj)
- **Builds on:** [SysWeaver.Serialization.NewtonsoftJson](../Serialization/SysWeaver.Serialization.NewtonsoftJson/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md), [SysWeaver.WebBrowser](../SysWeaver.WebBrowser/README.md) (server side rendering)
- **Used by:** [SysWeaver.MicroService.ChartJs.Excel](../SysWeaver.MicroService.ChartJs.Excel/README.md), [SysWeaver.MicroService.ServerManager](../SysWeaver.MicroService.ServerManager/README.md), [ExchangeRateService](https://github.com/dosh1974/SysWeaver.Services/blob/main/ExchangeRateService/README.md), [HttpBenchService](https://github.com/dosh1974/SysWeaver.Services/blob/main/HttpBenchService/README.md)
- **Third-party:** Chart.js, chartjs-plugin-datalabels and canvas2svg (bundled browser scripts; Hammer.js is bundled but not loaded)
