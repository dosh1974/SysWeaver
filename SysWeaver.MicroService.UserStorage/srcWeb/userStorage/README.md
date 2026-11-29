# userStorage

[⬆ SysWeaver.MicroService.UserStorage](../../README.md)

> The file browser of the signed in user and the page of a link that groups several stored files.

| | |
|---|---|
| **Project** | [SysWeaver.MicroService.UserStorage](../../README.md) |
| **Kind** | Embedded web pages (`Compress.exe -Methods br .\srcWeb\*+ .\web`) |

## Contents

| Item | Description |
|---|---|
| [`index.html`](index.html) | The file browser (`userStorageMain`, user menu *My files*): usage, limits, Files / Links, search, filters, sort, list / details / large icons, preview panel, item menus, multi select (zip, link, delete): `Sw.FileBrowser`. See the project README "File browser" for the apis and the rules |
| [`link.html`](link.html) | The page shown by a link without an url (`userStorageLinkMain`, `?l=<link url>`): the files of the link that the viewer may read (`Api/UserStorage/GetLinkFiles`), each opens in its viewer |
| [`userStorage.js`](userStorage.js) | The code of both pages (no inline script: `data-sw-main`) |
| [`userStorage.css`](userStorage.css) | Their styles (Design v2 tokens) |
| [`embed.js`](embed.js) | The code of the stored link pages (the templates `srcData/embed.html`, `img.html`): `usEmbedMain`, `usImgMain` |

The browser card is the shared `Sw.FileBrowser` (`../common/fileBrowser.js` / `.css`, the same browser as the explore listing): search, Filter (files: who can open it, file type, in a link / not in a link / maintained by the site; links: what it shows, who can open it, files missing), Sort in every view, the column menu, the preview (beside the list with a bar to set the widths; a dialog from the item menu on narrow screens; an Edit button for files with an editor; several selected: their total size, Download as .zip and Create link), a tool tip per row / tile, dates as the settings menu's date format says. Remembered per browser (localStorage): `SysWeaver.UserStorage.View`, `.Mode`, `.Preview`, `.Sort`, `.Cols`, `.Split`; the search and the filters per tab (sessionStorage `SysWeaver.UserStorage.Find`). `index.html?select=<url>` selects an item.
