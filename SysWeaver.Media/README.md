# SysWeaver.Media

[⬆ SysWeaver overview](../README.md)

> Media fundamentals shared by the media-related services: media type classification, media information, image processing helpers built on ImageMagick, and the contracts for screenshot and web-thumbnail services.

| | |
|---|---|
| **Layer** | Media |
| **Kind** | Library |

## Purpose

Provide the common media vocabulary so thumbnails, uploads, user images and the media viewer agree on file types, sizes and processing.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Media["SysWeaver.Media<br/>types, info, image tools, contracts"]
  Media --> Audio["Media.Audio"]
  Media --> Video["Media.Video"]
  Media --> Thumb["Thumbnail services"]
  Media --> CUI["Custom user images"]
```

`MediaInfo` reads images itself (ImageMagick) and finds the readers of [SysWeaver.Media.Video](../SysWeaver.Media.Video/README.md) and [SysWeaver.Media.Audio](../SysWeaver.Media.Audio/README.md) by reflection, so those assemblies are optional at run time.

## Key features

- Classification of file extensions into image, video, audio or none (`MediaFileTypes.GetMediaType`)
- Media information (size, duration, fps, description) plus an optional icon (thumbnail) file, cached on disc per icon size (`FileMetaDataDbAsync`); a cached audio icon of another kind than `AudioIconKind` (`IconKind`, ex: "Art" or "Waveform") is made again
- Pluggable per-extension media info creators (`MediaInfo.AddMediaInfoCreator`) that are tried before the built-in readers
- ImageMagick helpers: scale to fill (crop) or fit (optionally extend), read images from files, urls and memory, convert and save `ImageData32`
- Colour space conversions: sRGB, linear RGB, OkLab, OkLch, OkHsv and OkHsl, and CSS colours from OkLch/OkHsv
- Screenshot request/response contracts (`ScreenshotRequest`, `ScreenshotJpegRequest`, `ScreenshotPngRequest`, `ScreenshotImageRequest`, `ScreenshotImageResponse`, namespace `SysWeaver.MicroService`) and the web thumbnail service contract `IThumbnailWebService`

## Key components

- [`MediaInfo`](MediaInfo.cs) — cached media information and icon creation for a file
- [`MediaFileTypes`](MediaFileTypes.cs) — file extension to `MediaTypes` table
- [`ImageTools`](ImageTools.cs) — ImageMagick based image helpers
- [`ColorSpace`](ColorSpace.cs) — Ok* colour space conversions
- [`IThumbnailWebService`](IThumbnailWebService.cs) — contract for screenshots of urls, implemented by [SysWeaver.MicroService.Thumbnail.Web](../SysWeaver.MicroService.Thumbnail.Web/README.md) and used by [SysWeaver.MicroService.MediaThumbnail](../SysWeaver.MicroService.MediaThumbnail/README.md)
- [`ScreenshotRequest`](ScreenshotRequest.cs), [`ScreenshotImageRequest`](ScreenshotImageRequest.cs), [`ScreenshotImageResponse`](ScreenshotImageResponse.cs) — the screenshot request / response types (url, size, scale, extra delay, format, quality)

## Using it

```csharp
// Information and a 128x64 icon (fitted, not cropped), cached per icon size
var info = await MediaInfo.GetAsync(@"C:\Media\clip.mp4", 128, 64, false);

// Scale an image to fill 256x256 (cropping) and save it as png
await ImageTools.FillInto("photo.jpg", "photo_256.png", 256, 256);
```

## Limitations and considerations

- ImageMagick is a large native dependency; image processing is CPU and memory intensive
- `ImageTools.ReadImage` downloads `http(s)://` names (15 second timeout, buffered up to 128 MB); `ReadImageWeb` returns null for unsuccessful status codes
- **Untrusted images:** thumbnails decode files that users upload and images that anyone may ask for, so [`ImageSecurity`](ImageSecurity.cs) hardens ImageMagick once, before the first read (module initializer and `ImageTools` type initializer): resource limits (width and height 32768, 256 megapixels in memory, 1 GB pixel cache memory, 2 GB disk, 1000 frames) and a security policy that denies the URL, HTTP, HTTPS, FTP, MVG, MSL, TEXT, TXT, LABEL, CAPTION, PANGO, EPHEMERAL, SCRIPT, VID, SHOW and Ghostscript (PDF, PS, EPS, XPS, AI) coders and the `@*` indirect read path (svg is kept, but can't fetch urls). `ImageTools.ReadImage*` read the header first and throw an `ArgumentException` above 100 megapixels, so a few KB png that claims 60000 x 60000 pixels is refused without allocating. At most `Environment.ProcessorCount` thumbnail builds (`MediaInfo.GetAsync`) decode at the same time.
- Video and audio information is only available when SysWeaver.Media.Video / SysWeaver.Media.Audio can be loaded

## Relationships

- **Project:** [`SysWeaver.Media.csproj`](SysWeaver.Media.csproj)
- **Builds on:** [SysWeaver.CommandLine](../SysWeaver.CommandLine/README.md), [SysWeaver.Storage](../SysWeaver.Storage/README.md)
- **Used by:** [SysWeaver.Media.Audio](../SysWeaver.Media.Audio/README.md), [SysWeaver.Media.Video](../SysWeaver.Media.Video/README.md), [SysWeaver.MicroService.CustomUserImage](../SysWeaver.MicroService.CustomUserImage/README.md), [SysWeaver.MicroService.MediaThumbnail](../SysWeaver.MicroService.MediaThumbnail/README.md), [SysWeaver.MicroService.Thumbnail](../SysWeaver.MicroService.Thumbnail/README.md), [SysWeaver.MicroService.Thumbnail.Web](../SysWeaver.MicroService.Thumbnail.Web/README.md)
- **Third-party:** Magick.NET (`Magick.NET-Q16-AnyCPU`)
