# SysWeaver.Minifier.Svg

[⬆ SysWeaver overview](../README.md)

> SVG minifier/optimiser, used at build time (through the SvgOpt tool) for the framework's icons and at runtime by the SVG transformer. SvgPack: many SVG files in one compact binary bundle (`.svgBin`), with a JavaScript decoder.

| | |
|---|---|
| **Layer** | Media |
| **Kind** | Library |

## Purpose

Reduce SVG size and normalise icons (e.g. remove fill and size attributes so icons can be styled with CSS, limit decimals) without changing how they render.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Src["srcWeb/**/*.svg"] --> Tool["SvgOpt tool<br/>build step"]
  Tool --> Min["SvgMinifier"]
  Min --> Emb["optimised embedded SVGs"]
  Runtime["SvgTransformer<br/>HttpTransformer.Svg"] --> Min
```

The pre-built `SvgOpt.exe` in `_tools/svg_opt` (source in [SysWeaver.Tools](https://github.com/dosh1974/SysWeaver.Tools)) runs as a build step in projects with embedded icons.

## Key features

- One switch per optimisation: comments, white space, titles, metadata, non-SVG namespaces, hidden elements, empty groups, unused ids, id renaming, colour and path shortening, transforms, leading/trailing zeros, decimal limits, fill/size/background removal
- Repeats the steps until nothing changes, so minifying the output again gives the same output
- Numbers are tokenized like the SVG grammar and written with the invariant culture
- Optional render-based validation and attribute removal (System.Drawing) that keeps output visually identical
- clip-rule and fill-rule removals are proven without rendering where possible (no clip paths; same fill coverage with both fill rules, compared per recorded fill), else only the pixels a removal can change are rendered and compared
- `SvgMinifierParams.CacheKey` (minifier version plus output-relevant options) lets callers name cached outputs so a new minifier version rebuilds them

## Key components

- [`SvgMinifier`](SvgMinifier.cs) — `Optimize(svgText, msg, opt)`
- [`SvgMinifierParams`](SvgMinifierParams.cs) — the optimisation switches
- [`SvgMinifierRules`](SvgMinifierRules.cs) — the clip-rule / fill-rule removal (fill recording renderer, coverage proofs, region renders, bitmap pool)
- [`SvgPackBundle`](SvgPack/SvgPackBundle.cs), [`SvgPack`](SvgPack/SvgPack.cs), [`SvgPackParams`](SvgPack/SvgPackParams.cs) — SvgPack bundles (see below); the codec is internal (`SvgPack/`, namespace `SysWeaver.Minifier.SvgPacking`)
- [`SvgPackService`](SvgPack/SvgPackService.cs) — an empty service that makes the static data service serve [`srcWeb/svg/svgpack.js`](srcWeb/svg/svgpack.js)

## SvgPack

Many SVG files in one binary file, for sets of icons, flags or maps that a page loads together. On the 3175 SVG files of SysWeaver (21 MB of minified text, 10.3 MB as one Brotli compressed text) a bundle is 1.88 MB: 0.18 of the compressed text. The files render like the originals within the tolerances (none of them has more than 1 % of its pixels off by more than 32 of 255 at 1024 pixels); the text is not the same.

How:

- **Structure:** every file is minified (`SvgMinifier`), parsed and stored as separate streams: the element structure, tag and attribute names (as ids), class / id / href values, colours (move to front), other text, numbers of attributes (exact, positions, sizes and transforms in their own streams) and path data. Files identical to an earlier one are references.
- **Paths:** coordinates are rounded to a binary grid of the file's size divided by 2^`Precision` (coordinates with fewer decimals are kept exactly) and stored as deltas; control points on a 2^`ControlPointShift` coarser grid, the first control point after a cubic curve relative to the reflection of the previous one. Runs of lines are simplified within `SimplifyTolerance` (the same way wherever a border is shared, so no gaps open), curves within `FlattenTolerance` of a line become lines, and runs of points that repeat earlier points (shared borders of maps) are copies.
- **Layout:** the value streams are byte planes, and the whole blob is Brotli compressed (quality 11, 2^24 window).

```csharp
var bundle = new SvgPackBundle();                       // or new SvgPackBundle(new SvgPackParams { Precision = 12 })
bundle.AddFile(@"icons\home.svg", "icons/home.svg");
bundle.Add("logo.svg", logoText);
File.WriteAllBytes("icons.svgBin", bundle.GetPacked()); // Brotli compressed, GetBinary() for the uncompressed data
foreach (var (name, svg) in SvgPack.Unpack(File.ReadAllBytes("icons.svgBin")))
    Console.WriteLine(name + ": " + svg.Length);
```

The [SvgPack tool](https://github.com/dosh1974/SysWeaver.Gleipnir/blob/main/Tools/SvgPack/README.md) (in SysWeaver.Gleipnir) packs and unpacks bundles from the command line.

**In the browser:** add `SysWeaver.Minifier.SvgPackService` to the services (`{ "Type": "SysWeaver.Minifier.SvgPackService, SysWeaver.Minifier.Svg" }`) to serve `svg/svgpack.js`. Serve the bundle with `Content-Encoding: br` (with the SysWeaver http server: name the file `icons.svgBin.br` and fetch `icons.svgBin`), the browser decompresses it:

```js
const archive = await SvgPack.load("icons.svgBin");
img.src = archive.url("icons/home.svg");                 // object url of an image/svg+xml blob
ctx.drawImage(await archive.image("icons/home.svg"), 0, 0);
div.innerHTML = archive.text("icons/home.svg");          // the svg text for inlining
archive.revoke();                                        // releases the object urls
```

The decoder uses plain numbers (the format keeps coordinates far below 2^53; exact attribute numbers that don't fit are read as BigInt and only formatted) and writes the same text as `SvgPack.Unpack`. It decodes the whole SysWeaver set (1.83 MB download, 4.1 MB binary, 21 MB of SVG text) in 383 ms in Chrome and 330 ms in Node: 11 MB/s of binary, 5 MB/s of download, about 100 µs per file.

## Limitations and considerations

- Aggressive options can remove information some SVGs depend on; options are chosen per use
- Compact path syntax (e.g. arc flags without separators, "a5 5 0 0110 10") is valid SVG but not read by every parser
- The render-based steps (clip-rule/fill-rule removal, `TryRemoveAttributes`, `BitmapValidation`) use System.Drawing and are silently skipped where it is unavailable (non-Windows)
- The DOCTYPE is always removed; `RemoveDocType` controls the xml declaration
- SvgPack is lossy by default: coordinates move by up to half a grid step, simplified points and flattened curves by up to the tolerances (use `Lossless` to keep every coordinate). Files that use markers keep every point and curve (markers are drawn at the vertices).
- SvgPack restores the text in its own form: numbers and path data in their shortest form, attribute values quoted with `"`; entities, comments and CDATA are kept as written
- `SvgPack.Unpack` reads the bundles that `SvgPackBundle` writes (other encoding options of the format throw `NotSupportedException`); elements may be nested 4096 deep

## Relationships

- **Project:** [`SysWeaver.Minifier.Svg.csproj`](SysWeaver.Minifier.Svg.csproj)
- **Builds on:** [SysWeaver.Common](../SysWeaver.Common/README.md), [SysWeaver.Compression](../SysWeaver.Compression/README.md) (Brotli of SvgPack), [SysWeaver.MicroServices](../SysWeaver.MicroServices/README.md) (`SvgPackService`)
- **Used by:** [SysWeaver.HttpTransformer.Svg](../SysWeaver.HttpTransformer.Svg/README.md), [SvgOpt](https://github.com/dosh1974/SysWeaver.Tools/blob/main/SvgOpt/README.md), [SvgPack](https://github.com/dosh1974/SysWeaver.Gleipnir/blob/main/Tools/SvgPack/README.md)
- **Web files:** [`srcWeb/svg/svgpack.js`](srcWeb/svg/svgpack.js), Brotli compressed into `web/` and embedded by the `EmbedLocal` build step
- **Third-party:** Svg (SVG.NET, rendering for validation)
