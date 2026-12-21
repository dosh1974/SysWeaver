# srcWeb

[⬆ SysWeaver.Minifier.Svg](../README.md)

> Source of the embedded web assets of SysWeaver.Minifier.Svg: the SvgPack decoder.

| | |
|---|---|
| **Project** | [SysWeaver.Minifier.Svg](../README.md) |
| **Kind** | Embedded web assets |

## Purpose

Everything in here is served by the HTTP server under the same relative path when `SysWeaver.Minifier.SvgPackService` is added to the services, so `srcWeb/svg/svgpack.js` becomes `svg/svgpack.js`.

## How it is built

The `EmbedLocal` target of [`SysWeaver.Minifier.Svg.csproj`](../SysWeaver.Minifier.Svg.csproj) runs before each build (tools in [`_tools`](../../_tools/README.md)): `Compress.exe -Methods br` minifies the `svg/*` files and writes Brotli compressed copies to `web/svg`, and all `web/**/*.br` files are embedded as resources.

## Contents

| Item | Description |
|---|---|
| [`svg/svgpack.js`](svg/svgpack.js) | `SvgPack.load(url)` / `SvgPack.decode(bytes)`: decodes an SvgPack bundle (`.svgBin`) into the svg files, as text, `image/svg+xml` blobs, object urls or loaded images (see [SvgPack](../README.md#svgpack)) |
