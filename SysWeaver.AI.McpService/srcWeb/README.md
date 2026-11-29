# srcWeb

[⬆ SysWeaver.AI.McpService](../README.md)

> Source of the embedded MCP debug and connect pages.

| | |
|---|---|
| **Project** | [SysWeaver.AI.McpService](../README.md) |
| **Kind** | Embedded web assets |

## Purpose

This folder contains the `mcp_tools/` and `mcp_connect/` sub folders. The `EmbedLocal` target in [`SysWeaver.AI.McpService.csproj`](../SysWeaver.AI.McpService.csproj) runs `Compress.exe -Methods br .\srcWeb\*+ .\web` before each build. The generated `web/**/*.br` files (not in git) are embedded as resources and served as `mcp_tools/...` and `mcp_connect/...` relative to the site root.

## Contents

| Item | Description |
|---|---|
| [`mcp_tools/`](mcp_tools/README.md) | The *Admin / MCP debug* page |
| [`mcp_connect/`](mcp_connect/README.md) | The MCP connect page (`{Url}/index.html` redirects to it): the url and the headers of a pasted API key |

## Relationships

- **Part of:** [SysWeaver.AI.McpService](../README.md)
