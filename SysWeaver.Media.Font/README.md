# SysWeaver.Media.Font

[⬆ SysWeaver overview](../README.md)

> Vector fonts without a renderer: TrueType / OpenType / WOFF2 files loaded and cached, glyph outlines as svg path data, advances, vertical metrics and kerning, plus the embedded brand fonts.

| | |
|---|---|
| **Layer** | Media |
| **Kind** | Library |

## Purpose

Read glyph outlines and metrics from font files, so text can be turned into paths, laid out or rasterised by any renderer, on any machine (no installed fonts or native font libraries needed). Kept apart from [SysWeaver.Media.Svg](../SysWeaver.Media.Svg/README.md) so that users of fonts don't depend on Svg.Skia / SkiaSharp.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Files["ttf / otf / woff2 files"] --> Font["SvgFont"]
  Embedded["embedded brand fonts"] --> Brand["BrandFonts"] --> Font
  Font --> Svg["SysWeaver.Media.Svg<br/>text to paths, Skia fallback typeface"]
  Font --> Gpu["SysWeaver.Media.Gpu<br/>VectorFont, svg text, bitmap fonts"]
```

## Key features

- Fonts from files (`SvgFont.GetOrCreate(filename)`), streams (`GetOrCreateCreateFromStream`) or found by family, style and weight in the font folders (`GetOrCreate(family, style, weight)`, `AddFontPath`); every font is parsed once and cached
- Per glyph outlines as absolute svg path data (`M L Q C Z`, y down) with their bounds and advance at any size (`TryGetGlyph`), `HasGlyph`
- Vertical metrics (`GetAscent`, `GetLineHeight`) and OpenType kerning pairs (`GetKerning`: the GPOS "kern" feature's pair adjustments, glyph pairs and class pairs, and the legacy "kern" table for pairs GPOS doesn't have)
- The embedded brand fonts (`BrandFonts.Saira`, `BrandFonts.BarlowMedium`, `BrandFonts.BarlowRegular`, SIL Open Font License 1.1) and their file data (`BrandFonts.OpenFile`)

## Key components

- [`SvgFont`](SvgFont.cs) — loading, caching and finding fonts; glyphs, metrics and kerning in [SvgFont.Glyphs.cs](SvgFont.Glyphs.cs) (`SvgFontGlyph`); the kerning tables are read by [OpenTypeKerning.cs](OpenTypeKerning.cs)
- [`BrandFonts`](BrandFonts.cs) — the embedded brand fonts

## Using it

```csharp
var font = BrandFonts.BarlowRegular;            // or SvgFont.GetOrCreate("MyFont.ttf")
if (font.TryGetGlyph(out var g, 'A', 32))        // 32 pixel em size, at the origin
    Console.WriteLine($"{g.Path} advance {g.Advance}");
var kerning = font.GetKerning("AVWT", 32);       // (first, second) -> adjustment
```

## Limitations and considerations

- Glyphs are looked up by utf-16 unit: characters outside the basic plane have no glyph
- No shaping (ligatures, contextual forms), no hinting; kerning is horizontal pair kerning only (no contextual or mark positioning), the GPOS lookups of every script and language are used together
- WOFF (1) files are not read directly (convert them to sfnt first, as `SysWeaver.Media.Gpu` does)
- `AddFontPath` and the font cache are global (static) state

## Folder layout

| Folder | Content |
|---|---|
| [`srcData/`](srcData/README.md) | The embedded TrueType fonts and their licences |

## Relationships

- **Project:** [`SysWeaver.Media.Font.csproj`](SysWeaver.Media.Font.csproj)
- **Builds on:** [SysWeaver.Compression](../SysWeaver.Compression/README.md) (compressed embedded resources)
- **Used by:** [SysWeaver.Media.Svg](../SysWeaver.Media.Svg/README.md), SysWeaver.Media.Gpu (in the SysWeaver.GpuBitmap repository)
- **Third-party:** WaterTrans.GlyphLoader (font file parsing)
