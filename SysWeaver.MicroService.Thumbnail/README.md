# SysWeaver.MicroService.Thumbnail

[⬆ SysWeaver overview](../README.md)

> Instant thumbnails for any file served from disc: append a size key such as `?Thumb32x32` to the file's URL.

| | |
|---|---|
| **Layer** | Media |
| **Kind** | Micro service (file transformer + HTTP module) |

## Purpose

Galleries and file browsers need previews. This service transforms requests for files served by the file module into thumbnails — images, video frames, pictures of sounds and whatever other media info creators are registered — and falls back to file-type icons for everything else.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Req["GET /photos/a.jpg?Thumb32x32"] --> FM["FileHttpServerModule"]
  FM --> TS["ThumbnailService"]
  TS --> MI["MediaInfo<br/>image / video / audio / plug-ins"]
  TS --> Icon["file type icon fallback<br/>IconHttpServerModule"]
```

Thumbnails are produced by `MediaInfo` of [SysWeaver.Media](../SysWeaver.Media/README.md): images always, video frames when [SysWeaver.Media.Video](../SysWeaver.Media.Video/README.md) is deployed, pictures of sounds by [SysWeaver.Media.Audio](../SysWeaver.Media.Audio/README.md) (referenced, so always deployed), and SVG/GLSL previews when [SysWeaver.MicroService.MediaThumbnail](../SysWeaver.MicroService.MediaThumbnail/README.md) is running.

## Key features

- One file transformer per configured resolution (`Resolutions`, key = `Prefix` + `WIDTHxHEIGHT`); resolutions can also be added and removed at run time (`AddThumbSize` / `RemoveThumbSize`, use counted)
- Thumbnails of web media: `thumbnail/<key>.png?<url>` returns a thumbnail of an `http(s)` URL
- In-memory caching of media information (`CacheSeconds`) on top of the on-disc `MediaInfo` cache; a failed build (ex: the remote thumbnail service was down) is retried after `RetryFailedSeconds`
- `Invalidate(filename)` forgets the cached information and thumbnails of a file of every size (ex: after an upload replaced it)
- Audio icons (`AudioIcons`): `Art`, the default, is an image of the sound (its style and colors from an analysis of the sound), `Waveform` the classic waveform; cached icons of the other kind are made again when it changes
- Performance monitoring (`PerMon`) and cache statistics

## Key components

- [`ThumbnailService`](ThumbnailService.cs) — the file transformer and HTTP module
- [`ThumbnailParams`](ThumbnailParams.cs) — prefix, resolutions, cache duration, failure retry time, the kind of audio icon and performance monitoring

## Using it

```json
{ "Type": "SysWeaver.MicroService.ThumbnailService, SysWeaver.MicroService.Thumbnail",
  "Params": { "Resolutions": [ "32x32", "64x64" ], "AudioIcons": "Art" } }
```

List it after the icon module and a file module.

## Limitations and considerations

- **Untrusted urls:** a thumbnail of `thumbnail/[name].png?[url]` (anyone may ask) is only made for urls whose host is a public internet address (`WebTools.IsPublicUrlAsync`): never the server itself, the LAN or a cloud metadata service. `AllowPrivateUrls` allows private addresses (a LAN site). The build runs in a `WebTools.UntrustedUrls()` scope: its downloads (the file hash, the image) use the public address client, checked on every connection, so a redirect or a name that changes its address (DNS rebinding) can't reach an internal address either; web video urls are refused (ffmpeg opens urls itself). These thumbnails are cached apart from the ones that server code makes.

- Requires the icon module and a file module; only files served by the file module are covered
- Unsupported formats get file-type icons rather than previews
- Resolutions are maximum sizes for guidance; the image is fitted inside

## Relationships

- **Project:** [`SysWeaver.MicroService.Thumbnail.csproj`](SysWeaver.MicroService.Thumbnail.csproj)
- **Builds on:** [SysWeaver.HttpServer.IconModule](../SysWeaver.HttpServer.IconModule/README.md), [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md), [SysWeaver.Media](../SysWeaver.Media/README.md), [SysWeaver.Media.Audio](../SysWeaver.Media.Audio/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md)
- **Packages:** `FFmpeg.AutoGen.Bindings.DynamicallyLoaded` (no code of this project uses it directly)
