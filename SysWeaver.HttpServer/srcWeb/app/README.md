# app

[⬆ srcWeb](../README.md)

> The pages served under `app/`: the home and welcome start pages, the web app manifest, a tag gallery control and the GENERATED compatibility bundles `application.js` / `application.css` of the application shell (sources in [`../shell`](../shell/README.md)).

| | |
|---|---|
| **Project** | [SysWeaver.HttpServer](../../README.md) |
| **Kind** | Embedded web assets |

## Purpose

The application shell (header, main menu, content frame) is built by `index.html` with `sw/shell.js` (sources and documentation in [`../shell`](../shell/README.md)); `application.js` / `application.css` here are its compatibility bundles for pages on the `common/common.js` bundle. Applications customise it with `app/app.js` and `app/app.css`; when no module provides these, the server serves empty files. `app/app.css` is the brand stylesheet of the whole app: the shell links it and `Sw.Theme` applies it to every other page too; themes registered in `app/app.js` reach every page (see [`_docs/WebBranding.md`](../../../_docs/WebBranding.md)). The Home and Welcome pages are registered as menu entries on [`HttpServerBase`](../../HttpServerBase.cs) (`app/Home.html` for logged in users, `app/Welcome.html` for everyone).

## Contents

| Item | Description |
|---|---|
| [`application.js`](application.js), [`application.css`](application.css) | GENERATED compatibility bundles (do not edit): `sw/shell.js` / `sw/shell.css` + [`../shell/compat_application.js`](../shell/compat_application.js) / [`../shell/compat_application.css`](../shell/compat_application.css): the `application.js` globals (`WebMenu`, `MainMenu`, `PopUp`, `PopUpMenu`, `PopUpSelection`, `PopUpEdit`, `Confirm`, `SearchablePoupSelection`, `App`, `appMain` ...) on top of Sw |
| [`Home.html`](Home.html), [`home.js`](home.js), [`homecards.js`](homecards.js), [`home.css`](home.css) | Home page (template), a card dashboard the user arranges (`main.Home.sw-page-dash`): a page header with the user image (`auth/UserImages/Current/small` as the server serves it; inside the shell only shown when it is an upload target), the application name, a greeting and the description, a status badge (connected, server time, problems in 24 h) and a *Manage* button; then one grid of cards (`section.sw-grid.HomeDash`): the built-in cards (KPI tiles: managed services, uptime and version (Ops, Admin, Dev and Debug only), problems in 24 h; the server facts strip; inside the shell the *Shortcuts*, *Recent pages* and *Most used* cards; the *Problems* card) and the cards of the home card plugins of the running services ([Home card plugins](#home-card-plugins)). The user hides cards (card menu, a toast offers Undo), reorders them (drag and drop; touch: long press, then move) and manages them in a dialog (search, sort, a check box per card, drag handles); the layout is stored per application and user on the server. A getting started hint below; with the custom user image service the user image is an upload target (`Sw.Upload.Target`, common/fileUploader.js loaded on demand) |
| [`homeadd.js`](homeadd.js), [`homeadd.css`](homeadd.css) | `Sw.HomeAdd`, the "Add to home page" dialog of custom cards, loaded on demand by the pages that offer it (the table tool bar, the chart menu); see [Custom cards](#custom-cards) |
| [`Welcome.html`](Welcome.html), [`welcome.js`](welcome.js), [`welcome.css`](welcome.css) | Welcome page: the app logo (`../logo.svg`, 4:3, via `--sw-brand-logo`) and application name (from the shell title, stand-alone from the templated manifest); when signing in is available a lead text and a large primary "Sign in" button (and the logo) open `auth/Login.html` through `Sw.Page.Navigate`; when the browser supports passkeys and the passkey service runs (`Api/HaveService`), a "Sign in with passkey" button follows (`welcomePasskey`: loads `auth/Auth.js` and `auth/Passkey.js`, signs in with any passkey of this site, then `Sw.Auth.StartPage`; a failure is a line under the buttons) |
| [`404.html`](404.html), [`404.css`](404.css), [`404.js`](404.js) | The 404 page (template): a request for a missing page (`*.html`, `*.htm` or a folder `*/`) gets it with the status 404 instead of the plain 404 text. The app logo, the url that wasn't found, a message and a large primary "Home" button (a link to the site root), hidden inside a frame of the same site (the application shell: `404.js`, a synchronous head script, sets `html.NotFoundInFrame` before the body is drawn; the person goes on with the shell's menu); the texts are translated on the server to the session language. It follows the theme of the user (the theme engine only: `sw/session.js` with `data-sw-no-session`, no messaging, and `sw/theme.js`, synchronous in the head, so the theme is applied before the first paint). Served at the missing url, so it has `<base href="${@NotFound.Root}">` and only root relative urls. Variables: `NotFound.Url`, `NotFound.Root`, `NotFound.Lang`, `NotFound.Title`, `NotFound.Message`, `NotFound.Home` plus the server variables (ex: `EnvInfo.AppDisplayName`). An application replaces it like Home / Welcome: serve its own `app/404.html` (it is read through the modules, `HttpServerBase.NotFoundPageUrl`) |
| [`manifest.json`](manifest.json) | Web app manifest (template), name from server variables, relative start URL and scope (`../`); the app icons generated by the server (`icon.svg`, `icon-180.png`, `icon-192.png`, `icon-512.png`; no maskable icon), `logo.svg` as screenshot, and the application colours (`theme_color` `${$Color.Color}`, `background_color` `${$Color.Background}`) |
| [`tags.js`](tags.js), [`tags.css`](tags.css) | Tag gallery control (`Sw.TagsGallery`; globals `CreateTagsGallery`, `TagGalleryParams`, `Tag`, `FilterTags`, `SetTagClassName`); optional library, no first-party consumer |

## Relationships

- **Part of:** [SysWeaver.HttpServer](../../README.md)
- **Uses:** [`common/`](../common/README.md), [`shell/`](../shell/README.md) (the bundles), the icons of [SysWeaver.HttpServer.IconModule](../../../SysWeaver.HttpServer.IconModule/srcWeb/icons/README.md)
- **Used by:** pages in other projects that load `../app/application.js` / `../app/application.css`

## Behavior (web analysis)

### Loading and initialization

- **Shell boot:** the root page `index.html` loads `sw/core.js`, `sw/ui.js`, `sw/shell.js` and `app/app.js` (defer) and starts the shell with `<body data-sw-main="appMain()">`; the shell is described in [`../shell/README.md`](../shell/README.md). `app/app.js` and `app/app.css` are always requested and served empty unless an application supplies them; an `app.js` usually defines `async function AppMain()`, awaited before the first page opens.
- **Compatibility bundles:** [`application.js`](application.js) and [`application.css`](application.css) are GENERATED by `SwWeb bundle` (see [`../sw/bundles.json`](../sw/bundles.json)): the shell sources plus [`../shell/compat_application.js`](../shell/compat_application.js) / [`../shell/compat_application.css`](../shell/compat_application.css), which define the `application.js` globals (`PopUp`, `Confirm`, `PopUpMenu`, `PopUpSelection`, `SearchablePoupSelection`, `PopUpEdit`, `PopUpWorking`, `WebMenu`, `WebMenuItem`, `MainMenu`, `MainMenuStyle`, `App`, `AppParams`, `appMain` ...). Pages on the `common/common.js` bundle load them after `../common/common.js`; never edit them.
- **Dynamic includes:** `home.js` loads `../common/fileUploader.js` with `Sw.Net.IncludeJs` only when `CustomUserImageService` exists (fileUploader.js loads `md5.js` itself). `home.js` loads the scripts of the home card plugins from `../Api/HomeCard.js?"<Name>"` (`Sw.Net.IncludeJs`; a WebApi, so the script-src 'self' policy holds).

### Files

All three pages are Sw pages (`../sw/core.js`, `../sw/ui.js`, `../common/theme.css`, `../sw/ui.css`, `class="sw-root"` on the body), started by `<body data-sw-main="...Main()">` (sw/core.js calls it on the load event, no inline script), and use the page protocol: `Sw.Page.Loading()` while starting; its remover posts `LoaderRemoved` so the shell reveals the content frame.

#### `Home.html` / `home.js` / `homecards.js` / `home.css`
- `Home.html` is a server template; its template variables are `${#EnvInfo.AppDisplayName}` (`h1.AppName`, `translate="no"`, the same variable as the `index.html` title), `${#EnvInfo.AppDescription}` (`translate="no"`) and `${#Session.NickName}` in `span.HomeGreeting` (with a `data-translation_context` that names it as `${@Session.NickName}`), plus the attributes `data-appstart`, `data-appversion`, `data-appbuild` and `data-nick` (`${@EnvInfo.AppStart}`, `${@EnvInfo.AppVersion}`, `${@EnvInfo.AppBuildTime}`, `${@Session.NickName}`) on `main`. Order: `header.sw-ph.HomeHead` (`<img class="UserImage" src="../auth/UserImages/Current/small">`, `div.sw-ph-text` with the name and `p.sw-ph-desc` (the welcome text and the description), the hidden `div.sw-ph-status`, `div.sw-ph-actions` for the *Manage* button), `section.sw-grid.HomeDash` and `p.HomeHint`, in `<main class="Home sw-page-dash">`; Home shows no logo. It loads `homecards.js` before `home.js`. Home.html and Welcome.html link `app.css` (the brand stylesheet) last and render blocking, so no frame shows the default brand.
- `homeMain()` titles the user image "Your user picture" (it is the user's avatar; shown exactly as the server serves it: the uploaded picture or the server generated one), `homeGreeting` replaces the welcome text with a time of day greeting ("Good morning, <name>.", "Welcome." when nobody is signed in), and `homeStatus` fills the header status badge (`span.sw-badge.HomeStatus` with a `.HomeDot`: "Connected to the service, server time hh:mm", "Connected, N problems in 24 h" or "Not connected to the service", refreshed every 10 s; inside the shell only shown when it has news). Then it starts the dashboard (`HomeDashboard`, homecards.js) with the built-in cards (`homeBuiltInCards`), adds the *Manage* button (`homeManageButton`), loads the user's layout from the server (`LoadServer`) and the plugin cards (`homeLoadPlugins`) in the background, and fills `p.HomeHint` (`homeHint`: phones: where the menu is; keyboard devices (`Sw.Shell.HasKeyboard`): plus the Alt+M hot key; touch devices: no key hints).
- **Built-in cards** (`homeBuiltInCards`, in their default order; ids `Home.<Name>`): `Home.Services` (*Managed services* KPI tile: running of total, a badge for stopped ones, opens the services page), `Home.Uptime` (`homeUptime`: from `main.Home[data-appstart]` and the synced server time, "4 h 59 min", "2 d 3 h"), `Home.Version` (`homeVersion`: `data-appversion` without a `+<revision>` suffix, the build date from `data-appbuild` below, the full version and build time in the tool tip; left out when unknown), `Home.ProblemCount` (*Problems, last 24 h* tile, opens the Problems page), `Home.Server` (the facts strip `dl.sw-card.sw-facts.HomeFacts`: server name, CPUs, memory (2 decimals, "63.35 GB"), processes and drives, each opening the Server page, a metrics chart or the process / drive tables), `Home.Shortcuts` (inside the shell: the top level menu pages as `ul.sw-tiles` of `button.sw-tile.QuickLink`), `Home.Recent` (*Recent pages*: the last visited pages with how long ago, a *Clear* button, an empty state before the first visit), `Home.MostUsed` (*Most used*: pages opened at least twice with the visit count) and `Home.Problems` (the latest problems that fit the card, *Open Problems*). Sizes (widths x heights, the default after it): the KPI tiles 1 - 2 x 2 (1x2), *Server* 1 - 8 x 2 - 8 (4x2), *Shortcuts* 2 - 16 x 4 - 16 (4x4), *Recent pages* and *Most used* 2 - 4 x 4 - 16 (2x4: lists are never one column wide), *Problems* 2 - 16 x 4 - 16 (4x4). Uptime and version are available to the Ops, Admin, Dev and Debug tokens (`homeMaySeeFacts`); the server cards when the shell's menu has the server manager pages and the user may call `ServerManager/GetServerInfo` (`Sw.Access.CanCall`, no token names in the page; one request shared by the cards, `homeServerData`); the problem cards and the header status share one request (`homeProblemsData`): the exception trackers (`Api/debug/ProblemsTable`: every tracked failure is counted there, not every one is logged), on servers without it the warnings and errors of `Api/debug/LogTable`. The quick links come from the shell window's `SysWeaverApp.GetQuickLinks()` and `localStorage["SysWeaver.RecentPages"]` (kept by the shell); a row (`button.sw-rows-link`) opens the page like its menu item.
- **The dashboard** (`HomeDashboard`, homecards.js): a grid of cells in `section.HomeDash`: the largest power of two of columns at least `--home-col` (10rem) wide that fit its width (`MeasureCols` sets `--home-cols`: 2 on a phone, 4 on a laptop beside the shell menu, 8 on a wide screen), rows of `--home-row` (3.5rem), a 16 px gap (12 px on phones). Card sizes are in cells, `"<columns>x<rows>"`, each a power of two (1, 2, 4, 8 or 16: 1x2 a KPI tile, 2x4 a list), so cards tile the grid. A card supports a range (`HomeCardDef.Size`: `{ W, H, MinW, MaxW, MinH, MaxH }`, every power of two from the minimum to the maximum, `W` x `H` the default; checked by `homeSizeRange`); its place `div.HomeSlot[data-card=<id>][data-size=<size>]` spans `--home-w` x `--home-h` cells and the card element fills it; content that doesn't fit scrolls (both ways; lists show the rows that fit: `ctx.FitList`). A size wider than the grid has columns becomes the widest size of the card that fits (the height nearest to the chosen one), else as wide as the grid. The cards flow in the user's order and later cards fill the gaps (`grid-auto-flow: row dense`). A card the user may not have (its `Available`) is left out, also in the dialog; a card with nothing to show now (`Create` returns null) gives its place up. The cards that had content on the last visit get their place and size from the first paint with a skeleton (`localStorage["SysWeaver.Home.Shown.<nick>"]`, also for plugin cards not loaded yet; UX guide LAY-1) and are filled in place.
- **Arranging:** the card menu (right click, the Menu key / Shift+F10 in a card, a click on the free area of a card: not a control, not selectable text; on touch a long press released without moving) has *Hide card* (a toast offers *Undo*), *Size* (a submenu with the widths, "2 columns", under the heading *Width* and the heights, "4 rows", under *Height*, the current ones checked, widths wider than the grid hinted *Wider screens*), *Move to the start*, *Move earlier*, *Move later*, *Move to the end* and *Manage cards…*. A card with more than one size has a corner handle (`button.HomeResize`, mouse only: shown while the pointer is over the card or the handle has the keyboard focus): drag it and the card snaps to the nearest of its sizes that fits (Escape puts the size back), click it for the size menu. Drag and drop (`homeSortable`): mouse / pen press on a card and move 6 px (not from form fields, sliders, selectable text or `[data-home-nodrag]`); touch: a long press (450 ms) lifts the card (accent outline, a short vibration), then it follows the finger and the page does not scroll; a swipe before the long press scrolls. The other cards glide aside, the page scrolls near the window edges, Escape puts the card back, the click after a drag is ignored. When every card is hidden an empty state offers *Manage cards*.
- **Manage dialog** (`HomeDashboard.Manage`, title *Manage cards*, wide): a search box (title, description and source), a sort choice (*Order*: the dashboard order, *Name*, *Source*) and one row per card the user may have: a drag handle (`button.HomeManageGrip`: drag it, or Up / Down on the focused handle; only in the *Order* sort without a search, else disabled with the reason as tool tip), a check box with the icon, title, description and source (*Home page*, or the services of the plugin; "nothing to show now" for a shown card without content) as its label, a *Width* and a *Height* choice of a card with more than one width / height (`Sw.Segmented` of the steps 1, 2, 4, 8, 16 in every row, so they line up; the steps outside the card's range disabled with the reason as tool tip), and a status line ("5 of 9 cards shown"). *Reset* (the default order, visibility and sizes; the dialog stays open), *Cancel*, *Save* (applies the order, the shown cards and the sizes; cards not in the dialog keep their places). Leaving the page with unsaved changes in the dialog asks first (`Sw.Page.SetDirty`).
- **Layout storage:** `{ Order, Hidden, Sizes }` (card ids; the sizes the user chose that are not the default of the card, `"<id>=<size>"` on the server) per application and user on the server (`Api/GetHomeLayout` / `Api/SetHomeLayout`, ServiceManager, `KeyValueStore.UserApp`), cached in `localStorage["SysWeaver.Home.Layout.<nick>"]` for the first paint (the dashboard follows the server's layout when it differs); without the server apis it is kept in localStorage only. The order keeps the ids of cards that are not here now (a stopped service), so they come back to their place. The default order is the `Order` of the cards (built-in 100 - 900, plugins 1000 unless their json says otherwise); a card the layout doesn't list goes after the card before it in the default order, shown unless its definition says `Show: false`.
- The passkey card (`homePassKey`, `.HomePassKey`: accent border and tint, above the cards): *Sign in easier and more secure* with *Add passkey* (runs the browser prompt from the card; the challenge `P.Attach()` is fetched before the click) and *Not now* (hidden for 30 days, localStorage `SysWeaver.Home.PassKeyLater`). Shown when the passkey service runs (`Api/HaveService`; then `auth/Auth.js`, `auth/Passkey.js` and `auth/Passkey.css` are loaded), the browser can use passkeys, `Api/auth/passkey/SuggestPassKey` is true (the user's authorizer stores passkeys for it and it has none on this device: made in this browser, or the one the session signed in with) and the browser holds no passkey of the user it knows of (`IsUserOnDevice`). It is drawn from the first paint when the last visit showed it (localStorage `SysWeaver.Home.PassKey`, LAY-1) and removed when it no longer applies; after a passkey was added it says so and goes away.
- `homeMain()`: shows the loader, asks `Api/HaveService("SysWeaver.MicroService.CustomUserImageService")`; if the service exists it loads `common/fileUploader.js` (`Sw.Net.IncludeJs(null, "fileUploader.js")`, which loads `md5.js` on demand) and makes the user image an upload target with `Sw.Upload.Target(img, {Repo: "UserImage", Accept: "image/*", Title, OnStart, OnResults})`: click, Enter / Space (keyboard focusable, role button) or drop an image. `OnStart` shows an info toast; `homeUploaded` reports the first file: `AlreadyUploaded` -> info + InterOp `UserImageChanged`; `None` -> info, the image switches from `.../small` to `.../large` (or reloads with a cache flush) + `UserImageChanged`; other codes -> a fail toast with `Sw.Upload.StatusText`.
- `home.css`: only the Home specifics on top of the page parts of ui/page.css (`.sw-page-dash`, `.sw-ph`, `.sw-grid`, `.sw-card`, `.sw-kpi`, `.sw-facts`, `.sw-tiles`, `.sw-rows`): the header (`.HomeHead`, an empty `.AppDescription` hidden), `img.UserImage` (3.5rem round; inside the shell hidden unless `.CanUpload`), `.CanUpload` with hover / focus ring and the upload states `Dragging`, `Selecting`, `Uploading` (set by `Sw.Upload.Target`), `.HomeStatus` / `.HomeDot`, the dashboard (`.HomeDash` cell grid, `.HomeSlot`, the corner handle `.HomeResize`, the drag and resize states `.HomeSortLift`, `.HomeSortDrag`, `.HomeSorting`, `html.HomeSortingDoc`, `.HomeResizing`, `html.HomeResizingDoc`, `.HomeDashEmpty`, the sparkline `.HomeTrend`), the Manage dialog (`.HomeManage*`), `.HomeFacts`, the skeletons (`.HomeSkel`, `.HomeSkelValue`, `.HomeSkelBadge`, `.HomeSkelRows`, `.HomeLoading`), `.QuickLinks` / `.QuickIcon` / `.QuickNoIcon`, `.HomeHint` (hidden when empty); phones and windows <= 500 px high: a smaller user picture.

#### Custom cards
A user adds a table or a chart to the home page from its page; the cards are stored on the server by [ServiceManager](../../../SysWeaver.MicroServices.ServiceManager/README.md) (`Api/GetHomeCustomCards`, `AddHomeCustomCard`, `DeleteHomeCustomCard`, `GetHomeCustomCardRights`) and follow the auth of their data.
- **Adding** (`homeadd.js`, `Sw.HomeAdd`): `Sw.HomeAdd.Show({ Kind, Title, Data[], Open, Config, Size, Icon })` opens the "Add to home page" dialog (styles `homeadd.css`): a *Name* field (required, prefilled with `Title`, at most `MaxTitle` characters from the server), *Size on the home page* (the *Widths* and the *Heights* the card may take, each a `Sw.SegmentedRange` of the steps 1, 2, 4, 8, 16, with its *Default* under it, a `Sw.Segmented` of the same steps whose steps outside the range are disabled and that moves into the range when the range changes; prefilled from `Size`, the page's estimate) and, for Admin and Debug users, a *Show for every user (global)* switch. *Add card* sends `Api/AddHomeCustomCard` (`Config` as json, `Size` as `{ W, H, MinW, MaxW, MinH, MaxH }`) and a toast confirms; `Show` resolves to the added card, null when cancelled. `Kind` is "Table" or "Chart", `Data` the data urls the card reads, `Open` the page the link in the card's head opens; all urls are sent relative to the site root (`Sw.HomeAdd.RootPath(url)`: null for a url of another site, the dialog then refuses). `Sw.HomeAdd.Available()` is true when the user may add cards (the api is callable and `GetHomeCustomCardRights` says `CanAdd`). Pages load it with `Sw.Net.IncludeJs` when the user clicks *Add to home page* (explore `table.js`, chart `chart.js`).
- **Loading** (`HomeDashboard.LoadCustom()`, homecards.js): data is only read from the card's data urls (checked by the server, also for the user's right to read them), never from its configuration. At start, `Api/GetHomeCustomCards` returns the user's own and the global cards the user may read; each becomes a card definition. Ids are `U.<32 hex>` (own) and `G.<32 hex>` (global); the default order is after the built-in and plugin cards (order 2000 and up, the server's order). A card of an unknown kind or with a configuration that is not valid json is left out (console note).
- **Kinds** (`homeCustomKinds`; each has an icon, a description for the Manage dialog, the text of the link in the card's head, the sizes of a card whose maker chose none, the scripts and style sheets it needs, loaded on the first card of the kind, and a `Draw`; a card has the sizes chosen in the dialog):
  - `Table`: *Open table*, sizes 2 - 16 x 2 - 16 (4x4); scripts `explore/table.js`, `explore/table.css`; `Sw.Table.Create` with `Static: true` (the card's first data url, the stored `Param`, `State` and `Cols` as `ColPrefs`): the rows that fit the card, live, with the search, filters, order and columns of the page it was made from.
  - `Chart`: *Open chart*, sizes 2 - 16 x 4 - 16 (4x4); scripts `chart/external/chart.js`, `chart/external/chartjs_plugin_datalabels.js`, `chart/chart.js`, style sheet `chart/chart.css`; `Sw.Chart.AddFromParams` with the card's first data url and the stored `Params` and `View` (the chart's `ViewParams`), no axis titles unless the view asks for them and no title inside the chart (the card shows it).
- **The card**: `Sw.Card` with the name as title (`HomeCustom`, `HomeCustomTable` / `HomeCustomChart`); the link in its head (*Open table* / *Open chart*, a `Sw.Button({ Kind: "link" })` card tool, UX guide LST-8) opens the page the card was made from (`card.Open`, the page's own address with the same view; only a page of this site); the card itself is no link. A global card shows "For every user" next to its title. A card whose content fails to load shows an error state in its body.
- **Deleting**: the card menu has *Delete card…* and every custom card row of the Manage dialog has a delete button (`Sw.Danger.Run` asks first; a global card goes for every user). A global card can only be deleted by Admin and Debug users: for others the item and the button are disabled with the reason as tool tip. The delete is at once (not with *Save*). `HomeDashboard.DeleteCustom(id, { Button })` → `Promise<boolean>`; `HomeDashboard.Forget(id)` drops a deleted card's place, definition and layout entries.

#### Home card plugins
A service adds a card to the home page with two files in its project: `srcData/Plugins/Home/<Name>.js` (the script) and `srcData/Plugins/Home/<Name>.json` (the configuration), compressed into `data/` and embedded by the EmbedLocal target (`Compress.exe -Methods br .\srcData\*+ .\data` and `<EmbeddedResource Include="data\**\*.br" />`). The service manager finds them in the assemblies of every registered service (its type and base types; resource names `<prefix>.data.Plugins.Home.<Name>.js[.br]` and `.json[.br]`, `<Name>` of letters, digits and `_`, the first assembly with a name wins) and lists those of running services that the user may get. A plugin is one card, id `P.<Name>`.
- The json (`ServiceManager.PluginConfig`, every value optional):

  ```json
  {
      "Title": "Web server",
      "Desc": "Requests, traffic, sessions and cache hits of the web server",
      "Icon": "speed",
      "Auth": "Ops,Debug",
      "Show": true,
      "Size": { "W": 2, "H": 4, "MinW": 1, "MaxW": 4, "MinH": 2, "MaxH": 8 },
      "Order": 1000
  }
  ```

  `Title` the name of the card (default: the file name; translated by the server like other api texts), `Desc` one line for the Manage dialog, `Icon` a `Sw.Icon` name, `Auth` the tokens a user needs, comma separated, any one is enough (default: every signed in user; the list and the script are refused to others), `Show` shown by default for a new user (false: hidden until the user shows it), `Size` the sizes the card supports in cells: the widths `MinW` - `MaxW` and heights `MinH` - `MaxH` (every power of two between them; each value 1, 2, 4, 8 or 16) and the default size `W` x `H` (default 2x4, widths 1 - 4, heights 2 - 8; a phone has two columns, a wider card is shown two columns wide there; an invalid range is logged as a warning and the default used), `Order` the default place (lower first; the built-in cards use 100 - 900, default 1000).
- The script is a classic script that defines one global function `swHomeCard_<Name>(ctx)`; the page calls it once with a `HomeCardContext` of the card and it returns `{ Create, Available, Skeleton }` (or only the Create function). Keep every other name inside the function. `Create(ctx)` returns the card element (or an object with `E`) for `ctx.Size`, or null when there is nothing to show (a promise is fine); `Available(ctx)` (optional) may say no for a user the auth lets through (ex: `ctx.CanCall(ctx.Api("debug/StatsValues"))`); `Skeleton()` (optional) the reserved card while it loads. Build the card from the page parts (`Sw.Card`, `Sw.Kpi`, `Sw.Facts`, `Sw.ListCard`, `ctx.Kpi`) and give its links the card link look (`Sw.Button({ Kind: "link" })` as a card tool, UX guide LST-8). The card fills its cells and its content scrolls when it doesn't fit: lay it out for each of its sizes (a list: `ctx.FitList(list)`; a sparkline in the card body takes the height that is left). A card that throws shows an error card the user can hide.
- The context (`HomeCardContext`, one per card; its updates stop when the card is hidden): `Id`, `Name` (the plugin), `Title` (from the json), `Size` (`{ W, H, Key }`: the size the card has now), `Plugin` (`{ Name, Title, Desc, Icon, Show, Size, Order, Tip, Assembly, Services, Script }`), `Root`, `Shell`, `Main`, `Dash`, `Disposed`; `Api(path)` (the url of an api), `CanCall(url)`, `Get(url, data)` (GET, or POST json with data; never navigates, never makes a button busy), `Stats()` (the statistics of every system, `Api/debug/StatsValues`, one shared request at most every 1.5 s; null without access), `Stat(stats, system, name, missing)`, `Every(ms, fn)` (repeats while the card is shown and the page is visible; returns a stop function), `OnDispose(fn)`, `OnSize(fn)` (the card got another size: the user picked one, the grid got narrower or wider), `FitList(list)` (shows only the items of a list that fit the card, now and after every size change; returns a function that fits it again), `Navigate(url)`, `Kpi(o)` (a tile like the built-in ones: `{ E, Value, Unit, Sub }`) and `Trend({ Max, Label })` (a sparkline `{ E, Push(v), Values }`).
- Plugins of this repository: `HttpServer` (SysWeaver.HttpServer: the *Web server* card, 2x4 / 4x2 / 1x6, requests per second with a sparkline, traffic, sessions, cache hits, *Statistics* opens the HttpServer tab of the statistics page) and `Memory` (SysWeaver.MicroServices.ServiceManager: the *Memory* tile, 1x2 / 2x2, the working set with a sparkline, hidden by default); both for the users who may read the statistics (`Auth` "Ops,Debug").

#### `Welcome.html` / `welcome.js` / `welcome.css`
- A static page (not a template) with the logo and an empty `h1.AppName` (`<main class="Welcome">`, `img.Logo`). `welcomeAppName()` reads the application name from the shell window (`top.SysWeaverAppTitle`, the templated index.html title); stand alone (or before the shell set it) `Sw.Page.AppName()` reads `name` of the templated `app/manifest.json`, and the tab title becomes "<app name> - Welcome"; only without any name the heading is removed.
- `welcomeMain()` fills the name and probes `Api/auth/GetUserSalt("dummy")` (a 404, no auth service, means "no sign in" and is not reported). When signing in is available the logo gets class `Click`, a `p.Lead` ("Sign in to continue.") and a large primary `Sw.Button` (class `SignIn`, icon `login`, text "Sign in", tool tip "Click to sign in") are added and the button is focused (after the loader released the focus; `focusVisible: false`, so no focus ring shows until the keyboard is used). Both call `welcomeSignIn`, which navigates with `Sw.Page.Navigate("../auth/Login.html", "_self")`: inside the shell the `IframeNavigating` message updates the history and the deep link hash before the frame navigates.
- `welcome.css`: centered column (42% from the top, a solid `.sw-weave-panel` on the `body.sw-weave` pattern), logo (`--size` = min(60vw, 40vh, 100%), 18% of it clear below it; `img.Logo.Click` gets a soft frame on hover / focus, never an effect on the mark itself), `h1.AppName`, `p.Lead`, the large `button.SignIn` (1.25x touch height, larger font).

#### `manifest.json`
- A template (`$` JS-string transforms): `start_url` and `scope` = `../` (relative to the manifest, so the site root as the browser sees it: an installed app works below a reverse proxy sub-path and the internal host is never in the file), `short_name`/`name`/`description` from `EnvInfo`, `theme_color` = `${$Color.Color}` and `background_color` = `${$Color.Background}` (the application colours, `HashColors.AppColors`), icons `../icon.svg` (any), `../icon-180.png`, `../icon-192.png` and `../icon-512.png` (all generated per app by the server, `HttpServerBase_Favicon.cs`; no maskable icon), `display: fullscreen`, `screenshots` = `../logo.svg` (1024x768), `sysweaver_optimized_send` = `${Client.OptimizedSend}`.

#### `tags.js` / `tags.css`
- Optional library (no first-party consumer). API `new Sw.TagsGallery({FindTags, GetTags, RemoveTag, AddTag, MaxTagCount, Options})` (`.E`, `Update()`, `GetTags()`, `Ready`); the global aliases `TagGalleryParams`, `Tag`, `FilterTags`, `SetTagClassName`, `CreateTagsGallery` keep their signatures and results (`{Element, Update, GetTags}`).
- Renders `<SysWeaver-TagsGallery>` (role list, `Embedded` / `options.Class`) with one `<SysWeaver-TagEdit>` (role listitem, `tag.Class`, title `Desc`) holding `<SysWeaver-TagText>` and, with `RemoveTag`, a ghost `Sw.Button` (icon `RemoveIcon`, busy while removing). With `AddTag` and fewer than `MaxTagCount` tags an Add `Sw.Button` (class `TagAdd`, first or last) opens `Sw.Dialog.Select` over `FindTags(search)` (all tags with `ShowAllTags`, else only after typing; existing codes excluded; keyboard: type, arrows, Enter). Failures show fail toasts (`AddError` / `RemoveError` / `SearchError` / `FilterError` + the message); the gallery re-renders after each change.
- `tags.css`: Sw token based chips (touch sized, `--sw-accent1`), `.Keep` (green) / `.Ignore` (blue) variants, `.Embedded`, icon classes `IconTagAdd` / `IconTagRemove`.

### Server interaction

| Call (from) | Server side | Purpose |
|---|---|---|
| `Api/application/GetMenu` with "Default" \| "User" \| "Theme" \| "User,Theme" (the shell, `Sw.Shell.GetMenu`) | `WebMenuService.GetMenu` (SysWeaver.MicroService.HttpServer, `[WebApiUrl("application")]`), client cache 1 s, request cache 60 s | Returns a `WebMenu { RootUri, Items }` tree for the session |
| `Api/auth/GetUser` (the shell) | `AuthManagerService.GetUser` | `{ Succeeded, NickName, ... }` for the user button |
| `../Api/HaveService` (`home.js`) | `ServiceManager.HaveService` | Feature detection of `CustomUserImageService` |
| `../Api/HomeCardPlugins`, `../Api/HomeCard.js?"<Name>"` (`home.js`) | `ServiceManager.HomeCardPlugins` / `HomeCardScript` (any signed in user; only the plugins the `Auth` of their json lets through) | The home card plugins of the running services and their scripts |
| `../Api/GetHomeLayout`, `../Api/SetHomeLayout` (`homecards.js`) | `ServiceManager.GetHomeLayout` / `SetHomeLayout` (any signed in user; `KeyValueStore.UserApp`, key `HomeLayout_<user guid>`) | The user's dashboard layout `{ Order, Hidden, Sizes }` (null: the default) |
| `../Api/GetHomeCustomCards`, `../Api/DeleteHomeCustomCard` (`homecards.js`), `../Api/GetHomeCustomCardRights`, `../Api/AddHomeCustomCard` (`homeadd.js`) | `ServiceManager` custom home cards (any signed in user; global cards need Admin or Debug; `KeyValueStore.AllApp` key `HomeGlobalCards`, `KeyValueStore.UserApp` key `HomeCards_<user guid>`) | The user's custom cards, deleting one, the rights of the user, adding one |
| `../Api/debug/StatsValues` (home card plugins, `HomeCardContext.Stats`) | `ServiceManager.StatsValues` (Ops) | The statistics of every system |
| `../Api/debug/ProblemsTable`, `../Api/debug/LogTable`, `../ServerManager/GetServerInfo`, `../ServerManager/GetServicesChart` (`home.js`) | ServiceManager, ServerManager | The problem cards and the header status, the server cards |
| `../Api/auth/GetUserSalt` (`welcome.js`) | `LoginService.GetUserSalt` | Used only to detect whether login is available |
| `../edit/GetTypeInfo` (`PopUpEdit`) | `TypeService.GetTypeInfo` (`[WebApiUrl("../edit")]`) | Type descriptor for the editor |
| `../auth/UserImages/Current/small` (img) | user image service | User picture |
| `app/app.js`, `app/app.css` | `HttpServerBase` optional end points (`HandleEmpty`) | Empty unless a module provides real files |

**How the menu is built on the server (`WebMenuService`):**
- Menu items come from attributes in `SysWeaver.MicroServices/WebMenu`:
  - on service classes: `WebMenuEmbedded`, `WebMenuLink`, `WebMenuLinkExternal`, `WebMenuJs`, `WebMenuPath`, `WebMenuTable`;
  - on API methods: `WebMenuTable` / `WebMenuChart`, where `Data` defaults to the API URI.
- Each attribute names a menu (`null` = `"Default"`) and a `/`-separated `Id` path that defines the tree. Missing parents are created automatically as Path items.
- `GetMenu(menu)`:
  - concatenates the requested comma-separated menus and sorts by key, so parents come before children;
  - drops an item if its `Auth` does not match the session (`""` = any logged in user, `null` = no requirement), if it is a `NoUser` item while a user is logged in, if its parent was dropped, or if its optional `Dynamic` callback returns false;
  - sorts siblings by `Order`, then by `Name`, and removes empty Path folders.
- `HttpServerBase` itself registers:
  - `Welcome` (`app/Welcome.html`, NoUser, order -100) and `Home` (`app/Home.html`, auth `""`, order -100), so exactly one of them is the first item;
  - the `Theme` menu (Js items `if(setTheme('…'));false`, which return false so the menu stays open);
  - the `Debug/Http Server` and `Debug/Data` folders.
- The auth services fill the `User` menu with Embedded `auth/*.html` pages (Login, Logout, SignUp, passkeys, password, email and phone management, …).
- Templates used here: `app/Home.html` and `app/manifest.json` (registered with `AddTemplateMatch` in `HttpServerBase`).

### State and persistence

| Key / mechanism | Owner | Content |
|---|---|---|
| `localStorage["SysWeaver.Pinned"]` | the shell (`Sw.Shell.App`) | `true` / `false`: main menu pinned |
| `localStorage["SysWeaver.MenuCollapsed.<menuName>.<itemId\|Name>"]` | `Sw.Shell.MenuTree` (the main menu, also `MainMenu`) | `"1"` when a sub-menu is collapsed. Menu names: `Main` for the main menu, `NoName` or the WebMenu name for `application.js` pop-up menus |
| `localStorage["SysWeaver.PopUpRecent.<id>"]` | `Sw.SearchSelection` (also `SearchablePoupSelection`) | JSON `{ Filter, Recent[] }` |
| `sessionStorage[<url>]` | the core page state (`Sw.History`); cleared by the shell when a page is opened (`Sw.History.ClearOther`) | Per-page state of embedded pages (scroll position etc.) |
| `history.state` + `location.hash` | `Sw.Shell.ContentHost` | state = absolute content URL; hash = Base64(url) (deep link) |
| `window.SysWeaverApp`, `window.SysWeaverAppTitle`, `window.SysWeaverDoneFirst` | the shell | Global shell references and flags (also `window.ReloadAll`) |
| `window.postMessage` to `window.top` | Embedded pages (`Sw.Frame.PostTop`) | `IframeNavigating {Url}` (from `Sw.Page.Navigate(url, "_self")` / `Open`), `LoaderRemoved` (from `Sw.Page.Loaded` / `PageLoaded`; only the current content frame counts) |
| `localStorage["SysWeaver.Home.Layout.<nick>"]` | `HomeDashboard` (homecards.js) | The cached dashboard layout `{ Order, Hidden, Sizes }` (the server keeps the user's layout) |
| `localStorage["SysWeaver.Home.Shown.<nick>"]` | `HomeDashboard` | The cards that had content on the last visit (id -> size): their places are reserved from the first paint |
| `localStorage["SysWeaver.Home.PassKey"]`, `localStorage["SysWeaver.Home.PassKeyLater"]` | `homePassKey` | The passkey card was shown last time; when the user chose *Not now* |
| `InterOp` (BroadcastChannel `"SysWeaver"`, with a fallback over windows the page opened) | home.js to the shell | `UserImageChanged` |
| `?useTheme=` URL parameter | `Sw.Url.AppendTheme` | Forwards a forced theme to embedded pages and new tabs |

### Dependencies

- **Compatibility bundles need:** `common/common.js` (sw/core.js + sw/ui.js + the common.js globals) loaded first; `common/theme.css` supplies the theme variables and `html.Embedded`.
- **Needs from elsewhere:** `Edit`, `EditOptions` and `TypeMemberFlags` from `edit/` (SysWeaver.MicroService.Edit, only for `PopUpEdit`); `Sw.Upload` (common/fileUploader.js, SysWeaver.MicroService.FileUploader, only for Home); icons from IconModule; `explore/table.html` and `chart/chart.html` for Table and Chart menu items.
- **Consumers:**
  - `index.html` (the shell, through `sw/shell.js`);
  - pages on the `common/common.js` bundle (other projects, srcData templates) that load `../app/application.js` and `../app/application.css` for `PopUp`, `Confirm`, `PopUpMenu`, `PopUpSelection` and `SearchablePoupSelection`;
  - `app/app.js` provided by applications (`AppMain` hook).

### Structural observations

- **Generated compatibility bundles.** `application.js` / `application.css` are build outputs of `SwWeb bundle` (sources: [`../shell`](../shell/README.md)); edit the sources and rebuild. They consist of the Sw shell plus a thin compatibility layer over the Sw ui library (dialogs, menus).
- **Implicit contract for embedded pages.** Hosted pages run in an iframe inside `<app-content>` and are expected to: use `Sw.Page.Loading` / `Sw.Page.Main(fn, {Loading})` (or the alias `AddLoading`), which posts `LoaderRemoved` when done so the frame is shown early (otherwise 1 s after load); navigate with `Sw.Page.Navigate(url, "_self")` (or the alias `Open`), which posts `IframeNavigating` so the shell records history; support the `html.Embedded` class and a transparent background.
- **Tags gallery:** `tags.js`/`tags.css` are not referenced by any first-party page (an optional library built on Sw that also provides the global aliases).

## JavaScript reference

All files are classic scripts with `"use strict"`; the globals below are the page entry points (called from `data-sw-main`) and the public library names.

### `home.js`

| Name | Kind | Description |
|---|---|---|
| `homeMain()` | async function | Entry point (see Files). |
| `homeUploaded(img, res, files)` | function | Reports a `Sw.Upload.Files` result for the user image (toasts, image switch, `UserImageChanged`). |
| `homeBuiltInCards(main, shell)` | function | The built-in card definitions in their default order. |
| `homeLoadPlugins(dash)` | async function | Loads the home card plugins (`Api/HomeCardPlugins`, the scripts, `swHomeCard_<Name>`) and adds their cards in list order. |
| `homeManageButton(main, dash)` | function | The *Manage* button in `.sw-ph-actions`. |
| `homeServerData()`, `homeProblemsData()` | function | The shared server and problem requests (asked once). |

### `homecards.js`

| Name | Kind | Description |
|---|---|---|
| `HomeDashboard` | class | `constructor({ Main, Grid, Shell, Nick })`; `Add(defs, plugin)`, `Sync()` (places follow the layout), `LoadServer()`, `SetPluginsDone()`, `Order()`, `IsHidden(id)`, `Save(order, hidden, sizes)`, `ChosenSize(id)`, `EffectiveSize(id)`, `SetSize(id, size)`, `ApplySizes()`, `MeasureCols()`, `Hide(id)`, `Show(id)`, `Move(id, beforeId, afterId)`, `MoveBy(id, "first" \| "prev" \| "next" \| "last")`, `Rebuild(id)`, `ShowMenu(id, ev)`, `Manage()`. |
| `HomeDashboard` custom cards | methods | `LoadCustom()` (the user's custom cards from the server), `DeleteCustom(id, { Button })` → `Promise<boolean>`, `Forget(id)` (see [Custom cards](#custom-cards)). |
| `homeCustomKinds` | object | The kinds of custom cards by name ("Table", "Chart"): `{ Icon, Desc, OpenText, Size, Scripts, Styles, Draw(ctx, card, cfg, host) }`. |
| `HomeCardContext` | class | The context of a card (see [Home card plugins](#home-card-plugins)). |
| `homeSortable(container, { Item, Handle, CanStart, OnDrop(item, prev, next), OnMenu, LongPress })` | function | Pointer drag reordering of the children of a container (mouse, pen, touch long press; works in the top window's dialogs); returns `{ Active(), Dispose() }`. |
| `homeCellSteps` | const | The widths and heights a card can have, in cells: `[1, 2, 4, 8, 16]`. |
| `homeParseSize(s)`, `homeSizeRange(r)`, `homeCardSizes(def)`, `homeColsText(w)`, `homeRowsText(h)` | function | A size `"2x4"` as `{ W, H, Key }` (null unless each is a power of two from 1 to 16); a size range `{ W, H, MinW, MaxW, MinH, MaxH }` checked (invalid values take the defaults 2x4, 1 - 4 x 2 - 8; the default moved into the range); every size of a card's range (the default first); "2 columns" / "4 rows" for people. |
| `homeTrend({ Max, Label })` | function | A sparkline. |

### `homeadd.js`

| Name | Kind | Description |
|---|---|---|
| `Sw.HomeAdd.Show({ Kind, Title, Data, Open, Config, Size, Icon })` | async function | The "Add to home page" dialog (the name, the size ranges and defaults, global); adds the card with `Api/AddHomeCustomCard`; resolves to the added card, null when cancelled or refused. |
| `Sw.HomeAdd.RootPath(url)` | function | A url of this site relative to its root, null for another site. |
| `Sw.HomeAdd.Available()` | async function | True when the user may add cards. |

### `welcome.js`

| Name | Kind | Description |
|---|---|---|
| `welcomeMain()` | async function | Entry point (see Files). |
| `welcomeSignIn(ev)` | function | Ignores modifier clicks (`Sw.BadClick`), then `Sw.Page.Navigate("../auth/Login.html", "_self")`. |

### `tags.js`

| Name | Kind | Description |
|---|---|---|
| `Sw.TagsGallery` | class | `constructor(o)` (options above), `E`, `O`, `P` (the `TagGalleryParams`), `Tags`, `Ready` (first render), `Update()`, `GetTags()`, `Chip(tag)`, `AddButton(existingCodes)`. |
| `TagGalleryParams` | class | Fields: `ShowAllTags`, `AddAtFront`, `Class`, `AddText`, `AddTitle`, `AddError`, `AddIcon`, `AddClass`, `RemoveTitle` (`{0}` = name), `RemoveError`, `RemoveIcon`, `RemoveClass`, `RemoveIconSize` (unused: buttons follow the touch size), `SearchText`, `SearchTitle`, `SearchError`, `FilterText`, `FilterTitle`, `FilterError`, `Embedded`. Texts are translated when an instance is created. |
| `Tag` | class | `Code`, `Name`, `Desc`, `Class` (shape documentation). |
| `FilterTags(tags, search, maxCount)` | function | Rank = 0.25 / len(search) * descHit + (100 - namePos); sorted descending, truncated to `maxCount`; a missing `Name` / `Desc` does not throw. |
| `SetTagClassName(tagRet, cls)` | function | Sets `Class` on every tag, returns `tagRet`. |
| `CreateTagsGallery(findTags, getTags, removeTag, addTag, maxTagCount, options)` | async function | Alias wrapper of `Sw.TagsGallery`; resolves after the first render to `{Element, Update, GetTags}`. |

## CSS reference

All three use the Sw design tokens (`--sw-*`, from `sw/ui.css`, derived from the theme colors of `common/theme.css`), so the five themes and custom Sw themes apply.

### `home.css`

| Selector | Description |
|---|---|
| `.HomeHead`, `.HomeHead .sw-ph-desc .AppDescription:empty` | The page header (ui/page.css `.sw-ph`), an empty description hidden. |
| `img.UserImage` | `--size` 3.5rem (2.75rem on phones, 2.25rem in low windows); round, border; inside the shell hidden unless it is an upload target. |
| `img.UserImage.CanUpload` (`:hover`, `:focus-visible`, `.Dragging`, `.Selecting`, `.Uploading`) | Upload target states. |
| `.HomeStatus`, `.HomeDot` | The header status badge and its dot. |
| `.HomeDash`, `.HomeSlot`, `.HomeDashEmpty` | The dashboard cell grid (`--home-col`, `--home-row`, `--home-cols`), the place of a card (`--home-w` x `--home-h` cells; the card fills it and clips), the empty state. |
| `.HomeResize`, `.HomeResizing`, `html.HomeResizingDoc` | The corner resize handle (mouse; on hover and keyboard focus), the card being resized. |
| `.HomeSortLift`, `.HomeSortDrag`, `.HomeSorting`, `html.HomeSortingDoc` | Touch lifted card, the dragged card (accent outline, elevation), no text selection while dragging. |
| `.HomeTrend`, `.HomeTrendLine`, `.HomeTrendArea` | The sparkline of plugin cards. |
| `.HomeManage`, `.HomeManageBar`, `.HomeManageList`, `.HomeManageRow`, `.HomeManageGrip`, `.HomeManageFixed`, `.HomeManageLabel`, `.HomeManageCheck`, `.HomeManageIcon`, `.HomeManageText`, `.HomeManageSize`, `.HomeManageDim`, `.HomeManageDimLabel`, `.HomeManageSteps`, `.HomeManageCount`, `.HomeManageNone` | The Manage dialog. |
| `.HomeFacts` | The server facts strip. |
| `.HomeSkel`, `.HomeSkelValue`, `.HomeSkelBadge`, `.HomeSkelRows`, `.HomeLoading` | Skeletons of the reserved places. |
| `.QuickLinks`, `.QuickIcon`, `.QuickNoIcon`, `.HomeHint` | Shortcuts and the hint. |

### `welcome.css`

| Selector | Description |
|---|---|
| `.Welcome` | Centered column 42% from the top. |
| `.Welcome img.Logo`, `.Click`, `.Click:hover`, `.Click:focus-visible` | At most 60% of the viewport width or 40% of its height; clickable logo with a soft frame on hover / focus (no effect on the mark). |
| `.Welcome h1.AppName`, `.Welcome p.Lead` | The name and the lead text. |
| `.Welcome button.SignIn` | The large sign in button. |

### `tags.css`

| Selector | Description |
|---|---|
| `SysWeaver-TagsGallery` (`.Embedded`, `.Keep`, `.Ignore`) | Wrapping flex box; variants. Honours `--SysWeaverEditDesktopRad` when defined. |
| `SysWeaver-TagEdit`, `SysWeaver-TagText`, `SysWeaver-TagEdit .sw-button` | Chips, names, remove buttons. |
| `.IconTagRemove`, `.IconTagAdd` | Mask icons (`../icons/minus.svg`, `../icons/plus.svg`). |
