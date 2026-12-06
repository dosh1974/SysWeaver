# SysWeaver.BrowserRelay

[⬆ SysWeaver overview](../README.md)

> Make the server's http requests through a user's browser page: the server reaches what the user's browser can reach (a local LLM on the user's computer, a server on the user's network) without exposing it to the internet.

| | |
|---|---|
| **Layer** | Networking |
| **Kind** | Library with a micro service and a page script |

## Purpose

A public SysWeaver server can't (and shouldn't) connect to `http://localhost:1234` of its users. With the relay, code on the server uses an ordinary `HttpClient` whose requests are made by the user's open page (`fetch`), so a user can use their own LM Studio / Ollama / ComfyUI with a public site, nothing is forwarded or opened on their network.

## How it fits into SysWeaver

```mermaid
sequenceDiagram
  participant C as Server code (ex: OpenAiService)
  participant S as BrowserRelayService
  participant P as User's page (relay.js)
  participant T as Target (http://localhost:1234)
  P->>S: Work (long poll)
  C->>S: HttpClient.SendAsync (CreateHttpClient(owner))
  S-->>P: request { Id, Method, Url, Headers, Body }
  P->>T: fetch (CORS, credentials omitted)
  T-->>P: response (streamed)
  P->>S: Respond Seq 0 (status, headers), 1..n (body parts), End
  S-->>C: HttpResponseMessage (body streamed from the parts)
```

## Key features

- **Transparent:** `CreateHttpClient(owner)` / `CreateHandler(owner)` give a normal `HttpClient` / `HttpMessageHandler`; any code or SDK that accepts one works unchanged (the SysWeaver AI services take one: `new OpenAiService(params, httpClient)`, also Anthropic, Google, ComfyUI). The url the SDK builds is the url the page fetches.
- **Streaming:** the page sends the body in parts as it arrives (a part when the previous one was answered, so parts grow while the server is busy), the server feeds them to the response stream: server sent events stream. Disposing the response early (or cancelling the request) makes the page abort the fetch.
- **Per user:** requests of a user only go to that user's pages (any page of the user that relays; a request is leased to one page). Only logged in users relay.
- **Opt in, page side allow list:** a page relays only after `Sw.Relay.Start({ Allow })`, and only fetches the urls its `Allow` accepts (ex: the origins of the servers the user entered in that browser), so the server can't make a page fetch anything else.
- **Failure handling:** no page relaying (after a 5 s grace for a page that just started) → the request fails at once; a request no page picks up fails after `PickupTimeoutSeconds`; a page that stops asking for work (`PageTimeoutSeconds`) fails its requests; a page that drops a request (reloaded) fails it.
- **Header filter:** only `ForwardHeaders` are relayed (default: the AI apis' headers: Content-Type, Accept, Authorization, x-api-key, anthropic-*, x-goog-api-key, OpenAI-Organization / -Project): every extra header must be allowed by the target's CORS, and SDKs add telemetry headers that local servers don't allow. The browser's forbidden headers are never relayed; Content-Encoding / Content-Length of a response are dropped (the browser already decoded the body).
- **The "browser+" marker:** `BrowserRelayUrl.Parse("browser+http://localhost:1234/v1", out relayed)`: a configuration string can say "through the browser" (EffectWeaver's AI connections use it).

## Key components

- [`BrowserRelayService`](BrowserRelayService.cs) — the micro service (`Api/relay/Work`, `Api/relay/Respond`), `CreateHttpClient`, `CreateHandler`, `IsConnected`, `OwnerOf`
- [`BrowserRelayParams`](BrowserRelayParams.cs) — time outs, limits, the relayed headers
- [`BrowserRelayUrl`](BrowserRelayUrl.cs) — the "browser+" marker
- [`BrowserRelayMessages`](BrowserRelayMessages.cs) — the messages between the service and the page
- [`srcWeb/relay/relay.js`](srcWeb/relay/relay.js) — `Sw.Relay` (`Start({ Allow, OnChange })`, `Stop()`, `State`, `AllowOrigins(urls)`), served at `/relay/relay.js`

## Using it

Manifest (before the http servers; the page script is served by `StaticDataHttpServerService`):

```json
{ "Type": "SysWeaver.BrowserRelay.BrowserRelayService, SysWeaver.BrowserRelay",
  "Params": { "PageTimeoutSeconds": 40, "PickupTimeoutSeconds": 20 } }
```

Server:

```csharp
var relay = manager.TryGet<BrowserRelayService>();
var owner = BrowserRelayService.OwnerOf(context);       // the logged in user
var ai = new OpenAiService(new OpenAiParams { EndPoint = "http://localhost:1234/v1", ApiKey = "none" }, relay.CreateHttpClient(owner));
```

Page (after `sw/core.js`):

```html
<script src="../relay/relay.js"></script>
<script>Sw.Relay.Start({ Allow: Sw.Relay.AllowOrigins(["http://localhost:1234/v1"]) });</script>
```

## Limitations and considerations

- The page must stay open (a hidden page keeps working: fetch loops and a Web Lock; timers only after a failure).
- The target must allow the page's origin (CORS): LM Studio "Enable CORS", Ollama `OLLAMA_ORIGINS`, ComfyUI `--enable-cors-header`. A failed fetch can't tell why (the browser says "Failed to fetch" for a server that isn't running, a CORS refusal and a blocked local network access alike).
- Chromium's local network access: a public https page that fetches a local / private address gets a permission prompt; http to a private (not loopback) address is sent with `targetAddressSpace: "local"`. Focused on Chromium browsers for now.
- Bodies travel as base64 in json (a third larger): requests up to `MaxRequestBytes` (32 MB), responses in parts; fine for AI apis, not meant for bulk transfers.
- Each request costs a round trip to the page plus one per response part; latency is the page's, not the server's.
- Libraries that only take a url (not an `HttpClient` / handler) can't be relayed yet (planned: a loopback listener with a random url per user).

## Relationships

- **Project:** [`SysWeaver.BrowserRelay.csproj`](SysWeaver.BrowserRelay.csproj)
- **Builds on:** [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md)
- **Related:** [SysWeaver.ReverseProxy](../SysWeaver.ReverseProxy/README.md) (the same long poll idea, with a C# client on a private machine instead of a page)
- **Used by:** EffectWeaver's shader editor (AI connections "through this browser")
