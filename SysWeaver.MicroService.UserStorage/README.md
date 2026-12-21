# SysWeaver.MicroService.UserStorage

[⬆ SysWeaver overview](../README.md)

> Per-user file and link storage with access scopes (private, protected, public), retention, quotas, spreading over several folders and on-disc compression.

| | |
|---|---|
| **Layer** | Storage / Data |
| **Kind** | Micro service (`IUserStorageService`) |

## Purpose

A shared place where features can persist files on behalf of users — for example files shared in chat, AI generated content or exported tables and charts — with consistent permissions and lifetime.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Chat["Chat, AI, table and chart exporters"] -->|IUserStorageService| US["UserStorageService"]
  Up["FileUploader"] -->|"upload repos"| US
  US --> Disks[("storage folders")]
  US --> Web["storage/... URLs<br/>scope checked"]
```

Consumers only depend on the `IUserStorageService` interface from [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md) and find the service at runtime, so there are no project references to this one.

## Key features

- Access scopes: private (owner only), protected (other users with the link, optionally requiring auth tokens) and public (anyone with the link)
- Per-scope upload repositories for the [file uploader](../SysWeaver.MicroService.FileUploader/README.md), each with its own auth, size limit and extension white/black list (repository keys `UserPublic`, `UserProtected`, `UserPrivate`; only protected uploads are enabled by default)
- Retention plans (days kept after the last access, per scope) and a per-user disc quota (the least recently accessed files are deleted first, the last file is kept), optionally decided per user by an `IUserStoragePerUserHandler`
- Files spread over several storage folders, compressed on disc (Brotli by default)
- Stored links: a URL (with the stored files it references) served as an embedding page, using an extension viewer when one exists
- A file browser page for the signed in user (`userStorage/index.html`, user menu *My files*) and a storage card on the profile page (`auth/Profile.html`), see below
- APIs (below `Api/UserStorage/`) for users to list, share, move, download (zip) and delete their own files and links

## Files and links

**A file** is one stored file of one user, at `storage/<user>/<scope>/<folder>/<shard>/<name>`:

- `<user>` is the user guid encoded (`GetUserPath`, not a hash), `<shard>` the index of the storage folder.
- `<scope>` is who may read it: `private` (the owner; Debug / Admin may too), `protected` (any signed in user with the url), `_<token>_<token>` (signed in users with one of the tokens), `public` (anyone with the url). The scope is part of the url, so changing it changes the url.
- `<folder>` is `u` for uploads (the file uploader: the same name overwrites), else a random name whose last char holds the flags (`UserStorageFileFlags.UserDeletable`). Files that features store for their links (the chat's copies, a chart's data file, an exported table) are **not user deletable**: the site maintains them, they go with their link or expire. On disc a compressible file has a compression extension (`.br`).

**A link** is a small json file in the folder `l` (`storage/<user>/<scope>/l/<shard>/<random>.html` when served): `{ Url, Files }`. `Url` is what it shows (a page of the site, ex: `chart/chart.html?q=../storage/...`, or a stored file), `Files` the stored files it needs. Opening the link serves an embedding page (`srcData/embed.html`, `img.html` for images) that shows `Url` in its extension viewer. A link **without** a `Url` groups its files: it shows `userStorage/link.html`, which lists them (`GetLinkFiles`). Links are created by features (`StorePrivateLink` / `StorePublicLink`: the chat, the chart and table exporters) and by the user (`CreateStoredLink`: one or more own files). The link's scope is who may open it; everyone who may open it must be able to read its files (a public link only public files, a protected link protected or public files, a private link any file).

Rules, enforced by the server (the page shows them as disabled actions with the reason):

- **A file that is part of a link can't be deleted or moved to another scope**: delete the link first (`DeleteStoredFile`, `DeleteStoredFiles`, `SetStoredFileScope` check the links on disc, not a cache, so a link that another session just created counts). The retention and the quota still prune such files when they expire.
- Deleting a link deletes the files that belong to it (not user deletable, and in no other link of the user); the user's own files that a link grouped are kept.
- Files maintained by the site can't be deleted, moved or edited by the user.
- The browser apis only work on the signed in user's own files (no admin bypass). Making a file (or a link) protected or public needs the uploads of that scope to be enabled (`UploadProtected`, `UploadPublic`) and their auth, and the extension rules of the scope; private is always allowed.

## File browser (`userStorage/index.html`) and apis

[`srcWeb/userStorage/`](srcWeb/userStorage/README.md) is compressed into `web/` and embedded (like other services). The page: usage tiles (used of the quota with a meter, files per scope, links), the limits, then the browser card (the shared `Sw.FileBrowser` of `common/fileBrowser.js`, the same browser as the explore listing): *Files* / *Links*, search, filters (who can open it, file type, in a link; for links what they show and missing files), sort in every view, the views *list*, *details* (sortable columns, a column menu) and *large icons* (thumbnails when a `ThumbnailService` runs, else the file type icons `icons/ext/<ext>.svg`), an optional preview panel (images, video, audio, the extension viewer in a frame, text), Explorer style selection (click, Ctrl / Shift + click, check box, keys), a menu per item (View, Open the file, Edit, Download, Copy link, Make private / protected / public, Links, Create link, Delete) and the selection actions *Download as .zip*, *Create link*, *Delete all*.

| Api | Auth | What |
|---|---|---|
| `GetMyStorageStats` | signed in, rate limited (60 per minute per session) | used, quota, counts (per scope, links, files in links, maintained by the site), largest upload, retention days, the scopes the user may use, zip limits (the profile card) |
| `GetMyStorage` | signed in, rate limited (60 per minute per session) | the stats, every file (`UserStorageItem`: scope, links it is part of, `Deletable` / `Blocked` = `Link` or `System`, viewer, editor, thumbnail) and every link (`UserStorageLinkItem`: kind `File` / `Group` / `Page`, files, missing files) |
| `DeleteStoredFile` | signed in, audited, rate limited | one file (refused for a file in a link: 409, or maintained by the site: 403) |
| `DeleteStoredFiles` | signed in, audited, rate limited | several own files, returns what was deleted and why the others were not |
| `SetStoredFileScope` | signed in, audited, rate limited | move an own file to private / protected / public (new url returned) |
| `SaveStoredTextFile` | signed in, audited (the text left out), rate limited | the save url of the text editor for own user files, at most the upload limit of the scope |
| `CreateStoredLink` | signed in, audited, rate limited | a link to one (shown as is) or several (listed) own files; refused (409) when the user already has `MaxLinksPerUser` (1000) links (links made by features through `StorePrivateLink` / `StorePublicLink` are not capped) |
| `GetLinkFiles` | anyone who may open the link, IP rate limited | the files of a group link that the caller may read (`userStorage/link.html`) |
| `PrepareZipDownload` | signed in, audited, rate limited | checks the files (own, real, each passes the single download check, at most `ZipMaxFiles` and `ZipMaxMb`) and returns a one time url `storage/_zip/<ticket>/<name>.zip` (2 minutes, this session only). The zip is streamed through a pipe (never built in memory or on disc), flat unique names, the uncompressed size counted again while streaming; at most 4 zips stream at once (service wide) and `ZipMaxPerUser` (2) per user, more are refused with 503; a zip whose client doesn't read for `ZipStallSeconds` (60) is aborted and its slots freed |
| `DeleteStoredUrl` | signed in, audited, rate limited | one link, with the files stored for it that no other link uses (`IUserStorageService.DeleteStoredLink` does the same for the chat's AI tool; `IUserStorageService.DeleteStoredFile` is `DeleteStoredFile`) |
| `GetStoredFiles`, `GetAllStoredFiles`, `GetStoredUrls`, `GetAllStoredLinks` | signed in | the `IUserStorageService` methods (used by the chat) |

Thumbnails: `storage/...?thumb` is answered by the `ThumbnailService` (found at run time, no project reference; a 192 px size is added to it once) with the same access check as the file.

## Key components

- [`UserStorageService`](UserStorageService.cs) — storage, HTTP serving, pruning and the user APIs
- [`UserStorageService_Browser.cs`](UserStorageService_Browser.cs) — the file browser APIs, links of a user, thumbnails and the zip download
- [`UserStorageParams`](UserStorageParams.cs) — folders, compression, retention and upload settings
- [`UserStorageUpload`](UserStorageUpload.cs) — upload settings of one scope
- [`StoredFile`](StoredFile.cs), [`StoredUrl`](StoredUrl.cs) — the file and link information returned by the APIs

## Using it

```json
{ "Type": "SysWeaver.MicroService.UserStorageService, SysWeaver.MicroService.UserStorage",
  "Params": { "Folders": [ "D:\\UserStorage" ] } }
```

Without `Folders`, a `UserStorage` sub folder in each of the application data folders (shared by all OS users) is used. Files are served below `storage/` (`BaseUrl`). The index of the folder is part of every URL, so don't remove or reorder folders that hold data.

## Limitations and considerations

- File system based; capacity and backups are the operator's responsibility
- Public and protected items are reachable by anyone holding the link — enable public uploads deliberately
- Files are spread over the folders by a hash or at random, not by free space
- Stored files that can run scripts (html, xhtml, svg, xml) run with the site's origin for the user who stored them (a page the AI made for the user calls the site's APIs as the user, in the chat, in a tab and through a stored link). Anyone else reads them with `Content-Security-Policy: sandbox allow-scripts allow-forms allow-popups allow-popups-to-escape-sandbox allow-modals allow-downloads allow-presentation` (`UserStorageService.SandboxPolicy`): an LLM writes what its user asks for, so a stored page must never act as another reader. Sandboxed, scripts, forms and popups still work, but the page runs in a unique (opaque) origin: it can't read the site's cookies or storage, can't call its APIs as the reader and can't reach the page that shows it, and its requests to the site are cross site (no session cookie), so only public resources load. The page of a stored link frames a stored page with the html viewer without a sandbox of its own (`sandbox=0`), so the file's response decides. Stored documents run their inline scripts for every reader (`HttpServerRequest.AllowInlineScripts`: `'unsafe-inline'` in the script policy of their responses only).

## Folder layout

| Folder | Content |
|---|---|
| [`srcData/`](srcData/README.md) | HTML templates for the pages served for stored links (`embed.html`, `img.html`) |
| [`srcWeb/userStorage/`](srcWeb/userStorage/README.md) | The file browser `index.html` and the page of a group link `link.html` (`userStorage.js`, `userStorage.css`) |

## Relationships

- **Project:** [`SysWeaver.MicroService.UserStorage.csproj`](SysWeaver.MicroService.UserStorage.csproj)
- **Builds on:** [SysWeaver.Auth.Core](../SysWeaver.Auth.Core/README.md), [SysWeaver.Common](../SysWeaver.Common/README.md), [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md), [SysWeaver.MicroService.FileUploader](../SysWeaver.MicroService.FileUploader/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md)
