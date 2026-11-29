/**
 * @file explore/explore.js - the generated end point listing page (`<any folder>/explore`).
 *
 * Not a static page: ExploreHttpServerModule serves the template srcData/index.html (placeholders `$(NAME)`) which loads sw/core.js,
 * sw/ui.js, common/fileBrowser.js, this file and their style sheets, and calls `exploreMain()` (`<body data-sw-main>`), which reads the
 * ExploreData from the `<script type="text/plain" id="swExploreData">` block. Globals: `exploreMain`, `Build(data)`.
 *
 * ExploreData: `{FolderSuffix, FolderIcon, VirtualFolderIcon, ApiIcon, IconBase, ExtIconBase, MimeIconBase, BaseUrl, LocalUrl, Items}`;
 * ExploreItem: `{Name, Method, Type (0 Unknown, 1 Folder, 2 File, 3 Api, 4 FileUpload, 5 Builtin: an API like end point of the web server
 * itself, outside the API module: login, logout, basic_auth, serverTime ...), ClientCacheDuration, RequestCacheDuration, PerSession,
 * CompPreference, PreCompressed, Auth, Location, Size, LastModified, Mime}`.
 *
 * The page (Design v2 dash page, the same file browser as the user's files: common/fileBrowser.js, Sw.FileBrowser):
 *  - The page header: "Explore", the folder as description, the item count, "Open the folder" (the folder itself, in a new tab).
 *  - The navigation bar (the head of the browser card): Up, then the path (Root › Api › …) as links; the › after a folder is a menu of its
 *    sub folders (read from their explore pages), so any folder of the path jumps to any of its children in two clicks.
 *  - The browser: search, Filter (kind: folders, files, end points; file type; access), Sort (any column, folders first), the views list /
 *    details (columns: size, type, modified, access, client and server cache, compression, stored; the optional ones in the column menu) /
 *    large icons (images show themselves) and the preview panel (the file, its registered viewer, the start of a text file, the content of
 *    a folder, the facts of every item). Read only: no selection actions, no delete.
 *  - Links are real links (Ctrl / middle click: a new tab, Alt+click copies the address); a folder opens in this tab, a file in its viewer.
 * Remembered: `SysWeaver.Explore.*` (see fileBrowser.js). Styled by explore/explore.css.
 */
"use strict";

(function () {
    const Sw = window.Sw;
    const el = (spec, o, ...kids) => Sw.el(spec, o, ...kids);
    const FB = () => Sw.FileBrowser;

    /** Item types (ExploreItem.Type). */
    const T = { Unknown: 0, Folder: 1, File: 2, Api: 3, Upload: 4, Builtin: 5 };

    /**
     * Lower case extension of a name ("" without one).
     * @param {string} n The name.
     * @returns {string}
     */
    function fileExt(n) {
        const i = n.lastIndexOf(".");
        return i < 0 ? "" : n.substring(i + 1).toLowerCase();
    }

    /**
     * A name as an url path (each segment encoded): a file named "javascript:x", "a?b" or "a#b" stays a relative path to that file.
     * @param {string} n The name (a path relative to the folder).
     * @returns {string}
     */
    const urlName = n => String(n).split("/").map(encodeURIComponent).join("/");

    /** A date of the listing (null for none: dynamic end points have the minimum date). */
    function dateOf(v) {
        if (!v)
            return null;
        const d = new Date(v);
        return isNaN(d) || d.getFullYear() < 1980 ? null : d;
    }

    /** The text of a cache duration (seconds). */
    function cacheText(d) {
        if (!(d > 0))
            return "";
        if (d > 1500000000)
            return "∞";
        return Sw.Format.TimeSpan(d);
    }

    function cacheTitle(d) {
        if (!(d > 0))
            return _TF("Not cached", "Tool tip of a cache duration of a web resource that is never cached");
        if (d > 1500000000)
            return _TF("Cached until the service is restarted", "Tool tip of a cache duration of a web resource that is cached until the service is restarted");
        return _T("Cached for {0} seconds", Sw.Format.Number(d), "Tool tip of a cache duration of a web resource.{0} is the number of seconds");
    }

    /** The auth tokens of an item ([] = any signed in user; null = anyone). */
    function tokensOf(it) {
        if (it.Auth === null || it.Auth === undefined)
            return null;
        return it.Auth.split(",").map(x => x.trim()).filter(Boolean);
    }

    function accessText(it) {
        const t = tokensOf(it);
        if (!t)
            return _TF("Anyone", "Who can open a web resource: everyone, also without signing in");
        if (!t.length)
            return _TF("Signed in users", "Who can open a web resource: any signed in user");
        return _T("Signed in users with the role {0}", t.join(", "), "Who can open a web resource: signed in users with one of the roles.{0} is a comma separated list of roles");
    }

    function authNode(it) {
        //  Quiet text for the common cases (most items share them: no solid tag on every row), a tag per role
        const t = tokensOf(it);
        if (!t)
            return el("span.sw-fb-dim", { text: _TF("Anyone", "Access column of the web resource listing: everyone can open it, also without signing in"), title: accessText(it) });
        if (!t.length)
            return el("span", { text: _TF("Signed in", "Access column of the web resource listing: any signed in user can open it"), title: accessText(it) });
        const wd = el("div", { title: accessText(it) });
        t.forEach(x => wd.append(el("span.sw-tag", { text: x })));
        return wd;
    }

    /** The data of another folder: its explore page, the json of its data block (cached). */
    const folders = new Map();

    function loadFolder(exploreUrl) {
        if (!folders.has(exploreUrl))
            folders.set(exploreUrl, fetch(exploreUrl, { credentials: "same-origin" }).then(r => {
                if (!r.ok)
                    throw new Error(r.status + " " + r.statusText);
                return r.text();
            }).then(html => {
                const d = new DOMParser().parseFromString(html, "text/html").getElementById("swExploreData");
                return JSON.parse(d ? d.textContent : "null");
            }).catch(e => {
                folders.delete(exploreUrl);
                throw e;
            }));
        return folders.get(exploreUrl);
    }

    /**
     * The explore page.
     */
    class Explore {
        /**
         * @param {object} data The ExploreData.
         */
        constructor(data) {
            /** @type {object} The ExploreData. */
            this.Data = data;
            this.Items = data.Items || [];
            const q = location.search;
            /** @type {string} The query string kept on every link. */
            this.Query = q && q.length > 1 ? q : "";
            /** @type {boolean} Files open in a new tab only when embedded (the app shell). */
            this.Embedded = window.parent !== window;
            /** @type {string} "explore" (the suffix of a folder's explore page). */
            this.Explore = data.FolderSuffix.substring(1);
            const parts = (data.LocalUrl || "").split("/").filter(Boolean);
            /** @type {string[]} The folders of the path (not the root). */
            this.Parts = parts;
        }

        // ---------------------------------------------------------- item info

        /**
         * The link, icon and texts of an item (cached on the item).
         * @param {object} it The item.
         * @returns {object}
         */
        Info(it) {
            if (it.SwInfo)
                return it.SwInfo;
            const d = this.Data;
            const q = this.Query;
            const name = urlName(it.Name);
            const abs = d.BaseUrl + name;
            const r = { Url: name + q, Abs: abs, Img: d.ApiIcon, Ext: "", NewTab: false, View: false, Kind: "", KindText: "" };
            switch (it.Type) {
                case T.Folder:
                    r.Img = (it.Location || "").startsWith("[Folder]") ? d.FolderIcon : d.VirtualFolderIcon;
                    r.Url = name + d.FolderSuffix + q;
                    r.Folder = name + "/" + q;
                    r.Tip = _T("Explore the folder {0}", abs, "Tool tip of a folder of the web resource listing.{0} is the url of the folder");
                    r.KindText = _TF("Folder", "Kind of an item of the web resource listing: a folder");
                    break;
                case T.File:
                    r.Ext = fileExt(it.Name);
                    r.Img = d.ExtIconBase + (r.Ext || "bin") + ".svg";
                    r.NewTab = true;
                    r.View = true;
                    r.Kind = FB().Kind(it.Mime, r.Ext);
                    r.Tip = _T("Open {0}", abs, "Tool tip of a file of the web resource listing (opens it, in its viewer when there is one).{0} is the url");
                    r.KindText = r.Ext ? r.Ext.toUpperCase() : _TF("File", "Kind of an item of the web resource listing: a file without an extension");
                    break;
                case T.Api:
                    r.Ext = fileExt(it.Name);
                    r.Url = d.IconBase + "../explore/api.html?q=" + encodeURIComponent(d.LocalUrl + it.Name);
                    r.Tip = _T("Explore the API {0}", abs, "Tool tip of an API of the web resource listing (opens the API explorer).{0} is the url of the API");
                    r.KindText = _TF("API", "Kind of an item of the web resource listing: an API call");
                    break;
                case T.Upload:
                    r.NewTab = true;
                    r.Tip = _T("Open {0}", abs, "Tool tip of a file of the web resource listing (opens it, in its viewer when there is one).{0} is the url");
                    r.KindText = _TF("Upload", "Kind of an item of the web resource listing: an end point that receives uploaded files");
                    break;
                case T.Builtin:
                    r.Tip = _T("Open {0}", abs, "Tool tip of a file of the web resource listing (opens it, in its viewer when there is one).{0} is the url");
                    r.KindText = _TF("Built-in", "Kind of an item of the web resource listing: an end point the web server handles itself, like an API (ex: login, logout, serverTime)");
                    break;
                default:
                    r.Ext = fileExt(it.Name);
                    r.Tip = _T("Open {0}", abs, "Tool tip of a file of the web resource listing (opens it, in its viewer when there is one).{0} is the url");
                    r.KindText = _TF("End point", "Kind of an item of the web resource listing: a dynamic end point of an unknown kind");
                    break;
            }
            r.Target = r.NewTab && this.Embedded ? "_blank" : "_self";
            r.Date = dateOf(it.LastModified);
            it.SwInfo = r;
            return r;
        }

        IconOf(it, big) {
            const img = el("img" + (big ? ".sw-fb-bigicon" : ""), { alt: "", attrs: { "aria-hidden": "true", loading: "lazy", draggable: "false" } });
            img.src = this.Info(it).Img;
            return img;
        }

        Picture(it) {
            const r = this.Info(it);
            if (r.Kind === "image" && (it.Size === null || it.Size === undefined || it.Size < 3 * 1024 * 1024)) {
                const img = el("img.sw-fb-thumb", { alt: "", attrs: { loading: "lazy", draggable: "false" } });
                img.addEventListener("error", () => img.replaceWith(this.IconOf(it, true)), { once: true });
                if (Sw.FadeSrc)
                    Sw.FadeSrc(img);
                img.src = r.Url;
                return img;
            }
            return this.IconOf(it, true);
        }

        // ---------------------------------------------------------- columns and filters

        Columns() {
            const t = this;
            return [
                {
                    Key: "Size", Text: _TF("Size", "Column head of the web resource listing: the size of a file"), W: 5.5, End: true, Phone: true, DescFirst: true,
                    Title: _TF("The size of the file", "Tool tip of the size column of the web resource listing"),
                    Value: it => it.Type === T.File && typeof it.Size === "number" ? it.Size : null,
                    Render: it => {
                        if (it.Type !== T.File)
                            return null;
                        if (typeof it.Size !== "number")
                            return el("span.sw-fb-dim", { text: "-", title: _TF("The size is not known: the file is probably made when it is requested", "Tool tip of an unknown size in the web resource listing") });
                        return el("span", { text: Sw.Format.Bytes(it.Size), title: _T("{0} bytes", Sw.Format.Number(it.Size), "Tool tip of a size in the web resource listing.{0} is the exact number of bytes") });
                    },
                },
                {
                    Key: "Type", Text: _TF("Type", "Column head of the web resource listing: the kind of an item (a file extension, folder, API ...)"), W: 5,
                    Title: _TF("The file extension, or the kind of the item", "Tool tip of the type column of the web resource listing"),
                    Value: it => it.Type === T.File ? "~" + t.Info(it).Ext : String(it.Type),
                    Render: it => el("span", { text: t.Info(it).KindText, title: it.Mime || null }),
                },
                {
                    Key: "Time", Text: _TF("Modified", "Column head of the web resource listing: when the item was last changed"), W: 10, DescFirst: true,
                    Value: it => { const d = t.Info(it).Date; return d ? d.getTime() : null; },
                    //  (the format locale of the settings menu, like the data tables: Sw.Format.TimeStamp)
                    Render: it => t.Info(it).Date ? FB().Time(it.LastModified) : null,
                },
                {
                    Key: "Auth", Text: _TF("Access", "Column head of the web resource listing: who can open the item (anyone, signed in users, roles)"), W: 6,
                    Value: it => { const k = tokensOf(it); return k === null ? "" : "~" + k.join(","); },
                    Render: it => it.Type === T.Folder ? null : authNode(it),
                },
                {
                    Key: "Client", Text: _TF("Client cache", "Column head of the web resource listing: how long browsers may keep the item"), W: 6.75, DescFirst: true,
                    Title: _TF("How long browsers keep the data", "Tool tip of the client cache column of the web resource listing"),
                    Value: it => it.ClientCacheDuration > 0 ? it.ClientCacheDuration : null,
                    Render: it => it.Type === T.Folder ? null : el("span", { text: cacheText(it.ClientCacheDuration) || "-", class: it.ClientCacheDuration > 0 ? null : "sw-fb-dim", title: cacheTitle(it.ClientCacheDuration) }),
                },
                {
                    Key: "Server", Text: _TF("Server cache", "Column head of the web resource listing: how long the server keeps a made answer"), W: 6.75, DescFirst: true,
                    Title: _TF("How long the service keeps the data it made", "Tool tip of the server cache column of the web resource listing"),
                    Value: it => it.RequestCacheDuration > 0 ? it.RequestCacheDuration : null,
                    Render: it => it.Type === T.Folder ? null : el("span", {
                        text: (cacheText(it.RequestCacheDuration) || "-") + (it.PerSession && it.RequestCacheDuration > 0 ? " *" : ""),
                        class: it.RequestCacheDuration > 0 ? null : "sw-fb-dim",
                        title: cacheTitle(it.RequestCacheDuration) + (it.PerSession && it.RequestCacheDuration > 0 ? "\n" + _TF("* One cached answer per session", "Tool tip of a server cache duration that is kept per session") : ""),
                    }),
                },
                {
                    Key: "Comp", Text: _TF("Compression", "Column head of the web resource listing: the on the fly compression of the answer"), W: 8, Hidden: true,
                    Value: it => it.CompPreference || null,
                    Render: it => {
                        if (!it.CompPreference)
                            return null;
                        const wd = el("div");
                        it.CompPreference.split(",").map(x => x.trim()).filter(Boolean).forEach(m => {
                            const kv = m.split(":");
                            wd.append(el("span.sw-tag", { text: kv[0], title: _T("{1} quality using {0} compression", kv[0], kv[1] || "", "Tool tip of a compression method of a web resource.{0} is the method, ex: Brotli.{1} the quality, ex: Fast") }));
                        });
                        return wd;
                    },
                },
                {
                    Key: "Stored", Text: _TF("Stored", "Column head of the web resource listing: the compression the file is stored with"), W: 5, Hidden: true,
                    Title: _TF("The compression the file is stored with (if any)", "Tool tip of the stored column of the web resource listing"),
                    Value: it => it.PreCompressed || null,
                    Render: it => it.PreCompressed || null,
                },
            ];
        }

        Filters(items) {
            const kind = v => it => (v === "api" ? it.Type !== T.Folder && it.Type !== T.File : it.Type === v);
            const access = v => it => {
                const k = tokensOf(it);
                return v === "open" ? k === null : (v === "signedin" ? !!k && !k.length : !!k && k.length > 0);
            };
            return [
                {
                    Key: "type", Title: _TF("Kind", "Heading of the kind group of the filter menu of the web resource listing"),
                    Items: [
                        { Value: "1", Text: _TF("Folders", "Filter of the web resource listing: only folders"), Icon: "folder", Test: kind(T.Folder) },
                        { Value: "2", Text: _TF("Files", "Filter of the web resource listing: only files"), Icon: "file", Test: kind(T.File) },
                        { Value: "api", Text: _TF("APIs and end points", "Filter of the web resource listing: only APIs and other end points"), Icon: "braces", Test: kind("api") },
                    ],
                },
                FB().KindFilter(it => it.Type === T.File ? this.Info(it).Kind : null),
                {
                    Key: "access", Title: _TF("Access", "Heading of the access group of the filter menu of the web resource listing"),
                    Items: [
                        { Value: "open", Text: _TF("Anyone", "Filter of the web resource listing: items everyone can open"), Icon: "globe", Test: it => it.Type !== T.Folder && access("open")(it) },
                        { Value: "signedin", Text: _TF("Signed in users", "Filter of the web resource listing: items any signed in user can open"), Icon: "user", Test: it => it.Type !== T.Folder && access("signedin")(it) },
                        { Value: "role", Text: _TF("Needs a role", "Filter of the web resource listing: items that need a role"), Icon: "lock", Test: it => it.Type !== T.Folder && access("role")(it) },
                    ],
                },
            ];
        }

        // ---------------------------------------------------------- actions

        Open(it) {
            const r = this.Info(it);
            if (r.View)
                Sw.Page.View(r.Url, r.Target);
            else
                Sw.Page.Navigate(r.Url, r.Target);
        }

        /** Open a file in its registered editor (Api/GetExtensionEditor; a new tab: the listing stays). */
        Edit(it) {
            return Sw.Page.Edit(this.Info(it).Url, "_blank");
        }

        /**
         * The tool tip of a row / tile: what the item is (name, kind, size, modified, access, location).
         * @param {object} it The item.
         * @returns {string}
         */
        Tip(it) {
            const r = this.Info(it);
            const lines = [it.Name, r.KindText + (it.Mime ? " (" + it.Mime + ")" : "")];
            if (it.Type === T.File && typeof it.Size === "number")
                lines.push(_T("Size: {0}", Sw.Format.Bytes(it.Size), "Line of the tool tip of an item of the web resource listing.{0} is the size, ex: 12 KB"));
            if (r.Date)
                lines.push(_T("Modified: {0}", FB().TimeStamp(it.LastModified)[1], "Line of the tool tip of an item of the web resource listing.{0} is when it was last changed"));
            if (it.Type !== T.Folder)
                lines.push(_T("Access: {0}", accessText(it), "Line of the tool tip of an item of the web resource listing.{0} is who can open it, ex: Anyone"));
            if (it.Location)
                lines.push(_T("Location: {0}", it.Location, "Line of the tool tip of an item of the web resource listing.{0} is where it comes from (a disc folder, a resource, a handler)"));
            return lines.join("\n");
        }

        Menu(it, selected, ctx) {
            const r = this.Info(it);
            const out = [{ Title: it.Name }];
            if (ctx.Narrow)
                out.push({ Text: _TF("Preview", "Menu item of the web resource listing: shows the item in a dialog"), Icon: "eye", OnClick: () => ctx.Preview() });
            switch (it.Type) {
                case T.Folder:
                    out.push(
                        { Text: _TF("Explore", "Menu item of the web resource listing: lists the content of the folder"), Icon: "folder", OnClick: () => Sw.Page.Navigate(r.Url, "_self") },
                        { Text: _TF("Explore in a new tab", "Menu item of the web resource listing: lists the content of the folder in a new tab"), Icon: "external", OnClick: () => Sw.Page.Navigate(r.Url, "_blank") },
                        { Text: _TF("Open the folder", "Menu item of the web resource listing: opens the folder itself (its index page) in a new tab"), Icon: "open", OnClick: () => Sw.Page.Navigate(r.Folder, "_blank") });
                    break;
                case T.File:
                    out.push(
                        { Text: _TF("View", "Menu item of the web resource listing: shows the file in its viewer (or the file itself)"), Icon: "eye", OnClick: () => Sw.Page.View(r.Url, r.Target) },
                        { Text: _TF("Open the file", "Menu item of the web resource listing: opens the raw file in a new tab"), Icon: "external", OnClick: () => Sw.Page.Navigate(r.Url, "_blank") },
                        { Text: _TF("Download", "Menu item of the web resource listing: downloads the file"), Icon: "download", OnClick: () => Sw.Net.Download(r.Abs, it.Name) });
                    if (FB().KnowsEditor(r.Ext))
                        out.push({ Text: _TF("Edit", "Menu item of the web resource listing: opens the file in its registered editor (in a new tab)"), Icon: "edit", OnClick: () => this.Edit(it) });
                    break;
                case T.Api:
                    out.push(
                        { Text: _TF("Explore the API", "Menu item of the web resource listing: opens the API explorer of the API"), Icon: "braces", OnClick: () => Sw.Page.Navigate(r.Url, "_self") },
                        { Text: _TF("Explore the API in a new tab", "Menu item of the web resource listing: opens the API explorer of the API in a new tab"), Icon: "external", OnClick: () => Sw.Page.Navigate(r.Url, "_blank") });
                    break;
                default:
                    out.push({ Text: _TF("Open in a new tab", "Menu item of the web resource listing: opens the end point in a new tab"), Icon: "external", OnClick: () => Sw.Page.Navigate(r.Url, "_blank") });
                    break;
            }
            out.push("-", { Text: _TF("Copy link", "Menu item of the web resource listing: copies the address of the item"), Icon: "copy", OnClick: () => Sw.Clipboard.Copy(it.Type === T.Folder ? r.Abs + "/" : r.Abs, { What: _TF("link", "What Copy link copies") }) });
            if (it.Location)
                out.push({ Text: _TF("Copy location", "Menu item of the web resource listing: copies where the item comes from (a disc folder, a resource, a handler)"), Icon: "copy", Title: it.Location, OnClick: () => Sw.Clipboard.Copy(it.Location, { What: _TF("location", "What Copy location copies") }) });
            return out;
        }

        // ---------------------------------------------------------- preview

        Facts(it) {
            const r = this.Info(it);
            const items = [
                { Label: _TF("Kind", "Label of the kind of the previewed item of the web resource listing"), Value: r.KindText + (it.Mime ? " (" + it.Mime + ")" : "") },
            ];
            if (it.Type === T.File)
                items.push({ Label: _TF("Size", "Label of the size of the previewed file of the web resource listing"), Value: typeof it.Size === "number" ? Sw.Format.Bytes(it.Size) + " (" + _T("{0} bytes", Sw.Format.Number(it.Size), "Tool tip of a size in the web resource listing.{0} is the exact number of bytes") + ")" : "-" });
            if (r.Date)
                items.push({ Label: _TF("Modified", "Label of when the previewed item of the web resource listing was last changed"), Value: FB().TimeStamp(it.LastModified)[1] });
            if (it.Method && it.Type !== T.File && it.Type !== T.Folder)
                items.push({ Label: _TF("Method", "Label of the http method of the previewed end point of the web resource listing"), Value: it.Method, Mono: true });
            if (it.Type !== T.Folder) {
                items.push({ Label: _TF("Access", "Label of who can open the previewed item of the web resource listing"), Value: accessText(it) });
                items.push({ Label: _TF("Client cache", "Label of the client cache duration of the previewed item of the web resource listing"), Value: cacheText(it.ClientCacheDuration) || "-", Title: cacheTitle(it.ClientCacheDuration) });
                items.push({
                    Label: _TF("Server cache", "Label of the server cache duration of the previewed item of the web resource listing"),
                    Value: (cacheText(it.RequestCacheDuration) || "-") + (it.PerSession && it.RequestCacheDuration > 0 ? " (" + _TF("per session", "A server cache that keeps one answer per session") + ")" : ""),
                    Title: cacheTitle(it.RequestCacheDuration),
                });
                if (it.CompPreference)
                    items.push({ Label: _TF("Compression", "Label of the on the fly compression of the previewed item of the web resource listing"), Value: it.CompPreference });
                if (it.PreCompressed)
                    items.push({ Label: _TF("Stored", "Label of the stored compression of the previewed file of the web resource listing"), Value: it.PreCompressed });
            }
            items.push({ Label: _TF("Address", "Label of the url of the previewed item of the web resource listing"), Value: it.Type === T.Folder ? r.Abs + "/" : r.Abs, Copy: true, Mono: true });
            if (it.Location)
                items.push({ Label: _TF("Location", "Label of where the previewed item of the web resource listing comes from (a disc folder, a resource, a handler)"), Value: it.Location, Copy: true, Mono: true });
            return Sw.Facts({ Card: false, Items: items, Label: _TF("Facts", "Accessible name of the facts of the previewed item of the web resource listing") }).E;
        }

        Preview(it) {
            const r = this.Info(it);
            const b = (text, icon, fn, title) => new Sw.Button({ Text: text, Icon: icon, Small: true, Title: title || null, OnClick: fn }).E;
            const acts = el("div.sw-fb-pv-actions");
            let show = null;
            switch (it.Type) {
                case T.Folder:
                    acts.append(b(_TF("Explore", "Button of the preview panel of the web resource listing: lists the content of the folder"), "folder", () => Sw.Page.Navigate(r.Url, "_self")));
                    show = this.FolderPreview(it);
                    break;
                case T.File:
                    acts.append(
                        b(_TF("View", "Button of the preview panel of the web resource listing: shows the file in its viewer"), "eye", () => Sw.Page.View(r.Url, r.Target)),
                        b(_TF("Download", "Button of the preview panel of the web resource listing: downloads the file"), "download", () => Sw.Net.Download(r.Abs, it.Name)));
                    FB().HasEditor(r.Ext).then(ok => {
                        if (ok)
                            acts.append(b(_TF("Edit", "Button of the preview panel of the web resource listing: opens the file in its registered editor"), "edit", () => this.Edit(it), _TF("Open the file in its editor, in a new tab", "Tool tip of the edit button of the preview panel of the web resource listing")));
                    });
                    show = FB().FilePreview({ Url: r.Url, Name: it.Name, Mime: it.Mime, Ext: r.Ext, Size: it.Size, Viewer: true, Icon: this.IconOf(it, true) });
                    break;
                case T.Api:
                    acts.append(b(_TF("Explore the API", "Button of the preview panel of the web resource listing: opens the API explorer of the API"), "braces", () => Sw.Page.Navigate(r.Url, "_self")));
                    break;
                default:
                    acts.append(b(_TF("Open in a new tab", "Button of the preview panel of the web resource listing: opens the end point in a new tab"), "external", () => Sw.Page.Navigate(r.Url, "_blank")));
                    break;
            }
            return [show, acts, this.Facts(it)];
        }

        /** The content of a folder (read from its explore page). */
        FolderPreview(it) {
            const r = this.Info(it);
            const box = el("div.ex-pv-folder", null, Sw.StateView({ Kind: "loading", Small: true, Lines: 4 }).E);
            loadFolder(r.Url).then(d => {
                const items = (d && d.Items) || [];
                const nf = items.filter(x => x.Type === T.Folder).length;
                const nfile = items.filter(x => x.Type === T.File).length;
                const head = el("h4.sw-fb-pv-sub", {
                    text: items.length
                        ? _T("{0} items: {1} folders, {2} files, {3} other", Sw.Format.Number(items.length), Sw.Format.Number(nf), Sw.Format.Number(nfile), Sw.Format.Number(items.length - nf - nfile), "Summary of the content of a folder in the preview of the web resource listing.{0} all items, {1} folders, {2} files, {3} APIs and other end points")
                        : _TF("The folder is empty", "The preview of an empty folder of the web resource listing"),
                });
                const sorted = items.slice().sort((a, b) => ((a.Type === T.Folder ? 0 : 1) - (b.Type === T.Folder ? 0 : 1)) || a.Name.localeCompare(b.Name, undefined, { numeric: true, sensitivity: "base" }));
                const max = 40;
                const list = el("ul.sw-fb-pv-list", null, ...sorted.slice(0, max).map(x => {
                    const ico = el("img", { alt: "", attrs: { "aria-hidden": "true", loading: "lazy" } });
                    const ext = fileExt(x.Name);
                    ico.src = x.Type === T.Folder ? ((x.Location || "").startsWith("[Folder]") ? this.Data.FolderIcon : this.Data.VirtualFolderIcon) : (x.Type === T.File ? this.Data.ExtIconBase + (ext || "bin") + ".svg" : this.Data.ApiIcon);
                    const name = x.Type === T.Folder
                        ? Sw.Cells.CreateLink(urlName(it.Name) + "/" + urlName(x.Name) + this.Data.FolderSuffix + this.Query, x.Name, "_self", _T("Explore the folder {0}", this.Data.BaseUrl + it.Name + "/" + x.Name, "Tool tip of a folder of the web resource listing.{0} is the url of the folder"))
                        : el("span", { text: x.Name, title: x.Name });
                    return el("li", null, ico, name);
                }));
                const more = sorted.length > max ? el("p.sw-fb-pv-many", { text: _T("and {0} more", Sw.Format.Number(sorted.length - max), "Under the first items of a folder in the preview of the web resource listing.{0} is the number of items not listed") }) : null;
                box.replaceChildren(head, list, more || "");
            }, e => {
                box.replaceChildren(Sw.StateView({ Kind: "error", Small: true, Title: _TF("Can't read the folder", "Title of the preview of a folder of the web resource listing when its content could not be loaded"), Text: Sw.ErrorMessage ? Sw.ErrorMessage(e) : String(e) }).E);
            });
            return box;
        }

        // ---------------------------------------------------------- navigation bar

        /** The explore page of the folder `depth` levels up ("" = this one) and the folder's relative url. */
        Rel(depth) {
            return depth > 0 ? "../".repeat(depth) : "";
        }

        BuildNav() {
            const t = this;
            const parts = t.Parts;
            const n = parts.length;
            const root = _TF("Root", "Name of the web root in the folder path of the web resource listing");
            const nav = el("nav.ex-nav", { attrs: { "aria-label": _TF("Folder path", "Accessible name of the bar with the folders of the explored path") } });
            const upName = n > 1 ? parts[n - 2] : root;
            const up = new Sw.Button({
                Icon: "up", Kind: "ghost", Small: true, Class: "ex-up",
                AriaLabel: _TF("Up", "Accessible name of the button of the web resource listing that goes to the parent folder"),
                Title: n ? _T("Go up to {0} (Alt+Up)", upName, "Tool tip of the up button of the web resource listing.{0} is the parent folder") : null,
                Disabled: n ? false : _TF("This is the root folder", "Why the up button of the web resource listing is disabled"),
                OnClick: () => t.Up(),
            });
            const ol = el("ol.ex-crumbs");
            for (let i = 0; i <= n; ++i) {
                const depth = n - i;
                const name = i === 0 ? root : parts[i - 1];
                const li = el("li.ex-crumb");
                if (depth === 0)
                    li.append(el("span.ex-here", { text: name, title: name, attrs: { "aria-current": "page" } }, i === 0 ? Sw.Icon("home") : null));
                else {
                    const a = Sw.Cells.CreateLink(t.Rel(depth) + t.Explore + t.Query, name, "_self", _T("Explore the folder {0}", name, "Tool tip of a folder of the folder path of the web resource listing.{0} is the folder"), false, { Class: "ex-link" });
                    if (i === 0)
                        a.prepend(Sw.Icon("home"));
                    li.append(a);
                }
                li.append(t.SubMenu(depth, name));
                ol.append(li);
            }
            nav.append(up.E, ol);
            //  The end of a long path stays in view (the start scrolls away)
            requestAnimationFrame(() => { ol.scrollLeft = ol.scrollWidth; });
            return nav;
        }

        /**
         * The › after a folder of the path: a menu of its sub folders.
         * @param {number} depth The folder (levels up from this one).
         * @param {string} name Its name.
         * @returns {HTMLElement}
         */
        SubMenu(depth, name) {
            const t = this;
            const b = new Sw.Button({
                Icon: "right", Kind: "ghost", Small: true, Class: "ex-sep",
                AriaLabel: _T("Folders in {0}", name, "Accessible name of the menu button after a folder of the folder path of the web resource listing.{0} is the folder"),
                Title: _T("Jump to a folder in {0}", name, "Tool tip of the menu button after a folder of the folder path of the web resource listing.{0} is the folder"),
                OnClick: async () => {
                    let items;
                    if (depth === 0)
                        items = t.Items;
                    else
                        items = ((await loadFolder(t.Rel(depth) + t.Explore + t.Query)) || {}).Items || [];
                    const subs = items.filter(x => x.Type === T.Folder).sort((x, y) => x.Name.localeCompare(y.Name, undefined, { numeric: true, sensitivity: "base" }));
                    //  The folder of the path that is open below this one is checked
                    const open = depth > 0 ? t.Parts[t.Parts.length - depth] : null;
                    const menu = subs.length
                        ? [{ Title: name }, ...subs.map(x => ({
                            Text: x.Name, Icon: "folder", Radio: true, Checked: x.Name === open,
                            OnClick: () => Sw.Page.Navigate(t.Rel(depth) + urlName(x.Name) + t.Data.FolderSuffix + t.Query, "_self"),
                        }))]
                        : [{ Title: name }, { Text: _TF("No folders", "Menu item of the folder path of the web resource listing when a folder has no sub folders"), Disabled: true }];
                    Sw.Menu.Show(b.E, menu, { Label: _T("Folders in {0}", name, "Accessible name of the menu button after a folder of the folder path of the web resource listing.{0} is the folder") });
                },
            });
            b.E.setAttribute("aria-haspopup", "menu");
            return b.E;
        }

        Up() {
            if (this.Parts.length)
                Sw.Page.Navigate(this.Rel(1) + this.Explore + this.Query, "_self");
        }

        // ---------------------------------------------------------- the page

        Build() {
            const t = this;
            const n = t.Items.length;
            const docTitle = document.title;
            const path = "/" + t.Parts.join("/") + (t.Parts.length ? "/" : "");
            const page = Sw.PageLayout({
                Type: "dash", Class: "ex-page",
                Title: _TF("Explore", "Title of the web resource listing page (the files, folders and APIs of a web folder)"),
                Description: _T("The files, folders and APIs in {0}", path, "One line description of the web resource listing page.{0} is the path of the folder, ex: /Api/"),
                Actions: [new Sw.Button({
                    Text: _TF("Open the folder", "Button in the header of the web resource listing: opens the folder itself (its index page) in a new tab"), Icon: "external",
                    Title: _T("Open {0} in a new tab", t.Data.BaseUrl, "Tool tip of the open folder button of the web resource listing.{0} is the url of the folder"),
                    OnClick: () => Sw.Page.Navigate("./" + t.Query, "_blank"),
                })],
            });
            if (docTitle && !(typeof Sw.MenuTitle === "function" && Sw.MenuTitle()))
                document.title = docTitle;
            //  Which file types have an editor (one lookup per extension, cached): the menus show Edit for them
            new Set(t.Items.filter(x => x.Type === T.File).map(x => t.Info(x).Ext).filter(Boolean)).forEach(x => FB().HasEditor(x));
            const fb = Sw.FileBrowser({
                StateKey: "SysWeaver.Explore", Label: _TF("Folder content", "Accessible name of the list of the web resource listing"), Class: "ex-browser",
                Nav: t.BuildNav(), FitPage: true,
                Items: () => t.Items,
                Key: it => it.Type + ":" + it.Name,
                Name: it => it.Name,
                IsFolder: it => it.Type === T.Folder,
                Link: it => { const r = t.Info(it); return { Url: r.Url, Target: r.Target, Title: r.Tip, View: r.View }; },
                Icon: (it, big) => t.IconOf(it, big),
                Picture: it => t.Picture(it),
                Tip: it => t.Tip(it),
                Flags: it => it.Type !== T.Folder && tokensOf(it) ? [el("span.sw-fb-flag", { title: accessText(it), attrs: { role: "img", "aria-label": accessText(it) } }, Sw.Icon("lock"))] : [],
                Meta: it => it.Type === T.File ? (typeof it.Size === "number" ? Sw.Format.Bytes(it.Size) : "-") : t.Info(it).KindText,
                Columns: () => t.Columns(),
                Sort: [{ Key: "Name", Desc: false }],
                Filters: (m, items) => t.Filters(items),
                Menu: (it, sel, ctx) => t.Menu(it, sel, ctx),
                Open: it => t.Open(it),
                Preview: it => t.Preview(it),
                PreviewBadge: it => it.Type === T.Folder ? null : Sw.Badge({ Text: t.Info(it).KindText }),
                OnUp: t.Parts.length ? () => t.Up() : null,
                Empty: () => ({ Icon: "folder", Title: _TF("This folder is empty", "Title of the empty state of the web resource listing of a folder without items") }),
            });
            page.Add(Sw.Grid({ Content: [fb], Label: _TF("Folder content", "Accessible name of the list of the web resource listing") }));
            //  Alt+click on a link copies its address (Ctrl / Shift + click keep the browser's new tab / window)
            if (Sw.Clipboard.AltClickLinks)
                Sw.Clipboard.AltClickLinks(fb.E);
            fb.Show();
        }
    }

    /**
     * Page entry point of the srcData template (`<body data-sw-main="exploreMain()">`): the ExploreData is the json of its
     * `<script type="text/plain" id="swExploreData">` block (no inline script). Permanent global.
     */
    window.exploreMain = function () {
        const e = document.getElementById("swExploreData");
        Build(JSON.parse(e ? e.textContent : "null"));
    };

    /**
     * Build the page of a folder. Permanent global.
     * @param {object} data The ExploreData of the current folder.
     */
    window.Build = function (data) {
        const done = Sw.Page.Loading ? Sw.Page.Loading() : () => { };
        try {
            new Explore(data).Build();
        }
        catch (e) {
            console.error(e);
            Sw.Fail(Sw.ErrorMessage(e), true);
        }
        finally {
            done();
        }
    };
})();
