/**
 * @file userStorage/userStorage.js - the file browser of the signed in user (userStorage/index.html, user menu "My files", `userStorageMain`)
 * and the page of a shared link that groups several files (userStorage/link.html, `userStorageLinkMain`).
 *
 * The file browser (Design v2 dash page):
 *  - Usage on top: a usage tile (meter: used of the quota), files (per scope), links (and the files in links) and the limits (facts: quota,
 *    largest upload, how long files are kept per scope, zip limits). Api/UserStorage/GetMyStorage.
 *  - The browser card: the same file browser as the explore listing (common/fileBrowser.js, Sw.FileBrowser): Files | Links, search, Filter
 *    (files: who can open it, file type, in a link / maintained by the site; links: what it shows, who can open it, files missing), Sort
 *    (any column, every view), the views (list, details with sortable columns and a column menu, large icons: thumbnails when a
 *    ThumbnailService runs, else the file type icons of the icon module; images show themselves) and the preview panel (toggle; a dialog
 *    from the item menu on narrow screens).
 *  - Selection, Windows Explorer style: click = only this item, Ctrl / Cmd + click toggles, Shift + click selects a range, the check box
 *    toggles (touch), keys: arrows (Shift extends), Space toggles, Ctrl+A all, Enter opens, Delete deletes, Escape clears, the menu key /
 *    Shift+F10 / a right click / a long press open the item menu; the name is a link (opens the file in its viewer in a new tab).
 *  - Per item menu (files): View (the registered extension viewer, else the file in a new tab), Open the file, Edit (the registered editor,
 *    saving with SaveStoredTextFile), Download, Copy link, Make private / protected / public (confirmed, SetStoredFileScope), Links (the links
 *    the file is part of), Create link, Delete (confirmed, DeleteStoredFile). An action that can't be done is disabled with the reason.
 *  - Several selected files: Download as .zip (PrepareZipDownload, then the browser downloads the one time url), Create link (CreateStoredLink),
 *    Delete all (confirmed, DeleteStoredFiles: files in links are kept and reported).
 *  - Links: open, copy, show its files (selects them in Files), delete (confirmed, DeleteStoredUrl; deleting a link keeps the user's own files).
 *  - The server enforces every rule (a file in a link can't be deleted or moved, files maintained by the site can't be changed): the page shows
 *    them as disabled actions with the reason.
 *
 * Globals: `userStorageMain`, `userStorageLinkMain`. Dependencies: Sw core / ui, common/fileBrowser.js (the file browser page),
 * common/fileUploader.js (optional: the upload button).
 */
"use strict";

(function () {
    const el = (spec, o, ...kids) => Sw.el(spec, o, ...kids);
    const api = name => Sw.Url.Root + "Api/UserStorage/" + name;
    const call = (name, arg) => Sw.Net.Send(api(name), arg === undefined ? null : arg);
    const abs = url => new URL(url, Sw.Url.Root).href;

    /** Scope numbers of the server (UserStorageScopes). */
    const Scope = { Private: 0, Protected: 1, Public: 2 };

    /** Remembered choices (per browser). */
    const Keys = { View: "SysWeaver.UserStorage.View", Mode: "SysWeaver.UserStorage.Mode", Preview: "SysWeaver.UserStorage.Preview", Sort: "SysWeaver.UserStorage.Sort" };

    function load(key, def) {
        try {
            const v = localStorage.getItem(key);
            return v === null ? def : JSON.parse(v);
        }
        catch {
            return def;
        }
    }

    function save(key, v) {
        try {
            localStorage.setItem(key, JSON.stringify(v));
        }
        catch {
            //  (private mode: not remembered)
        }
    }

    /**
     * The name of a scope.
     * @param {number} s Scope.
     * @returns {string}
     */
    function scopeText(s) {
        switch (s) {
            case Scope.Private: return _TF("Private", "Scope of a stored file or link: only the owner can open it");
            case Scope.Public: return _TF("Public", "Scope of a stored file or link: anyone with the link can open it, also without signing in");
            default: return _TF("Protected", "Scope of a stored file or link: signed in users with the link can open it");
        }
    }

    /**
     * Who can open an item of a scope.
     * @param {number} s Scope.
     * @param {string} auth The auth tokens of a protected item ("" = any signed in user).
     * @returns {string}
     */
    function scopeTitle(s, auth) {
        switch (s) {
            case Scope.Private: return _TF("Only you can open it", "Tool tip of the private scope of a stored file or link");
            case Scope.Public: return _TF("Anyone with the link can open it, also without signing in", "Tool tip of the public scope of a stored file or link");
            default: return auth
                ? _T("Signed in users with the link and one of the roles {0} can open it", auth, "Tool tip of the protected scope of a stored file or link that needs roles.{0} is a comma separated list of roles")
                : _TF("Signed in users with the link can open it", "Tool tip of the protected scope of a stored file or link");
        }
    }

    function scopeBadge(s, auth) {
        return Sw.Badge({ Text: scopeText(s), Kind: s === Scope.Public ? "warning" : (s === Scope.Private ? "ok" : "info"), Title: scopeTitle(s, auth) });
    }

    function scopeIcon(s) {
        return s === Scope.Private ? "lock" : (s === Scope.Public ? "globe" : "users");
    }

    /**
     * Why a file can't be deleted or moved.
     * @param {string} code "Link" | "System".
     * @returns {string}
     */
    function blockedText(code) {
        return code === "Link"
            ? _TF("The file is part of a link: delete the link first", "Why a stored file can't be deleted or moved to another scope")
            : _TF("The file is maintained by the site (it goes with its link or expires), you can't change it", "Why a stored file can't be deleted, moved or edited");
    }

    const bytes = v => Sw.Format.Bytes(v || 0);
    const number = v => Sw.Format.Number(v || 0);

    /**
     * The url of the file type icon of an extension (the icon module).
     * @param {string} ext Extension.
     * @returns {string}
     */
    const extIcon = ext => Sw.Url.Root + "icons/ext/" + encodeURIComponent(ext || "blank") + ".svg";

    /**
     * A file type icon (an img that falls back to the blank icon).
     * @param {string} ext Extension.
     * @param {string} [cls] Class.
     * @returns {HTMLImageElement}
     */
    function fileIcon(ext, cls) {
        const img = el("img.us-ext" + (cls ? "." + cls : ""), { alt: "", attrs: { "aria-hidden": "true", loading: "lazy", draggable: "false" } });
        img.addEventListener("error", () => {
            const b = extIcon("blank");
            if (img.src !== b)
                img.src = b;
        });
        img.src = extIcon(ext);
        return img;
    }

    /**
     * The picture of a file in the large icons view: the thumbnail, the image itself (small images), else the file type icon.
     * @param {object} f File (UserStorageItem).
     * @returns {HTMLElement}
     */
    function bigPicture(f) {
        let src = f.Thumb ? Sw.Url.Root + f.Thumb : null;
        if (!src && /^image\//.test(f.Mime || "") && f.Size < 4 * 1024 * 1024)
            src = Sw.Url.Root + f.Href;
        if (!src)
            return fileIcon(f.Ext, "sw-fb-bigicon");
        const img = el("img.sw-fb-thumb", { alt: "", attrs: { loading: "lazy", draggable: "false" } });
        img.addEventListener("error", () => img.replaceWith(fileIcon(f.Ext, "sw-fb-bigicon")), { once: true });
        if (Sw.FadeSrc)
            Sw.FadeSrc(img);
        img.src = src;
        return img;
    }

    /**
     * A date as the user chose to see dates (the format locale of the settings menu, like the data tables: Sw.Format.TimeStamp), the
     * full time as tool tip.
     * @param {string} v The date (UTC).
     * @returns {HTMLSpanElement}
     */
    function when(v) {
        const t = Sw.Format.TimeStamp(v);
        return el("span.us-when", { title: t[0], text: t[1] });
    }

    /**
     * The text of a date (see when).
     * @param {string} v The date (UTC).
     * @returns {string}
     */
    const stamp = v => v ? Sw.Format.TimeStamp(v)[1] : "";

    /**
     * Open a page of the site in a new tab (viewers, editors, files).
     * @param {string} url Url relative to the site root.
     */
    const openTab = url => Sw.Page.Navigate(abs(url), "_blank");

    // ------------------------------------------------------------------ usage (the top of the page)

    /**
     * The usage tiles and the limits.
     * @returns {object} { E: [elements], Set(stats) }
     */
    function usageParts() {
        const used = Sw.Kpi({ Label: _TF("Storage used", "Label of the tile with the used storage of the signed in user, in the file browser"), Icon: "drive", Meter: { Max: 1, Warn: 0.8, Danger: 0.95 }, Span: 12 });
        const files = Sw.Kpi({ Label: _TF("Files", "Label of the tile with the number of stored files, in the file browser"), Icon: "file", Span: 6 });
        const links = Sw.Kpi({ Label: _TF("Links", "Label of the tile with the number of stored links, in the file browser"), Icon: "link", Span: 6 });
        const facts = Sw.Facts({ Items: [], Label: _TF("Limits", "Accessible name of the limits of the storage, in the file browser") });
        const limits = Sw.Card({ Title: _TF("Limits", "Title of the card with the storage limits of the signed in user (quota, largest file, how long files are kept)"), Span: 12, Body: facts.E, Class: "us-limits" });
        let factE = null;
        return {
            E: [used, files, links, limits],
            Set(s) {
                const pct = s.QuotaBytes > 0 ? Math.round(100 * s.UsedBytes / s.QuotaBytes) : 0;
                used.Set({
                    Value: bytes(s.UsedBytes), MeterValue: s.UsedBytes, Max: Math.max(1, s.QuotaBytes),
                    Sub: _T("of {0} ({1} %)", bytes(s.QuotaBytes), number(pct), "Under the used storage in the file browser.{0} is the quota, ex: 100 MB.{1} is the percentage used"),
                });
                files.Set({
                    Value: number(s.FileCount),
                    Sub: _T("{0} private, {1} protected, {2} public", number(s.PrivateCount), number(s.ProtectedCount), number(s.PublicCount), "Under the number of files in the file browser.{0}, {1} and {2} are numbers of files"),
                });
                links.Set({
                    Value: number(s.LinkCount),
                    Sub: _T("{0} files in links", number(s.LinkedFileCount), "Under the number of links in the file browser.{0} is the number of files that are part of a link"),
                });
                const d = s.RetentionDays || [];
                const items = [
                    { Label: _TF("Quota", "Label of the storage quota in the limits of the file browser"), Value: bytes(s.QuotaBytes), Title: _TF("When you use more, the files you viewed least recently are deleted", "Tool tip of the quota in the file browser") },
                    { Label: _TF("Largest upload", "Label of the largest file that may be uploaded, in the limits of the file browser"), Value: s.MaxFileSize > 0 ? bytes(s.MaxFileSize) : _TF("Uploads are off", "Value of the largest upload when uploads are not enabled") },
                    {
                        Label: _TF("Kept after the last view", "Label of how long stored files are kept after they were last viewed, in the limits of the file browser"),
                        Value: _T("{0} / {1} / {2} days", number(d[0]), number(d[1]), number(d[2]), "How long files are kept after the last view.{0} private, {1} protected, {2} public: numbers of days"),
                        Title: _TF("Private / protected / public files", "Tool tip of how long stored files are kept"),
                    },
                    { Label: _TF("Zip download", "Label of the limits of a zip download in the file browser"), Value: _T("{0} files, {1}", number(s.ZipMaxFiles), bytes(s.ZipMaxBytes), "The limits of a zip download.{0} the most files, {1} the largest total size") },
                    { Label: _TF("Maintained by the site", "Label of the number of files that the site maintains (the user can't delete them)"), Value: number(s.SystemFileCount), Title: _TF("Files stored by other features for their links (ex: the chat): they go with their link or expire", "Tool tip of the number of files maintained by the site") },
                ];
                const host = facts.E;
                const n = Sw.Facts({ Items: items, Card: false, Label: _TF("Limits", "Accessible name of the limits of the storage, in the file browser") });
                if (factE)
                    factE.replaceWith(n.E);
                else
                    host.replaceWith(n.E);
                factE = n.E;
            },
        };
    }

    // ------------------------------------------------------------------ the browser (Sw.FileBrowser, common/fileBrowser.js: the same browser as the explore listing)

    /**
     * The browser card: Files / Links, search, filters, sort, views, selection, menus and the preview.
     * @param {object} ctx { Reload(): Promise, Data() }.
     * @returns {object} The browser (Sw.FileBrowser) with Show(data), Select(urls).
     */
    function browserCard(ctx) {
        let data = { Files: [], Links: [], Stats: {} };
        let fb = null;
        const fileByUrl = url => data.Files.find(x => x.Url === url) || null;
        const linkByUrl = url => data.Links.find(x => x.Url === url) || null;
        const files = () => fb && fb.Mode() === "files";
        /** A link (it has files), else a file. */
        const isLink = it => Array.isArray(it.Files);

        // -------------------------------------------------------------- the selection bar

        const zipB = new Sw.Button({ Text: _TF("Download as .zip", "Button of the file browser: downloads the selected files as one zip file"), Icon: "archive", Small: true, OnClick: () => downloadZip(fb.Selected()) });
        const linkB = new Sw.Button({ Text: _TF("Create link", "Button of the file browser: creates a link to share the selected files"), Icon: "link", Small: true, Saves: true, OnClick: () => createLink(fb.Selected()) });
        const delB = new Sw.Button({ Text: _TF("Delete all", "Button of the file browser: deletes the selected files or links"), Icon: "trash", Kind: "danger", Small: true, OnClick: () => files() ? deleteFiles(fb.Selected()) : deleteLinks(fb.Selected()) });

        function updateSelection(chosen, mode) {
            const n = chosen.length;
            const isFiles = mode === "files";
            zipB.E.hidden = !isFiles;
            linkB.E.hidden = !isFiles;
            const none = _TF("Select one or more items first", "Why a button of the selection bar of the file browser is disabled");
            const max = data.Stats.ZipMaxFiles || 500;
            zipB.SetDisabled(!n || n > max, !n ? none : _T("At most {0} files at once", number(max), "Why the zip download is disabled.{0} is the most files"));
            linkB.SetDisabled(!n, none);
            const deletable = isFiles ? chosen.filter(f => f.Deletable) : chosen;
            delB.SetDisabled(!deletable.length, n && !deletable.length ? blockedText(chosen[0] && chosen[0].Blocked) : none);
        }

        // -------------------------------------------------------------- columns and filters

        const columns = mode => mode === "files"
            ? [
                { Key: "Scope", Text: _TF("Scope", "Column of the file browser: who can open the file"), W: 7.5, Value: x => x.Scope, Render: x => scopeBadge(x.Scope, x.Auth) },
                { Key: "Size", Text: _TF("Size", "Column of the file browser: the size of the file"), W: 5.5, End: true, Phone: true, DescFirst: true, Value: x => x.Size || 0, Render: x => bytes(x.Size) },
                { Key: "Saved", Text: _TF("Saved", "Column of the file browser: when the file was saved"), W: 10, DescFirst: true, Value: x => x.Saved || "", Render: x => when(x.Saved) },
                { Key: "Expires", Text: _TF("Expires", "Column of the file browser: when the file is deleted if not viewed again"), W: 10, Value: x => x.Expires || "", Render: x => when(x.Expires) },
                { Key: "Links", Text: _TF("Links", "Column of the file browser: the number of links the file is part of"), W: 3.5, End: true, DescFirst: true, Value: x => x.Links ? x.Links.length : 0, Render: x => x.Links ? number(x.Links.length) : "" },
            ]
            : [
                { Key: "Kind", Text: _TF("Kind", "Column of the file browser: what a link shows (files, a file, a page)"), W: 5, Value: x => x.Kind || "", Render: x => kindText(x) },
                { Key: "Scope", Text: _TF("Scope", "Column of the file browser: who can open the link"), W: 7.5, Value: x => x.Scope, Render: x => scopeBadge(x.Scope, x.Auth) },
                { Key: "Links", Text: _TF("Files", "Column of the file browser: the number of files of a link"), W: 4, End: true, Phone: true, DescFirst: true, Value: x => x.Files ? x.Files.length : 0, Render: x => number(x.Files.length) },
                { Key: "Saved", Text: _TF("Saved", "Column of the file browser: when the link was saved"), W: 10, DescFirst: true, Value: x => x.Saved || "", Render: x => when(x.Saved) },
                { Key: "Expires", Text: _TF("Expires", "Column of the file browser: when the link is deleted if not viewed again"), W: 10, Value: x => x.Expires || "", Render: x => when(x.Expires) },
            ];

        const scopeGroup = (title) => ({
            Key: "scope", Title: title,
            Items: [Scope.Private, Scope.Protected, Scope.Public].map(s => ({ Value: String(s), Text: scopeText(s), Icon: scopeIcon(s), Test: x => x.Scope === s })),
        });

        const filters = mode => mode === "files"
            ? [
                scopeGroup(_TF("Who can open it", "Heading of the scope group of the filter menu of the file browser")),
                Sw.FileBrowser.KindFilter(f => Sw.FileBrowser.Kind(f.Mime, f.Ext)),
                {
                    Key: "state", Title: _TF("State", "Heading of the state group of the filter menu of the file browser (in a link, maintained by the site)"),
                    Items: [
                        { Value: "link", Text: _TF("In a link", "Filter of the file browser: only files that are part of a link"), Icon: "link", Test: f => !!f.Links },
                        { Value: "free", Text: _TF("Not in a link", "Filter of the file browser: only files that are part of no link"), Icon: "file", Test: f => !f.Links && f.Blocked !== "System" },
                        { Value: "system", Text: _TF("Maintained by the site", "Filter of the file browser: only files the site maintains"), Icon: "shield", Test: f => f.Blocked === "System" },
                    ],
                },
            ]
            : [
                {
                    Key: "kind", Title: _TF("Shows", "Heading of the kind group of the filter menu of the file browser when it shows links"),
                    Items: [
                        { Value: "Group", Text: _TF("Several files", "Filter of the file browser: only links that list several files"), Icon: "folder", Test: l => l.Kind === "Group" },
                        { Value: "File", Text: _TF("One file", "Filter of the file browser: only links that show one file"), Icon: "file", Test: l => l.Kind === "File" },
                        { Value: "Page", Text: _TF("A page", "Filter of the file browser: only links that show a page of the site"), Icon: "chart", Test: l => l.Kind !== "Group" && l.Kind !== "File" },
                    ],
                },
                scopeGroup(_TF("Who can open it", "Heading of the scope group of the filter menu of the file browser")),
                {
                    Key: "state", Title: _TF("State", "Heading of the state group of the filter menu of the file browser (in a link, maintained by the site)"),
                    Items: [{ Value: "missing", Text: _TF("Files missing", "Filter of the file browser: only links whose files expired"), Icon: "warning", Test: l => !!l.Missing }],
                },
            ];

        function kindText(l) {
            return l.Kind === "Group" ? _TF("Files", "Kind of a stored link: it lists several files")
                : (l.Kind === "File" ? _TF("File", "Kind of a stored link: it shows one stored file") : _TF("Page", "Kind of a stored link: it shows a page of the site, ex: a chart"));
        }

        const linkIcon = l => el("span.us-ico-link", null, Sw.Icon(l.Kind === "Group" ? "folder" : (l.Kind === "File" ? "file" : "chart")));

        function flags(it) {
            const out = [];
            if (!isLink(it)) {
                if (it.Links)
                    out.push(el("span.sw-fb-flag", { title: _T("Part of {0} links", number(it.Links.length), "Tool tip of the link mark of a file in the file browser.{0} is the number of links"), attrs: { role: "img", "aria-label": _TF("In a link", "Accessible name of the link mark of a file in the file browser") } }, Sw.Icon("link")));
                if (it.Blocked === "System")
                    out.push(el("span.sw-fb-flag", { title: blockedText("System"), attrs: { role: "img", "aria-label": _TF("Maintained by the site", "Accessible name of the mark of a file the site maintains") } }, Sw.Icon("shield")));
            }
            else if (it.Missing)
                out.push(Sw.Badge({ Text: _T("{0} missing", number(it.Missing), "Badge of a link whose files expired.{0} is the number of missing files"), Kind: "danger" }));
            return out;
        }

        /**
         * The tool tip of a row / tile: what the item is (name, who can open it, size, dates, links).
         * @param {object} it File or link.
         * @returns {string}
         */
        function tip(it) {
            const lines = [];
            if (isLink(it)) {
                lines.push(it.Title || "", kindText(it) + (it.Target ? ": " + it.Target : ""));
                lines.push(_T("Files: {0}", number(it.Files.length), "Line of the tool tip of a link in the file browser.{0} is the number of files"));
            }
            else {
                lines.push(it.Name, _T("Size: {0}", bytes(it.Size), "Line of the tool tip of a file in the file browser.{0} is the size, ex: 12 KB"));
                if (it.Links)
                    lines.push(_T("Links: {0}", number(it.Links.length), "Line of the tool tip of a file in the file browser.{0} is the number of links the file is part of"));
            }
            lines.push(_T("Who can open it: {0}", scopeText(it.Scope), "Line of the tool tip of an item in the file browser.{0} is the scope, ex: Private"));
            lines.push(_T("Saved: {0}", stamp(it.Saved), "Line of the tool tip of an item in the file browser.{0} is when it was saved"));
            lines.push(_T("Expires: {0}", stamp(it.Expires), "Line of the tool tip of an item in the file browser.{0} is when it is deleted if not viewed again"));
            if (it.Blocked === "System")
                lines.push(blockedText("System"));
            return lines.filter(Boolean).join("\n");
        }

        // -------------------------------------------------------------- actions

        function openItem(it) {
            if (!it)
                return;
            openTab(files() ? (it.Viewer || it.Href) : it.Url);
        }

        async function setScope(f, s) {
            const texts = {
                [Scope.Private]: _TF("Only you can open the file. Links to it stop working for others.", "Text of the confirmation of making a stored file private"),
                [Scope.Protected]: _TF("Signed in users who have the link can open the file.", "Text of the confirmation of making a stored file protected"),
                [Scope.Public]: _TF("Anyone who has the link can open the file, also without signing in.", "Text of the confirmation of making a stored file public"),
            };
            if (!await Sw.Dialog.Confirm(
                _T("Make \"{0}\" {1}?", f.Name, scopeText(s).toLowerCase(), "Title of the confirmation of changing the scope of a stored file.{0} is the file name.{1} is the new scope, ex: public"),
                texts[s] + " " + _TF("The address of the file changes: copy the new link afterwards.", "Second sentence of the confirmation of changing the scope of a stored file"),
                _T("Make {0}", scopeText(s).toLowerCase(), "Button of the confirmation that changes the scope of a stored file.{0} is the scope, ex: public"),
                { Danger: s === Scope.Public, OkIcon: scopeIcon(s) }))
                return;
            const u = await call("SetStoredFileScope", { Url: f.Url, Scope: s });
            await ctx.Reload();
            fb.Select([u]);
            Sw.Info(_T("\"{0}\" is {1} now", f.Name, scopeText(s).toLowerCase(), "Toast after the scope of a stored file changed.{0} is the file name.{1} is the scope"));
        }

        async function deleteFiles(list) {
            const ok = list.filter(f => f.Deletable);
            if (!ok.length) {
                Sw.Fail(blockedText(list[0] && list[0].Blocked));
                return;
            }
            const kept = list.length - ok.length;
            const one = ok.length === 1;
            if (!await Sw.Dialog.Confirm(
                one ? _T("Delete \"{0}\"?", ok[0].Name, "Title of the confirmation of deleting one stored file.{0} is the file name")
                    : _T("Delete {0} files?", number(ok.length), "Title of the confirmation of deleting stored files.{0} is the number of files"),
                _TF("The files are deleted for good, links to them stop working.", "Text of the confirmation of deleting stored files") +
                (kept ? " " + _T("{0} of the selected files are kept: they are part of a link or maintained by the site.", number(kept), "Second sentence of the confirmation of deleting stored files.{0} is the number of files that are not deleted") : ""),
                one ? _TF("Delete file", "Button of the confirmation that deletes one stored file") : _TF("Delete files", "Button of the confirmation that deletes stored files"),
                { Danger: true, OkIcon: "trash" }))
                return;
            if (one) {
                await call("DeleteStoredFile", ok[0].Url);
                Sw.Info(_T("\"{0}\" was deleted", ok[0].Name, "Toast after a stored file was deleted.{0} is the file name"));
            }
            else {
                const r = await call("DeleteStoredFiles", ok.map(f => f.Url));
                const done = (r && r.Done) ? r.Done.length : 0;
                const failed = (r && r.Failed) ? r.Failed : [];
                if (failed.length)
                    Sw.Fail(_T("{0} files deleted, {1} not: {2}", number(done), number(failed.length), failed[0].Reason, "Toast after deleting stored files when some were not deleted.{0} and {1} are numbers of files.{2} is the reason, in English"));
                else
                    Sw.Info(_T("{0} files deleted", number(done), "Toast after stored files were deleted.{0} is the number of files"));
            }
            fb.Select([]);
            await ctx.Reload();
        }

        async function deleteLinks(links) {
            if (!links.length)
                return;
            const one = links.length === 1;
            if (!await Sw.Dialog.Confirm(
                one ? _T("Delete the link \"{0}\"?", links[0].Title, "Title of the confirmation of deleting a stored link.{0} is what the link shows")
                    : _T("Delete {0} links?", number(links.length), "Title of the confirmation of deleting stored links.{0} is the number of links"),
                _TF("Anyone with the link can no longer open it. Your own files of the link are kept; files the site stored only for the link are deleted with it.", "Text of the confirmation of deleting stored links"),
                one ? _TF("Delete link", "Button of the confirmation that deletes a stored link") : _TF("Delete links", "Button of the confirmation that deletes stored links"),
                { Danger: true, OkIcon: "trash" }))
                return;
            for (const l of links)
                await call("DeleteStoredUrl", l.Url);
            Sw.Info(one ? _TF("The link was deleted", "Toast after a stored link was deleted") : _T("{0} links deleted", number(links.length), "Toast after stored links were deleted.{0} is the number of links"));
            fb.Select([]);
            await ctx.Reload();
        }

        async function downloadZip(list) {
            if (!list.length)
                return;
            const t = await call("PrepareZipDownload", list.map(f => f.Url));
            Sw.Net.Download(abs(t.Url), t.Name);
            Sw.Info(_T("Downloading {0} files as \"{1}\"", number(t.Files), t.Name, "Toast when a zip download starts.{0} is the number of files.{1} is the zip file name"));
        }

        /**
         * The scopes a link of these files may have: allowed on the site and readable for everyone who may open the link.
         * @param {object[]} list Files.
         * @returns {object[]} [{ Value, Text, Disabled, Title }]
         */
        function linkScopes(list) {
            const allowed = new Set((data.Stats.Scopes || []).filter(x => x.Allowed).map(x => x.Scope));
            return [Scope.Private, Scope.Protected, Scope.Public].map(s => {
                let why = null;
                if (!allowed.has(s))
                    why = s === Scope.Public ? _TF("Public links are not allowed on this site", "Why a link scope can't be chosen") : _TF("Protected links are not allowed on this site", "Why a link scope can't be chosen");
                else if (s === Scope.Protected && list.some(f => f.Scope === Scope.Private || (f.Scope === Scope.Protected && f.Auth)))
                    why = _TF("Some files are private: make them protected or public first", "Why a protected link can't be created");
                else if (s === Scope.Public && list.some(f => f.Scope !== Scope.Public))
                    why = _TF("Some files are not public: make them public first", "Why a public link can't be created");
                return { Value: s, Text: scopeText(s), Icon: scopeIcon(s), Disabled: !!why, Title: why || scopeTitle(s, "") };
            });
        }

        async function createLink(list) {
            if (!list.length)
                return;
            const choices = linkScopes(list);
            const first = choices.slice().reverse().find(x => !x.Disabled) || choices[0];
            const seg = new Sw.Segmented({ Items: choices, Value: first.Value, AriaLabel: _TF("Who can open the link", "Accessible name of the choice of scope when creating a link") });
            const note = el("p.sw-dialog-text", {
                text: list.length === 1
                    ? _T("The link shows \"{0}\". While the link exists the file cannot be deleted.", list[0].Name, "Text of the create link dialog for one file.{0} is the file name")
                    : _T("The link lists the {0} files, each can be opened and downloaded. While the link exists the files can't be deleted.", number(list.length), "Text of the create link dialog for several files.{0} is the number of files"),
            });
            const reasons = el("ul.us-reasons", null, ...choices.filter(x => x.Disabled).map(x => el("li", { text: x.Text + ": " + x.Title })));
            const s = await Sw.Dialog.Show({
                Title: _TF("Create link", "Title of the dialog that creates a link to share stored files"),
                Icon: "link",
                Content: el("div.us-dialog", null, note, new Sw.Field({ Label: _TF("Who can open the link", "Label of the choice of scope when creating a link"), Control: seg }).E, reasons),
                Buttons: [
                    { Text: _TF("Cancel", "Button of the create link dialog that closes it"), Dismiss: true },
                    { Text: _TF("Create link", "Button of the create link dialog that creates the link"), Kind: "primary", Icon: "link", Value: true },
                ],
            });
            if (!s)
                return;
            const url = await call("CreateStoredLink", { Files: list.map(f => f.Url), Scope: seg.Get() });
            await ctx.Reload();
            await showLink(url);
        }

        async function showLink(url) {
            const full = abs(url);
            const box = new Sw.TextBox({ Value: full, ReadOnly: true, Copy: _TF("link", "What the copy button of the new link copies (Copy the link)"), Mono: true, Label: _TF("Link", "Label of the address of a new link") });
            await Sw.Dialog.Show({
                Title: _TF("The link was created", "Title of the dialog that shows a new link"),
                Icon: "link",
                Content: el("div.us-dialog", null, el("p.sw-dialog-text", { text: _TF("Share this address. Find the link under Links to open, copy or delete it.", "Text of the dialog that shows a new link") }), box.E),
                Buttons: [
                    { Text: _TF("Open", "Button of the new link dialog that opens the link in a new tab"), Icon: "external", OnClick: () => { openTab(url); return false; } },
                    { Text: _TF("Close", "Button of the new link dialog that closes it"), Kind: "primary", Dismiss: true },
                ],
            });
        }

        function showLinksOf(f) {
            fb.SetMode("links");
            fb.ClearFind();
            fb.Select(f.Links || []);
        }

        function showFilesOf(l) {
            fb.SetMode("files");
            fb.ClearFind();
            const keys = new Set(l.Files);
            fb.Select(data.Files.filter(f => keys.has(f.Url)).map(f => f.Url));
        }

        // -------------------------------------------------------------- menus

        /**
         * The menu of an item (with several selected: the selection actions).
         * @param {object} it File or link.
         * @param {object[]} chosen The selected items.
         * @param {object} mctx { Narrow, Preview() }.
         * @returns {object[]} Menu items.
         */
        function menuItems(it, chosen, mctx) {
            if (!files())
                return linkMenu(it, chosen, mctx);
            const f = it;
            const many = chosen.length > 1 && chosen.includes(f);
            const out = [];
            if (many) {
                out.push({ Title: _T("{0} selected", number(chosen.length), "Heading of the menu of the file browser with several selected files.{0} is the number") });
                out.push({ Text: _TF("Download as .zip", "Menu item of the file browser: downloads the selected files as one zip file"), Icon: "archive", OnClick: () => downloadZip(chosen) });
                out.push({ Text: _TF("Create link", "Menu item of the file browser: creates a link to share the selected files"), Icon: "link", OnClick: () => createLink(chosen) });
                const ok = chosen.filter(x => x.Deletable);
                out.push("-", { Text: _TF("Delete all", "Menu item of the file browser: deletes the selected files"), Icon: "trash", Danger: true, Disabled: !ok.length, Desc: ok.length ? null : blockedText("Link"), OnClick: () => deleteFiles(chosen) });
                return out;
            }
            out.push({ Title: f.Name });
            if (mctx && mctx.Narrow)
                out.push({ Text: _TF("Preview", "Menu item of the file browser: shows the file in a dialog"), Icon: "eye", OnClick: () => mctx.Preview() });
            out.push({
                Text: _TF("View", "Menu item of the file browser: shows the file in its viewer (or the file itself) in a new tab"), Icon: "eye",
                Desc: f.Viewer ? null : _TF("Opens the file itself, there is no viewer for this type", "Second line of the View menu item of a file without a viewer"),
                OnClick: () => openTab(f.Viewer || f.Href),
            });
            out.push({ Text: _TF("Open the file", "Menu item of the file browser: opens the raw file in a new tab"), Icon: "external", OnClick: () => openTab(f.Href) });
            out.push({
                Text: _TF("Edit", "Menu item of the file browser: opens the file in its editor"), Icon: "edit",
                Disabled: !f.Editor, Desc: f.Editor ? null : (f.Blocked === "System" ? blockedText("System") : _TF("There is no editor for this type of file", "Why the edit menu item of a file is disabled")),
                OnClick: () => openTab(f.Editor),
            });
            out.push({ Text: _TF("Download", "Menu item of the file browser: downloads the file"), Icon: "download", OnClick: () => Sw.Net.Download(abs(f.Href), f.Name) });
            out.push({ Text: _TF("Copy link", "Menu item of the file browser: copies the address of the file"), Icon: "copy", OnClick: () => Sw.Clipboard.Copy(abs(f.Href), { What: _TF("link", "What Copy link copies") }) });
            out.push("-");
            const allowed = new Set((data.Stats.Scopes || []).filter(x => x.Allowed).map(x => x.Scope));
            for (const s of [Scope.Private, Scope.Protected, Scope.Public]) {
                const cur = f.Scope === s;
                let why = null;
                if (!cur) {
                    if (f.Blocked)
                        why = blockedText(f.Blocked);
                    else if (!allowed.has(s))
                        why = s === Scope.Public ? _TF("Public files are not allowed on this site", "Why a stored file can't be made public") : _TF("Protected files are not allowed on this site", "Why a stored file can't be made protected");
                }
                out.push({
                    Text: _T("Make {0}", scopeText(s).toLowerCase(), "Menu item of the file browser that changes who can open the file.{0} is the scope, ex: public"),
                    Icon: scopeIcon(s), Radio: true, Checked: cur, Disabled: cur || !!why, Desc: why || (cur ? scopeTitle(s, f.Auth) : null),
                    OnClick: () => setScope(f, s),
                });
            }
            out.push("-");
            out.push(f.Links
                ? {
                    Text: _T("Links ({0})", number(f.Links.length), "Menu item of the file browser that lists the links the file is part of.{0} is the number of links"), Icon: "link",
                    Items: [
                        { Text: _TF("Show the links", "Menu item that shows the links of a file in the Links list"), Icon: "list", OnClick: () => showLinksOf(f) },
                        "-",
                        ...f.Links.map(u => { const l = linkByUrl(u); return { Text: l ? l.Title : u, Desc: l ? scopeText(l.Scope) : null, Icon: "external", OnClick: () => openTab(u) }; }),
                    ],
                }
                : { Text: _TF("Links", "Menu item of the file browser that lists the links of a file"), Icon: "link", Disabled: true, Desc: _TF("The file is not part of a link", "Why the links menu item of a file is disabled") });
            out.push({ Text: _TF("Create link", "Menu item of the file browser: creates a link to share the file"), Icon: "share", OnClick: () => createLink([f]) });
            out.push("-");
            out.push({
                Text: _TF("Delete", "Menu item of the file browser: deletes the file"), Icon: "trash", Danger: true,
                Disabled: !f.Deletable, Desc: f.Deletable ? null : blockedText(f.Blocked),
                OnClick: () => deleteFiles([f]),
            });
            return out;
        }

        function linkMenu(l, chosen, mctx) {
            const many = chosen.length > 1 && chosen.includes(l);
            if (many)
                return [
                    { Title: _T("{0} selected", number(chosen.length), "Heading of the menu of the file browser with several selected links.{0} is the number") },
                    { Text: _TF("Delete all", "Menu item of the file browser: deletes the selected links"), Icon: "trash", Danger: true, OnClick: () => deleteLinks(chosen) },
                ];
            return [
                { Title: l.Title },
                mctx && mctx.Narrow ? { Text: _TF("Preview", "Menu item of the file browser: shows the link in a dialog"), Icon: "eye", OnClick: () => mctx.Preview() } : null,
                { Text: _TF("Open", "Menu item of a stored link: opens it in a new tab"), Icon: "external", OnClick: () => openTab(l.Url) },
                { Text: _TF("Copy link", "Menu item of a stored link: copies its address"), Icon: "copy", OnClick: () => Sw.Clipboard.Copy(abs(l.Url), { What: _TF("link", "What Copy link copies") }) },
                {
                    Text: _T("Show its files ({0})", number(l.Files.length), "Menu item of a stored link: selects its files in the Files list.{0} is the number of files"), Icon: "file",
                    Disabled: !l.Files.length, Desc: l.Files.length ? null : _TF("The link has no stored files", "Why the show files menu item of a link is disabled"),
                    OnClick: () => showFilesOf(l),
                },
                "-",
                { Text: _TF("Delete", "Menu item of a stored link: deletes it"), Icon: "trash", Danger: true, OnClick: () => deleteLinks([l]) },
            ].filter(Boolean);
        }

        // -------------------------------------------------------------- preview

        function filePreview(f) {
            const show = Sw.FileBrowser.FilePreview({
                Url: Sw.Url.Root + f.Href, Name: f.Name, Mime: f.Mime, Ext: f.Ext, Size: f.Size,
                Viewer: f.Viewer ? Sw.Url.Root + f.Viewer : null, Icon: fileIcon(f.Ext, "sw-fb-bigicon"),
            });
            const facts = Sw.Facts({
                Card: false, Label: _TF("File facts", "Accessible name of the facts of the previewed file"),
                Items: [
                    { Label: _TF("Size", "Label of the size of the previewed file"), Value: bytes(f.Size) + (f.Comp ? " (" + f.Comp + ")" : ""), Title: f.Comp ? _TF("Stored compressed on disc", "Tool tip of the size of a compressed stored file") : null },
                    { Label: _TF("Who can open it", "Label of the scope of the previewed file"), Value: scopeText(f.Scope), Title: scopeTitle(f.Scope, f.Auth) },
                    { Label: _TF("Saved", "Label of when the previewed file was saved"), Value: stamp(f.Saved) },
                    { Label: _TF("Last viewed", "Label of when the previewed file was last viewed"), Value: stamp(f.LastViewed) },
                    { Label: _TF("Expires", "Label of when the previewed file is deleted if not viewed again"), Value: stamp(f.Expires) },
                    { Label: _TF("Links", "Label of the number of links of the previewed file"), Value: f.Links ? number(f.Links.length) : _TF("None", "No links") },
                    { Label: _TF("Address", "Label of the url of the previewed file"), Value: abs(f.Href), Copy: true, Mono: true },
                ],
            });
            const acts = el("div.sw-fb-pv-actions", null,
                new Sw.Button({ Text: _TF("View", "Button of the preview panel: opens the file in its viewer in a new tab"), Icon: "eye", Small: true, OnClick: () => openTab(f.Viewer || f.Href) }).E,
                new Sw.Button({ Text: _TF("Download", "Button of the preview panel: downloads the file"), Icon: "download", Small: true, OnClick: () => Sw.Net.Download(abs(f.Href), f.Name) }).E,
                f.Editor ? new Sw.Button({ Text: _TF("Edit", "Button of the preview panel: opens the file in its editor in a new tab"), Icon: "edit", Small: true, Title: _TF("Open the file in its editor, in a new tab", "Tool tip of the edit button of the preview panel of the file browser"), OnClick: () => openTab(f.Editor) }).E : null);
            const blocked = f.Blocked ? el("p.sw-fb-pv-note", null, Sw.Icon(f.Blocked === "Link" ? "link" : "shield"), el("span.sw-selectable", { text: blockedText(f.Blocked) })) : null;
            return [show, acts, blocked, facts.E];
        }

        function linkPreview(l) {
            const list = l.Files.map(u => fileByUrl(u) || { Name: u.substring(u.lastIndexOf("/") + 1), Missing: true, Url: u });
            const ul2 = el("ul.sw-fb-pv-list", null, ...list.map(f => el("li", null, f.Missing ? Sw.Icon("warning") : fileIcon(f.Ext), el("span", { text: f.Missing ? _T("{0} (missing)", f.Name, "A file of a link that no longer exists, in the preview of the link.{0} is the file name") : f.Name, title: f.Name }))));
            const facts = Sw.Facts({
                Card: false, Label: _TF("Link facts", "Accessible name of the facts of the previewed link"),
                Items: [
                    { Label: _TF("Shows", "Label of what a previewed link shows"), Value: l.Target || _T("{0} files", number(l.Files.length), "What a link of several files shows.{0} is the number of files") },
                    { Label: _TF("Who can open it", "Label of the scope of the previewed link"), Value: scopeText(l.Scope), Title: scopeTitle(l.Scope, l.Auth) },
                    { Label: _TF("Saved", "Label of when the previewed link was saved"), Value: stamp(l.Saved) },
                    { Label: _TF("Expires", "Label of when the previewed link is deleted if not viewed again"), Value: stamp(l.Expires) },
                    { Label: _TF("Address", "Label of the url of the previewed link"), Value: abs(l.Url), Copy: true, Mono: true },
                ],
            });
            const acts = el("div.sw-fb-pv-actions", null,
                new Sw.Button({ Text: _TF("Open", "Button of the preview panel: opens the link in a new tab"), Icon: "external", Small: true, OnClick: () => openTab(l.Url) }).E,
                new Sw.Button({ Text: _TF("Copy link", "Button of the preview panel: copies the address of the link"), Icon: "copy", Small: true, OnClick: () => Sw.Clipboard.Copy(abs(l.Url), { What: _TF("link", "What Copy link copies"), Button: true }) }).E);
            return [acts, el("h4.sw-fb-pv-sub", { text: _TF("Files of the link", "Heading of the files of a previewed link") }), ul2, facts.E];
        }

        function previewMany(chosen) {
            const isFiles = files();
            const total = isFiles ? chosen.reduce((s, f) => s + (f.Size || 0), 0) : 0;
            const list = el("ul.sw-fb-pv-list", null, ...chosen.slice(0, 30).map(x => el("li", null, isFiles ? fileIcon(x.Ext) : linkIcon(x), el("span", { text: isFiles ? x.Name : x.Title, title: isFiles ? x.Name : x.Title }))));
            return [
                el("h3.sw-fb-pv-title", { text: _T("{0} selected", number(chosen.length), "The number of selected items in the file browser.{0} is the number") }),
                isFiles ? el("p.sw-fb-pv-many", { text: _T("{0} in all", bytes(total), "The total size of the selected files in the preview of the file browser.{0} is the size, ex: 12 MB") }) : null,
                isFiles ? el("div.sw-fb-pv-actions", null, zipActs()) : null,
                list,
                chosen.length > 30 ? el("p.sw-fb-pv-many", { text: _T("and {0} more", number(chosen.length - 30), "Under the first selected items in the preview of the file browser.{0} is the number of items not listed") }) : null,
            ];
        }

        const zipActs = () => [
            new Sw.Button({ Text: _TF("Download as .zip", "Button of the file browser: downloads the selected files as one zip file"), Icon: "archive", Small: true, OnClick: () => downloadZip(fb.Selected()) }).E,
            new Sw.Button({ Text: _TF("Create link", "Button of the file browser: creates a link to share the selected files"), Icon: "link", Small: true, OnClick: () => createLink(fb.Selected()) }).E,
        ];

        // -------------------------------------------------------------- the browser

        fb = Sw.FileBrowser({
            StateKey: "SysWeaver.UserStorage", Multi: true, Class: "us-browser",
            Label: _TF("Stored files", "Accessible name of the list of the file browser"),
            Title: m => m === "files" ? _TF("Files", "Title of the browser card of the file browser when it shows the files") : _TF("Links", "Title of the browser card of the file browser when it shows the links"),
            Modes: [
                { Value: "files", Text: _TF("Files", "Choice in the file browser: show the stored files"), Icon: "file" },
                { Value: "links", Text: _TF("Links", "Choice in the file browser: show the stored links"), Icon: "link" },
            ],
            ModesLabel: _TF("Show files or links", "Accessible name of the switch between files and links in the file browser"),
            Mode: "files",
            Sort: [{ Key: "Saved", Desc: true }],
            Items: m => m === "files" ? data.Files : data.Links,
            Key: it => it.Url,
            Name: it => isLink(it) ? (it.Title || it.Name || "") : it.Name,
            Search: it => isLink(it) ? ((it.Title || "") + " " + (it.Name || "")) : it.Name,
            Link: it => !isLink(it)
                ? { Url: abs(it.Viewer || it.Href), Target: "_blank", Title: _T("Open {0} in a new tab", it.Name, "Tool tip of the name of a file in the file browser.{0} is the file name") }
                : { Url: abs(it.Url), Target: "_blank", Title: it.Target || _T("Open {0} in a new tab", it.Title, "Tool tip of the name of a link in the file browser.{0} is what the link shows") },
            Icon: (it, big) => !isLink(it) ? fileIcon(it.Ext, big ? "sw-fb-bigicon" : null) : linkIcon(it),
            Picture: it => !isLink(it) ? bigPicture(it) : linkIcon(it),
            Tip: it => tip(it),
            Flags: it => flags(it),
            Meta: it => !isLink(it) ? bytes(it.Size) : _T("Files: {0}", number(it.Files.length), "The number of files of a link, in the list view of the file browser.{0} is the number of files"),
            Columns: m => columns(m),
            Filters: m => filters(m),
            Menu: (it, chosen, mctx) => menuItems(it, chosen, mctx),
            Open: it => openItem(it),
            Preview: it => !isLink(it) ? filePreview(it) : linkPreview(it),
            PreviewBadge: it => scopeBadge(it.Scope, it.Auth),
            PreviewKey: it => it.Saved + "|" + it.Scope + "|" + (it.Links ? it.Links.length : 0),
            PreviewMany: chosen => previewMany(chosen),
            OnDelete: chosen => {
                if (files() && !chosen.some(f => f.Deletable)) {
                    Sw.Page.Announce(blockedText(chosen[0] && chosen[0].Blocked));
                    return;
                }
                return files() ? deleteFiles(chosen) : deleteLinks(chosen);
            },
            Selection: {
                Actions: () => [zipB, linkB, delB],
                Update: (chosen, m) => updateSelection(chosen, m),
            },
            Empty: m => m === "files"
                ? { Icon: "file", Title: _TF("No files yet", "Empty state of the file browser without files"), Text: _TF("Files you upload, and files that features store for you (ex: exported tables and charts), show up here.", "Text of the empty state of the file browser without files") }
                : { Icon: "link", Title: _TF("No links yet", "Empty state of the file browser without links"), Text: _TF("Select files and choose Create link to share them. Links that features create (ex: the chat) show up here too.", "Text of the empty state of the file browser without links") },
        });

        return {
            E: fb.E,
            Show(d) {
                data = d || data;
                fb.Show();
            },
            Select: urls => fb.Select(urls),
        };
    }

    // ------------------------------------------------------------------ the page

    async function userStorageMain() {
        const done = Sw.Page.Loading ? Sw.Page.Loading() : () => { };
        try {
            let data = null;
            const usage = usageParts();
            let browser = null;
            const reload = async () => {
                data = await Sw.Net.Get(api("GetMyStorage"), { Reload: true, NoNavigate: true });
                usage.Set(data.Stats);
                browser.Show(data);
            };
            const refresh = new Sw.Button({
                Text: _TF("Refresh", "Button in the header of the file browser that reloads the files"), Icon: "refresh",
                OnClick: () => reload(),
            });
            const actions = [refresh];
            const page = Sw.PageLayout({
                Type: "dash",
                Title: _TF("My files", "Title of the file browser of the signed in user"),
                Description: _TF("The files and links you stored: who can open them, how much space they use, and downloads.", "One line description of the file browser"),
                Actions: actions,
            });
            try {
                data = await Sw.Net.Get(api("GetMyStorage"), { Reload: true, NoNavigate: true });
            }
            catch (e) {
                page.Add(Sw.StateView({
                    Kind: "error", Icon: "file",
                    Title: _TF("Can't show your files", "Title of the file browser when the files can't be loaded"),
                    Text: (e && e.message) || _TF("Sign in to see your files.", "Text of the file browser when the files can't be loaded"),
                    Actions: [new Sw.Button({ Text: _TF("Try again", "Button of the file browser when the files can't be loaded: loads the page again"), Icon: "refresh", OnClick: () => location.reload() })],
                }));
                return;
            }
            //  The upload button: the repo of the most open scope the user may upload to (protected by default), the file can be moved later
            const scopes = (data.Stats.Scopes || []).filter(x => x.UploadRepo);
            const up = scopes.find(x => x.Scope === Scope.Protected) || scopes.find(x => x.Scope === Scope.Private) || scopes[0];
            if (up && Sw.UploadButton) {
                const b = Sw.UploadButton({
                    Text: _TF("Upload", "Button in the header of the file browser that uploads files"), Repo: up.UploadRepo,
                    Title: _T("Upload files as {0} (at most {1} each), or drop them here", scopeText(up.Scope).toLowerCase(), bytes(up.MaxFileSize), "Tool tip of the upload button of the file browser.{0} is the scope, ex: protected.{1} is the largest file size"),
                    OnUploaded: () => reload(),
                });
                page.Header && page.Header.AddAction ? page.Header.AddAction(b) : actions.push(b);
            }
            browser = browserCard({ Reload: reload, Data: () => data });
            page.Add(Sw.Grid({ Content: usage.E, Label: _TF("Storage usage", "Accessible name of the usage tiles of the file browser") }));
            page.Add(Sw.Grid({ Content: [browser], Label: _TF("Files and links", "Accessible name of the browser card of the file browser") }));
            usage.Set(data.Stats);
            browser.Show(data);
            //  "?select=<url>": select an item (ex: from the profile page)
            const q = new URLSearchParams(location.search).get("select");
            if (q)
                browser.Select([q]);
        }
        finally {
            done();
        }
    }

    // ------------------------------------------------------------------ the page of a link with several files (userStorage/link.html?l=<link url>)

    async function userStorageLinkMain() {
        const done = Sw.Page.Loading ? Sw.Page.Loading() : () => { };
        try {
            const link = new URLSearchParams(location.search).get("l") || "";
            const page = Sw.PageLayout({
                Type: "read",
                Title: _TF("Shared files", "Title of the page of a shared link with several files"),
                Description: _TF("Open or download the files.", "One line description of the page of a shared link with several files"),
                MenuTitle: false, Class: "us-linkpage",
            });
            let v;
            try {
                v = await Sw.Net.Send(api("GetLinkFiles"), link, { NoNavigate: true });
            }
            catch (e) {
                page.Add(Sw.StateView({ Kind: "error", Icon: "link", Title: _TF("Can't show the files", "Title of the page of a shared link when the files can't be loaded"), Text: (e && e.message) || "" }));
                return;
            }
            const list = Sw.ListCard({
                Title: _TF("Files", "Title of the list of files of a shared link"), Count: true, Span: 12,
                Empty: { Icon: "file", Title: _TF("No files", "Empty state of a shared link without files"), Text: _TF("The files of the link expired or were removed.", "Text of the empty state of a shared link without files") },
            });
            list.SetItems((v.Files || []).map(f => ({
                Key: f.Href, Text: f.Name, Icon: "file", Meta: bytes(f.Size),
                Title: _T("Open {0}", f.Name, "Tool tip of a file of a shared link.{0} is the file name"),
                Href: abs(f.Viewer || f.Href),
            })));
            const cards = [list];
            if (v.Hidden)
                cards.unshift(Sw.Card({ Span: 12, Body: el("p", { text: _T("{0} files of the link are not shown: they expired, or you may not open them.", number(v.Hidden), "Note on the page of a shared link.{0} is the number of files not shown") }) }));
            page.Add(Sw.Grid({ Content: cards, Label: _TF("Shared files", "Accessible name of the content of the page of a shared link") }));
        }
        finally {
            done();
        }
    }

    window.userStorageMain = userStorageMain;
    window.userStorageLinkMain = userStorageLinkMain;
})();
