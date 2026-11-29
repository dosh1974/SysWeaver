# mcp_connect

[⬆ srcWeb](../README.md)

> The MCP connect page: the url of an MCP end point and the authorization headers of a pasted API key, ready to copy.

| | |
|---|---|
| **Project** | [SysWeaver.AI.McpService](../../README.md) |
| **Kind** | Embedded web assets |

## Purpose

How an MCP client connects. The McpService redirects `{Url}/index.html` (`McpParams.Url`, default `mcp`: `/mcp/index.html`) and a browser
`GET` of the end point (`Accept: text/html`, ex: opening `/mcp` in a browser) to `mcp_connect/index.html?url={Url}`. Temporary servers do
the same (`/mcp_{guid}/index.html` → `?url=mcp_{guid}`). MCP clients are not affected: they `POST` (or `GET` with
`Accept: text/event-stream`, answered 405). The page is public: it shows nothing secret by itself.

## Contents

| Item | Description |
|---|---|
| [`index.html`](index.html) | The page (`sw/core.js`, `sw/ui.js`), `<body data-sw-main="mcpConnectMain()">` |
| [`mcp_connect.js`](mcp_connect.js) | `mcpConnectMain()` |
| [`mcp_connect.css`](mcp_connect.css) | `.mcpc-body`, `.mcpc-rows` (label / value / copy rows, as the debug page's `.mcpd-rows`), `.mcpc-config` |

## Behavior

1. *Connection*: the full url of the end point (the `url` query parameter: a relative path only, else `mcp`) with a copy button.
2. *API key*: a password box (reveal). The key stays in the page (never sent). Its headers are shown redacted (the last 4 characters),
   the copy buttons copy the real header lines:
   * `Authorization: Bearer <key>` and `x-api-key: <key>`;
   * `Authorization: Basic base64(name:key)` only for a `name:key` API key (SimpleAuthorizer's keys: Bearer / x-api-key send the key
     part, Basic the name and the key; the auth manager's Basic scheme is `user:password`). A key without a name (ex: a temporary
     server's) has no Basic header.
   * *Client config*: `{"mcpServers": {"mcp": {"type": "http", "url": ..., "headers": {"Authorization": "Bearer <key>"}}}}`.

## Relationships

- **Part of:** [srcWeb](../README.md) of [SysWeaver.AI.McpService](../../README.md)
- **Served from:** `McpService.Handler` (`ConnectPage`, `ConnectHandler`: the redirect).
