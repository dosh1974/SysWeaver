# SysWeaver.MicroService.ChartJs.AI

[⬆ SysWeaver overview](../README.md)

> The chart agent: designs Chart.js charts as documents, and looks at them when a browser service can draw them.

| | |
|---|---|
| **Layer** | AI |
| **Kind** | Library (AI agent) |

## Purpose

An AI agent that makes charts that are correct and look designed. Models tend to hand over a chart with default colors and default styles; this agent's system prompt is mostly about design: a palette that reads on light and dark themes, accent and muted colors, fills and gradients, quiet axes, titles, legends and value labels.

## How it fits into SysWeaver

`ChartAgent` is a `TextAgent` of [SysWeaver.AI](../SysWeaver.AI/README.md): it builds `*.chart.json` documents (Chart.js 4 configurations) in the chat's file store with the document tools, and the chart page of [SysWeaver.MicroService.ChartJs](../SysWeaver.MicroService.ChartJs/README.md) shows them. Its answer is the document url and the chart page link; the chat that asked shows the chart with `DisplayChartDocument(url)`.

When the app has a browser service (`IBrowserService` of [SysWeaver.WebBrowser](../SysWeaver.WebBrowser/README.md), `ChartJsService.Browser`), the agent draws its charts on the server (`ChartJsService.Render`: the real chart page and its own export) and looks at them before it answers.

## Key components

- [`ChartAgent`](ChartAgent.cs):
  - `ChartAgentTemplate` (id `chart`, `MaxChars`), made by `ChartAgentExt.ChartAgentTemplate(charts)`.
  - `ChartAgent`: the document type `*.chart.json`, checked on every change by `ChartDocument.Problems` (of the chart service). It replaces `ConvertDocument` with its own tools.
  - `ChartAgentTools`: `ChartLink(url)` (the chart page link of a document); with a browser service also `ChartRender` (png or svg, width, height, transparent) and `ChartLookAt` (its own model looks at the drawn chart and answers a question).
- [`Prompts/ChartAgent.md`](Prompts/ChartAgent.md) — the system prompt (embedded): the configuration (pure json, Chart.js 4 syntax, the chart page's fields `KeepDesign`, `Title`, `ValueLabel`, `Precision`, `ValuePrefix` / `ValueSuffix`), choosing the chart type, the design rules, checking the result and the answer. `{{Render}}` and `{{Tools}}` are filled in with what the agent can do.

## Using it

Register the template on an AI service or a chat, with the chart service:

```csharp
ai.AddAgentTemplate<ChartAgent>(charts.ChartAgentTemplate());
```

## Limitations and considerations

- The charts use `"KeepDesign": true`, so the chart page draws them as designed instead of with the theme's palette and look.
- There is no date adapter: dates are labels, not time scales.
- Server side drawing needs a browser service and the AI file store service; the chart page is loaded from the server's own address with the default (light) theme.

## Relationships

- **Project:** [`SysWeaver.MicroService.ChartJs.AI.csproj`](SysWeaver.MicroService.ChartJs.AI.csproj)
- **Builds on:** [SysWeaver.AI](../SysWeaver.AI/README.md), [SysWeaver.MicroService.ChartJs](../SysWeaver.MicroService.ChartJs/README.md), [SysWeaver.WebBrowser](../SysWeaver.WebBrowser/README.md) (through the chart service)
