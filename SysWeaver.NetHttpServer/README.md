# SysWeaver.NetHttpServer

[⬆ SysWeaver overview](../README.md)

> HTTP listener adapter for the SysWeaver pipeline based on `System.Net.HttpListener`.

| | |
|---|---|
| **Layer** | Web platform |
| **Kind** | Library |

## Purpose

The lightweight, dependency-free way to host the SysWeaver HTTP pipeline. It listens on the configured prefixes and forwards each request to [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md).

## How it fits into SysWeaver

```mermaid
flowchart LR
  Prefixes["ListenOn prefixes"] --> HL["HttpListener"]
  HL --> Pipe["HttpServerBase pipeline"]
  Cert["certificate providers"] -.->|netsh binding| HL
  FW["firewall handler"] -.->|rules per prefix| HL
```

## Key features

- Listens on any number of prefixes (`http(s)://host:port/path/`), including paths and host names.
- Validates each prefix and, with `IgnoreBadPrefixes` (default), skips prefixes that fail (invalid, or HTTPS without a certificate) instead of failing the server.
- Binds certificates from SysWeaver certificate providers to HTTPS ports and re-binds them when a provider reports a new certificate.
- Optional firewall rule per prefix (`AddToFirewall`).
- Local only prefixes stay local: http.sys listens on every interface and routes a request by its `Host` header, so a remote client sending `Host: localhost` would reach a `http://localhost:port/` prefix. Requests that match a prefix whose host is `localhost` (or `*.localhost`, `127.x.x.x`, `[::1]`) are refused with 400 unless the connection comes from a loopback address (counted in the `LocalOnlyRefused.` stats).
- Pause mode answering requests with 503, and graceful shutdown waiting up to `SecondsToWait` for pending requests.

## Key components

- [`NetHttpServer`](NetHttpServer.cs) — the `HttpServerBase` implementation on `HttpListener`
- [`NetHttpServerParams`](NetHttpServerParams.cs) — listen prefixes and server options
- [`NetHttpServerRequest`](NetHttpServerRequest.cs) — the `HttpServerRequest` wrapper around an `HttpListenerContext`

## Using it

Through [SysWeaver.MicroService.NetHttpServer](../SysWeaver.MicroService.NetHttpServer/README.md).

## Limitations and considerations

- HTTPS certificate binding uses `netsh http` and is only implemented on Windows (elevated rights required); use [SysWeaver.AspHttpServer](../SysWeaver.AspHttpServer/README.md) for HTTPS on other platforms or for HTTP/2 and HTTP/3.
- HttpListener on Windows requires administrator rights or URL reservations for non-localhost prefixes.
- The default `ListenOn` is external HTTPS on port 443; configure prefixes explicitly.
- Response headers and many connections: under load, requests to a HttpListener wait for whole timer ticks inside the server process, and far more
  often once a response has headers of its own (such as the security headers of `HttpServerBaseParams`). Measured 2026-11-28 with a bare
  HttpListener and a separate client process, 64 keep-alive connections:

  | | No headers | Five security headers |
  |---|---|---|
  | Default timer (15.6 ms) | ~220 000 requests/s | ~22 000 requests/s, 17 % of the requests wait a tick |
  | 1 ms timer | ~300 000 requests/s | ~112 000 requests/s, no wait over 10 ms |

  The cpu time per request is the same, and with 1 to 8 connections there is no difference. So `HighTimerResolution` (default true, Windows) asks
  for a 1 ms timer resolution while the server listens. It costs more timer interrupts (power); set it false on battery powered machines. Turning a
  security header off (null / false) also helps. Kestrel ([SysWeaver.AspHttpServer](../SysWeaver.AspHttpServer/README.md)) is not affected.

## Relationships

- **Project:** [`SysWeaver.NetHttpServer.csproj`](SysWeaver.NetHttpServer.csproj)
- **Builds on:** [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md)
- **Used by:** [SysWeaver.MicroService.NetHttpServer](../SysWeaver.MicroService.NetHttpServer/README.md), [SysWeaver.Security.Acme](../SysWeaver.Security.Acme/README.md)
