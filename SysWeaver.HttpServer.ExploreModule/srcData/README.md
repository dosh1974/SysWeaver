# srcData

[⬆ SysWeaver.HttpServer.ExploreModule](../README.md)

> The HTML template of the generated "explore" end point listing pages.

| | |
|---|---|
| **Project** | [SysWeaver.HttpServer.ExploreModule](../README.md) |
| **Kind** | Embedded data |

## Purpose

Unlike [`srcWeb/`](../srcWeb/README.md), this folder is not served as is. The build step `Compress.exe -Methods br .\srcData\*+ .\data` compresses it into `data/`, which is embedded as resources. [`ExploreHttpServerModule`](../ExploreHttpServerModule.cs) reads `index.html` (and `PreviewTheme.css`) from the resources at start up and uses it as a `TextTemplate` with `$(...)` variables to render the end point list whenever `explore` is appended to a folder URL.

## Contents

| Item | Description |
|---|---|
| [`PreviewTheme.css`](PreviewTheme.css) | Text template (`$(...)`) of the style sheet `Api/debug/explore/PreviewTheme.css?<seed>` (`ExploreHttpServerModule.PreviewTheme`, Debug): the `[data-theme="application"]` block of `common/theme.css` with the colours of that seed (`$(Background)`, `$(Main)`, `$(Acc1)`, `$(Acc2)` from `HashColors`, `$(Seed)`); used by the theme preview of the logo designer |
| [`index.html`](index.html) | Page template; the module fills in `$(TITLE)` (the explored path), `$(BASE)` (the relative path to the site root: the page links `sw/core.js`, `sw/ui.js`, `common/fileBrowser.js`, `common/theme.css`, `sw/ui.css`, `common/fileBrowser.css` with it), `$(FOLDERICON)`, `$(JSFILE)`, `$(CSSFILE)` (`explore/explore.js` / `.css`) and `$(DATA)` (the end point list as JSON, script safe, in a `<script type="text/plain" id="swExploreData">` block that `exploreMain()` in explore.js reads and passes to `Build()`; the body is `data-sw-main="exploreMain()"`, no inline script) |

## Relationships

- **Part of:** [SysWeaver.HttpServer.ExploreModule](../README.md)
- **Used by:** [`ExploreHttpServerModule.cs`](../ExploreHttpServerModule.cs)
- **Uses:** [`srcWeb/explore/`](../srcWeb/explore/README.md) (`explore.js`, `explore.css`), `sw/core.js`, `sw/ui.js`, `common/fileBrowser.js` / `.css` and `common/theme.css` from [SysWeaver.HttpServer](../../SysWeaver.HttpServer/srcWeb/common/README.md)
