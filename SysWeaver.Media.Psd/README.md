# SysWeaver.Media.Psd

[⬆ SysWeaver overview](../README.md)

> Reader/writer for Adobe Photoshop (PSD / PSB) files: layers, masks, channels, groups and image resources, plus helpers to decode RGB images and extract text layers.

| | |
|---|---|
| **Layer** | Media |
| **Kind** | Library (includes vendored code) |

## Purpose

Access layered Photoshop documents, e.g. to extract layers, text or the composite image in content pipelines.

## Key features

- Load, edit and save PSD/PSB documents: layers, masks, channels, groups (layer sections), image resources and additional layer info
- Codecs for raw, PackBits RLE, ZIP and ZIP with prediction image data
- Decoding of the composite image or a single layer to `ImageData32` (RGBA, 8 bits per channel)
- Extraction of visible text layers (`PsdTextLayer`: name, text, rect, baseline) and `key=value` named layers as properties
- Layer image data is skipped when loading unless `LoadContext.LoadLayerImageData` is set (the composite image and the layer records, such as names, rects and text, are always loaded); a file loaded without it can't decode its layers or be saved
- Optional pooled composite image data (`LoadContext.PoolCompositeImageData`): one buffer rented from `ArrayPool` for all composite channels, read without copies through `Channel.ImageDataRawMemory` and returned by `PsdFile.Dispose`
- Per-layer callbacks (`OnPsdLayers`, `GetImageAndProcessPsdLayers`, with an option to load the layer image data) and listing of named visible layers
- Defensive parsing: corrupt or truncated files throw exceptions instead of allocating huge buffers or overflowing the stack

## Key components

- [`PsdImage`](PsdImage.cs) — SysWeaver helpers: decode images, enumerate layers, extract text layers
- [`PsdFile`](PsdFile/PsdFile.cs) — the document model (namespace `PhotoshopFile`), load and save
- [`PsdTextLayer`](PsdTextLayer.cs) — an extracted text layer

## Using it

```csharp
// The composite image as RGBA
var image = PsdImage.Load("design.psd");

// The composite image, the visible text layers and the "key=value" layers
var composite = PsdImage.LoadAndExtractTextLayers(out var textLayers, out var props, "design.psd");
foreach (var t in textLayers)
    Console.WriteLine(t);   // WxH @ X, Y "text"
```

## Limitations and considerations

- The code in `PsdFile/` (namespaces `PhotoshopFile`, `PhotoshopFile.Compression`) comes from the "Photoshop PSD FileType Plugin for Paint.NET" by Frank Blumenberg and Tao Yue (MIT License, portions BSD 3-clause by Jonas Beckeman); `PsdImage.cs` and `PsdTextLayer.cs` are SysWeaver code
- `PsdImage` only decodes RGB documents with 8 or 16 bits per channel (else `NotSupportedException`); the `PhotoshopFile` classes read all modes and depths
- The composite image is always saved raw or RLE compressed (like Photoshop), never ZIP
- Saving writes a `VersionInfo` resource naming "Paint.NET PSD Plugin" if none exists

## Folder layout

| Folder | Content |
|---|---|
| [`PsdFile/`](PsdFile/README.md) | Vendored Paint.NET PSD plugin code: the `PhotoshopFile` document model, codecs, image resources and layers |

## Relationships

- **Project:** [`SysWeaver.Media.Psd.csproj`](SysWeaver.Media.Psd.csproj)
- **Builds on:** [SysWeaver.Common](../SysWeaver.Common/README.md)
