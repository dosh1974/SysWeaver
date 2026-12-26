# SysWeaver.WebBrowser

[⬆ SysWeaver overview](../README.md)

> Contracts for headless browser services, so browser automation features do not depend on a particular engine.

| | |
|---|---|
| **Layer** | Media |
| **Kind** | Library (contracts) |

## Purpose

Rendering web pages to images (thumbnails, screenshots) needs a browser engine. This project defines the minimal contract consumers program against, so the engine can be swapped by changing the manifest.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Consumers["Thumbnail.Web"] --> IBS["IBrowserService"]
  IBS --> Cef["WebBrowser.Cef<br/>Chromium"]
  IBS --> WV["WebBrowser.WebView2<br/>Edge"]
  IBS --> PW["WebBrowser.Playwright<br/>Chromium, Firefox, WebKit"]
```

The engine is chosen by which implementation is listed in the manifest. The implementations are in the [`Internet/`](../Internet/README.md) folder.

## Key features

- Open off-screen browser windows (`IBrowserService.OpenWindow`, the one member an implementation has: it derives from `BrowserService`)
- Every browser service is an `IFormatConverter`, `IValidator` and `IBeautifier` of html (SysWeaver.Common `TextFormats/`), so a browser in the manifest makes them available through the service manager (`GetFormatConverter("html", "png")`, `Validate(text, "html")`, `Beautify(text, "html")`). Each call opens a window of its own, at most `MaxHtmlWindows` at the same time (a parameter of every browser, 2 by default; the others wait); the html is shown as a data url (up to 1.4 MB, else written into an empty page):
  - Render html to png or jpeg: `HtmlRenderOptions` (or `ImageConvertOptions`, or the same as json): the window size in css pixels, `Zoom` (the device scale factor: the image has that many pixels a css pixel), `ScrollX` / `ScrollY`, `FullPage` (the page's whole height, up to `MaxHeight`), `Delay` (ms after the page has loaded and the network is idle, for scripts and animations), `NetworkIdle`, `LoadTimeout`, `BaseUrl` (for relative urls) and the jpeg `Quality`
  - Validate html by loading it as a page: script errors (with their line and column) and unhandled promise rejections are errors; files that can't be loaded, content security policy violations and `console.error` are warnings. The page has no origin or session, so its api calls (`fetch`) fail: each is one warning that says it isn't an error of the page, and the `console.error` and promise rejections it causes are left out
  - Beautify html: the browser parses it without running its scripts, and it's written again with an element a line, indented by two spaces, where that doesn't change what is shown (an element whose content is only elements that aren't inline); text, inline elements, `pre`, `textarea`, `script`, `style`, `svg` and `math` are written as the browser serializes them, and a fragment stays a fragment
- Per window: resize (with scale), load a URL and wait for it, wait for the network to become idle (`WaitNetworkIdle`, a default implementation that just waits is provided), run JavaScript, expose .NET objects to JavaScript, capture PNG or JPEG
- `EvaluateInPage(url, width, height, expression, timeout)`: open a page of a url (limited like the html documents) and evaluate a javascript expression in it that answers a value or a promise of one, ex: a page's own export of an image as a data url (the chart page: `ChartJsService.Render`); works with every browser (the promise is polled)
- Optional real input (`IBrowserWindowInput`: mouse move, click, typing, key presses), so a person can operate a window that runs on a server through a remote view (implemented by the Playwright browser)
- Optional automation (`IBrowserWindowAutomation`, implemented by the Playwright browser): the title and current url, back / forward / reload, every mouse button, double clicks and modifier keys, the wheel, key down / up, inserting text, full page captures, file inputs, a request with the window's cookies (`Fetch`), and the events of a page: a window it opens (`Popup`, the new window is the handler's, else closed), a download (`Download`: the handler saves it with `SaveAs`, else it's cancelled), a dialog (`Dialog`: alert, confirm, prompt, beforeunload, dismissed when not handled) and the page closing (`Closed`). Used by the AI web browser tools ([SysWeaver.AI.Web](../SysWeaver.AI.Web/README.md))

## Key components

- [`IBrowserService`](IBrowserService.cs) — the browser service contract
- [`BrowserService`](BrowserService.cs) — the base of every implementation: html rendering, validation and beautifying with the windows it opens; [`HtmlRenderOptions`](HtmlRenderOptions.cs) — the options of rendering
- [`IBrowserWindow`](IBrowserWindow.cs) — an open browser window
- [`IBrowserWindowInput`](IBrowserWindowInput.cs) — optional input events for a window
- [`IBrowserWindowAutomation`](IBrowserWindowAutomation.cs) — optional automation of a window: history, the full mouse and keyboard, file inputs, fetching with its cookies, popups, downloads and dialogs
- [`BrowserJsResponse`](BrowserJsResponse.cs) — result of running JavaScript

## Limitations and considerations

- The html runs in the browser of the server: its scripts can reach what the server can reach (other hosts of its network). Render, validate
  or beautify only html from users that may do that (ex: an AI chat of a signed in user), or run the browser where that is harmless.
- Every call opens a window and loads a page (about a second): validating html in an AI chat (the document tools) takes that long for
  each change of an html document.

## Relationships

- **Project:** [`SysWeaver.WebBrowser.csproj`](SysWeaver.WebBrowser.csproj)
- **Builds on:** [SysWeaver.Common](../SysWeaver.Common/README.md) (the format converter, validator and beautifier contracts)
- **Used by:** [SysWeaver.MicroService.Thumbnail.Web](../SysWeaver.MicroService.Thumbnail.Web/README.md), [SysWeaver.AI.Web](../SysWeaver.AI.Web/README.md), [SysWeaver.WebBrowser.Cef](../Internet/SysWeaver.WebBrowser.Cef/README.md), [SysWeaver.WebBrowser.WebView2](../Internet/SysWeaver.WebBrowser.WebView2/README.md), [SysWeaver.WebBrowser.Playwright](../Internet/SysWeaver.WebBrowser.Playwright/README.md)
