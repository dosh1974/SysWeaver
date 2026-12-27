/**
 * @file create.js - the Create page (create.html, entry `comfyCreateMain`): create images, videos, music, speech, sounds and 3D models with
 * the ComfyUI workflows of the service.
 * Classic script loaded with `<script defer>` after ../sw/core.js, ../sw/ui.js and createForm.js; started from `<body data-sw-main>`.
 *
 * A Design v2 fill page. Wide: the settings beside the result and the history, with movable bars between them (Sw.Split), every part scrolls
 * by itself. Narrow (WideQuery): one column that scrolls, with a bar below the result that changes its height. Every part can be collapsed;
 * the others get its room.
 *  - the settings: the selected workflow (a button that opens the workflow dialog: filter, type, sort), the form of the workflow
 *    (createForm.js), in its Advanced part the server when there are several (Automatic: the service selects one), and Create (Ctrl+Enter);
 *  - the result: the extension viewer of the created file (Api/GetExtensionViewerFormat, ex: the media viewer), or the file type icon
 *    when the type has no viewer, with download, full screen and new tab;
 *  - the history, all workflows together (at most MaxHistory): selecting an entry selects its workflow, fills in its settings and shows
 *    its result. When the server no longer has the file of an entry (State.Kept) it can be created again.
 *
 * The creations belong to the server (ComfyUiCreateService): it runs them one at a time, keeps their files in memory for a while and, when it
 * has a store for the users, the settings and the stats of what was completed. The page follows them (Follow: GetJobs waits for the next
 * change), so it can be left or refreshed at any time and then shows the same again. An entry and its creation have the same id, made here.
 *
 * Server: Api/comfyui/create/ GetWorkflows, GetServers, Start, Stop, GetJobs, GetFile, GetHistory and ClearHistory (ComfyUiCreateService). A random seed
 * is chosen here, so the history knows the seed that was used.
 * Storage: `SysWeaver.ComfyCreate.Workflow` = the selected workflow, `SysWeaver.ComfyCreate.Values` = the last settings per task type
 * (without files), `SysWeaver.ComfyCreate.Server` = the index of the selected server, `SysWeaver.ComfyCreate.Sort` = the order of the workflows, `SysWeaver.ComfyCreate.SettingsWidth`,
 * `.ResultShare` and `.ResultHeight` = the places of the bars; the collapsed parts are kept by Sw.Card. In the session storage:
 * `SysWeaver.ComfyCreate.Shown` = the id of the shown entry. The reference files of the form and of the entries are in the indexed database
 * `SysWeaver.ComfyCreate` (see files).
 *
 * Globals defined: `comfyCreateMain`.
 */

(() => {
    "use strict";

    const Sw = window.Sw;
    const el = Sw.el;

    /** The url of the api's of the page */
    const Api = "../Api/comfyui/create/";

    /** The most entries of the history */
    const MaxHistory = 50;

    const WorkflowKey = "SysWeaver.ComfyCreate.Workflow";
    const ValuesKey = "SysWeaver.ComfyCreate.Values";
    const SortKey = "SysWeaver.ComfyCreate.Sort";

    const ServerKey = "SysWeaver.ComfyCreate.Server";
    const ShownKey = "SysWeaver.ComfyCreate.Shown";

    /** The states of a history entry (Done and later: finished; Kept: completed, but only its settings and stats are kept) */
    const State = { Waiting: 0, Running: 1, Done: 2, Failed: 3, Kept: 4 };

    /** The window that has room for the settings beside the result */
    const WideQuery = "(min-width: 1000px) and (min-height: 420px)";

    /** The states of the server (ComfyCreateStates) */
    const ServerState = { Waiting: 0, Running: 1, Done: 2, Failed: 3, Stopped: 4 };

    /** How often the state of the servers is read in ms */
    const ServerCheckMs = 30000;

    /** The dirty key of what is being sent (Sw.Page.SetDirty) */
    const DirtyKey = "comfyCreate";

    /**
     * The reference files in the browser (an indexed database), so a refresh keeps them: `<user>|form|<task type>` = the files of the form,
     * `<user>|job|<id>` = the files of a history entry. A value is `{ Time, Files }` (Files: `{ Name, Mime, Blob }` or null for an empty slot).
     * Nothing here throws: without a database (ex: a private window) the files are only in memory.
     */
    const files = {
        /** The files of other users are removed after this many ms */
        MaxAge: 7 * 24 * 60 * 60 * 1000,

        /** @type {?Promise<IDBDatabase>} The open database */
        Db: null,

        /** The start of the keys of the user, null before it's known */
        User: null,

        /**
         * Run a request in a transaction.
         * @param {string} mode - "readonly" or "readwrite".
         * @param {function(IDBObjectStore): IDBRequest} act - Makes the request.
         * @returns {Promise<*>} The result, undefined when it failed.
         */
        async Run(mode, act) {
            try {
                files.Db ??= new Promise((ok, fail) => {
                    const r = indexedDB.open("SysWeaver.ComfyCreate", 1);
                    r.onupgradeneeded = () => r.result.createObjectStore("Files");
                    r.onsuccess = () => ok(r.result);
                    r.onerror = () => fail(r.error);
                });
                const db = await files.Db;
                return await new Promise((ok, fail) => {
                    const t = db.transaction("Files", mode);
                    const r = act(t.objectStore("Files"));
                    t.oncomplete = () => ok(r.result);
                    t.onerror = t.onabort = () => fail(t.error);
                });
            }
            catch {
                //  (no database, or it's full)
                return undefined;
            }
        },

        /**
         * Keep files, or forget them.
         * @param {string} key - "form|<task type>" or "job|<id>".
         * @param {?object[]} list - The files, nothing is kept when there are none.
         * @returns {Promise<void>}
         */
        async Set(key, list) {
            if (files.User === null)
                return;
            key = files.User + key;
            await files.Run("readwrite", s => (list || []).some(Boolean) ? s.put({ Time: Date.now(), Files: list }, key) : s.delete(key));
        },

        /**
         * Get all files of the user and remove what is of no use.
         * @param {string} user - Identifies the user.
         * @param {function(string): boolean} isUsed - If the entry with an id exists.
         * @returns {Promise<Map<string, object[]>>} The files by key.
         */
        async Load(user, isUsed) {
            files.User = user + "|";
            const found = new Map();
            for (const key of await files.Run("readonly", s => s.getAllKeys()) || []) {
                const mine = key.startsWith(files.User);
                const name = mine ? key.slice(files.User.length) : "";
                const value = await files.Run("readonly", s => s.get(key));
                if (!value || (mine ? name.startsWith("job|") && !isUsed(name.slice(4)) : Date.now() - value.Time > files.MaxAge))
                    await files.Run("readwrite", s => s.delete(key));
                else if (mine)
                    found.set(name, value.Files);
            }
            return found;
        },
    };

    /** @returns {string} A new id (random, also without a secure connection). */
    const newId = () => [...crypto.getRandomValues(new Uint8Array(16))].map(x => x.toString(16).padStart(2, "0")).join("");

    /** @returns {string} The url of the created file of an entry. */
    const fileUrl = entry => Api + "GetFile?" + encodeURIComponent(JSON.stringify(entry.Id));

    /**
     * Read a json value from the local storage.
     * @param {string} key - The key.
     * @returns {object} The object, empty when there is none.
     */
    function stored(key) {
        try {
            return JSON.parse(Sw.Storage.Local.Get(key, "{}")) || {};
        }
        catch {
            return {};
        }
    }

    /** @returns {string} The lower case extension of a file name, "" without one. */
    const extOf = name => (/\.([a-z0-9]+)$/i.exec(name || "") || ["", ""])[1].toLowerCase();

    /** @returns {string} The url of the file type icon of an extension. */
    const extIcon = ext => Sw.Url.Root + "icons/ext/" + encodeURIComponent(ext || "blank") + ".svg";

    /** @type {Map<string, Promise<?string>>} The viewer url formats by extension */
    const viewers = new Map();

    /**
     * The url of the registered viewer of a created file.
     * @param {object} entry - A finished history entry.
     * @returns {Promise<?string>} The absolute url, null when the type has no viewer.
     */
    async function viewerOf(entry) {
        const ext = extOf(entry.FileName);
        if (!ext)
            return null;
        if (!viewers.has(ext))
            viewers.set(ext, Sw.Net.Send(Sw.Url.Root + "Api/GetExtensionViewerFormat", ext, { NoNavigate: true, Detached: true }).then(f => f || null, () => {
                //  Ask again next time (ex: a lost connection), the file type icon is shown until then
                viewers.delete(ext);
                return null;
            }));
        const format = await viewers.get(ext);
        if (!format)
            return null;
        //  (the viewers find the type by the extension: the name goes after the blob url; `n` is the name to show and to download as)
        const name = encodeURIComponent(entry.FileName);
        const url = format.split("{0}").join(encodeURIComponent(entry.Url + "#" + name));
        const full = url + (url.includes("?") ? "&" : "?") + "n=" + name;
        return Sw.Url.IsAbsolute(full) ? full : Sw.Url.Root + full;
    }

    /**
     * The name of a workflow for people: the model, else the workflow name.
     * @param {object} w - The ComfyCreateWorkflow.
     * @returns {string} The text.
     */
    const titleOf = w => w.Model || w.Name;

    /**
     * What a workflow can do, in a few words: "Up to 2048 × 2048", "Up to 20 s".
     * @param {object} w - The ComfyCreateWorkflow.
     * @returns {string} The text, "" when nothing is known.
     */
    function capsText(w) {
        const c = w.Caps || {};
        const parts = [];
        if (c.MaxWidth > 0 && c.MaxHeight > 0)
            parts.push(c.MaxWidth + " × " + c.MaxHeight);
        if (c.MaxDuration > 0)
            parts.push(comfyCreateClock(c.MaxDuration));
        return parts.length ? _T("Up to {0}", parts.join(", "), "The largest size and the longest duration of what an AI workflow makes.{0} is ex: '1920 × 1920, 0:20'") : "";
    }

    /**
     * The dialog where the workflow is selected.
     * @param {object[]} workflows - All workflows.
     * @param {string} current - The name of the selected one.
     * @returns {Promise<?object>} The chosen workflow, null when the dialog was closed.
     */
    async function pickWorkflow(workflows, current) {
        const order = stored(SortKey);
        let sort = order.By || "Type";
        let down = !!order.Down;
        let type = "";
        const typeOf = w => comfyCreateTypes.Of(w);
        const compare = (a, b) => String(a).localeCompare(String(b), undefined, { sensitivity: "base", numeric: true });
        const typeIndex = w => comfyCreateTypes.List().indexOf(typeOf(w));
        const sorts = {
            Type: (a, b) => typeIndex(a) - typeIndex(b),
            Name: (a, b) => compare(titleOf(a), titleOf(b)),
            File: (a, b) => compare(a.Name, b.Name),
            Pixels: (a, b) => ((a.Caps || {}).MaxPixels || 0) - ((b.Caps || {}).MaxPixels || 0),
            Duration: (a, b) => ((a.Caps || {}).MaxDuration || 0) - ((b.Caps || {}).MaxDuration || 0),
        };
        let dialog = null;
        let picked = null;
        const pick = key => {
            picked = workflows.find(w => w.Name === key) || null;
            dialog.Close(true);
        };
        const list = Sw.SelectList({
            Label: _TF("Workflows", "Accessible name of the list of AI workflows"), Class: "comfy-create-workflows",
            Empty: { Icon: "search", Title: _TF("No workflow matches", "Title of the empty list of AI workflows"), Text: _TF("Change the text or the type", "Text of the empty list of AI workflows") },
            Render: item => item.Row, OnOpen: item => pick(item.Key),
        });
        //  A click chooses, also the selected row (the arrow keys only move, Enter chooses)
        list.ListE.addEventListener("click", ev => {
            const row = ev.target.closest("li[data-key]");
            if (row && Sw.IsPureEvent(ev))
                pick(row.dataset.key);
        });
        const row = w => [
            el("span.comfy-create-typeicon", { attrs: { "aria-hidden": "true" } }, Sw.Icon(typeOf(w).Icon)),
            el("span.sw-selectlist-text", null,
                el("span.sw-selectlist-title", null, titleOf(w), w.IsDefault ? Sw.Badge({ Text: _TF("Default", "Badge of the AI workflow that is used when none is selected"), Kind: "accent" }) : null),
                el("span.sw-selectlist-sub", { text: w.Name })),
            el("span.comfy-create-rowmeta", null, el("span", { text: typeOf(w).Name }), el("span", { text: capsText(w) })),
        ];
        /** The keys of the listed rows */
        let listed = null;
        const update = () => {
            const words = filter.Get().toLowerCase().split(/\s+/).filter(Boolean);
            const shown = workflows.filter(w => {
                if (type && typeOf(w).Key !== type)
                    return false;
                const text = [w.Name, w.Model, typeOf(w).Name, w.Caps && w.Caps.Notes].join(" ").toLowerCase();
                return words.every(x => text.includes(x));
            });
            shown.sort((a, b) => (down ? -1 : 1) * sorts[sort](a, b) || sorts.Type(a, b) || sorts.Name(a, b) || sorts.File(a, b));
            //  New rows only for another list: the text box also reports its change when a press on a row takes the focus from it, and that
            //  press needs its row for the click
            const keys = shown.map(w => w.Name).join("\n");
            if (keys === listed)
                return;
            listed = keys;
            list.SetItems(shown.map(w => ({ Key: w.Name, Text: titleOf(w), Row: row(w) })));
        };
        const filter = new Sw.TextBox({
            Type: "search", Icon: "search", Clear: true, AriaLabel: _TF("Filter the workflows", "Accessible name of the text box that filters the AI workflows"),
            Placeholder: _TF("Filter", "Placeholder of a text box that filters a list"), OnInput: update, OnChange: update,
        });
        filter.Input.addEventListener("keydown", ev => {
            if (ev.key === "ArrowDown") {
                ev.preventDefault();
                list.Focus();
            }
            else if (ev.key === "Enter" && list.Items.length === 1)
                pick(list.Items[0].Key);
        });
        const present = new Set(workflows.map(w => typeOf(w).Key));
        const types = new Sw.Select({
            AriaLabel: _TF("Type", "Accessible name of the choice of the kind of AI workflows to list"), Value: "",
            Items: [{ Value: "", Text: _TF("All types", "The choice that lists all kinds of AI workflows") }, ...comfyCreateTypes.List().filter(x => present.has(x.Key)).map(x => ({ Value: x.Key, Text: x.Name, Icon: x.Icon }))],
            OnChange: v => {
                type = v;
                update();
            },
        });
        const save = () => {
            Sw.Storage.Local.Set(SortKey, JSON.stringify({ By: sort, Down: down }));
            update();
        };
        if (!sorts[sort])
            sort = "Type";
        const sorting = new Sw.Select({
            AriaLabel: _TF("Sort by", "Accessible name of the choice of the order of the AI workflows"), Value: sort,
            Items: [
                { Value: "Type", Text: _TF("Sort by type", "An order of the list of AI workflows") }, { Value: "Name", Text: _TF("Sort by model", "An order of the list of AI workflows") },
                { Value: "File", Text: _TF("Sort by workflow name", "An order of the list of AI workflows") }, { Value: "Pixels", Text: _TF("Sort by largest image", "An order of the list of AI workflows") },
                { Value: "Duration", Text: _TF("Sort by longest duration", "An order of the list of AI workflows") },
            ],
            OnChange: v => {
                sort = v;
                save();
            },
        });
        const direction = new Sw.Button({
            Icon: down ? "down" : "up", Kind: "ghost", Pressable: true, Pressed: down, Title: _TF("Reverse the order", "Tool tip of the button that reverses the order of a list"),
            OnClick: () => {
                down = !down;
                direction.SetIcon(down ? "down" : "up");
                save();
            },
        });
        update();
        list.Set(current, true);
        const content = el("div.comfy-create-picker", null, el("div.comfy-create-pickbar", null, filter.E, types.E, el("div.comfy-create-sorting", null, sorting.E, direction.E)), list.E);
        dialog = Sw.Dialog.Open({
            Id: "comfyCreateWorkflow", Title: _TF("Select a workflow", "Title of the dialog where an AI workflow is selected"), Icon: "list", Class: "comfy-create-pickdialog",
            Content: content, Grow: list.E, AutoDirty: false,
            OnShow: () => {
                const r = list.Row(current);
                if (r)
                    r.scrollIntoView({ block: "center" });
            },
        });
        await dialog.Result;
        return picked;
    }

    /**
     * The page.
     */
    class CreatePage {
        /**
         * @param {Element} main - The page element.
         * @param {object[]} workflows - The workflows (ComfyCreateWorkflow).
         * @param {object[]} servers - The servers (ComfyCreateServer).
         * @param {object} history - The creations of the user (ComfyCreateHistory).
         * @param {Map<string, object[]>} kept - The reference files of the form and the entries (files.Load).
         */
        constructor(main, workflows, servers, history, kept) {
            const t = this;
            t.Workflows = workflows;
            /** @type {object[]} The history, the newest first */
            t.History = [];
            /** The server keeps the settings and the stats of what is completed */
            t.Keeps = history.Keeps;
            /** The version of the creations that is shown (ComfyCreateHistory.Version) */
            t.Version = 0;
            /** @type {?object} The entry that is shown */
            t.Entry = null;
            t.Kept = kept;
            /** @type {Object<string, object>} The last settings per task type (in memory with the files) */
            t.Values = stored(ValuesKey);
            for (const [key, list] of kept)
                if (key.startsWith("form|"))
                    (t.Values[key.slice(5)] ??= {}).Files = list;
            const page = Sw.PageLayout({
                Main: main, Type: "fill", Compact: true, Title: _TF("Create", "Title of the page where a user creates images, videos, sounds and more with an AI"),
                Description: _TF("Create images, videos, music, speech, sounds and 3D models", "Description of the page where a user creates media with an AI"),
            });
            t.BuildSettings();
            t.SetServers(servers);
            t.BuildResult();
            t.BuildHistory();
            t.Rows = new Sw.Split({
                A: t.Result.E, B: t.HistoryCard.E, Vertical: true, Size: 0.7, Min: 140, Key: "SysWeaver.ComfyCreate.ResultShare",
                Label: _TF("Height of the result", "Accessible name of the bar that changes the height of the file that an AI created"),
            });
            t.Columns = new Sw.Split({
                A: t.Settings.E, B: t.Rows.E, Size: 0.3, Min: 300, Key: "SysWeaver.ComfyCreate.SettingsWidth",
                Label: _TF("Width of the settings", "Accessible name of the bar between the settings and the result of an AI page"),
            });
            t.Columns.E.classList.add("sw-fill", "comfy-create-columns");
            page.Add(t.Columns.E);
            const wide = window.matchMedia(WideQuery);
            const layout = () => {
                main.classList.toggle("is-wide", wide.matches);
                t.Arrange();
            };
            wide.addEventListener("change", layout);
            layout();
            const saved = Sw.Storage.Local.Get(WorkflowKey, "");
            t.SetWorkflow(t.Find(saved) || workflows.find(w => comfyCreateTypes.Of(w).Key === "TextToImage" && w.IsDefault) || workflows.find(w => comfyCreateTypes.Of(w).Key === "TextToImage") || workflows[0]);
            t.Merge(history);
            const shown = Sw.Storage.Session.Get(ShownKey, "");
            t.Show(t.History.find(x => x.Id === shown) || t.History.find(x => x.State < State.Done) || null);
            t.UpdateHistory();
            t.Follow();
            Sw.Keys.Add("Mod+Enter", () => t.CreateButton.Click(), { InInputs: true, Title: _TF("Create", "Name of a keyboard shortcut: create with the AI") });
            document.addEventListener("paste", ev => {
                const file = ev.clipboardData && [...ev.clipboardData.files].find(f => f.type.startsWith("image/"));
                if (file && t.Form.Paste(file))
                    ev.preventDefault();
            });
            setInterval(() => t.Tick(), 1000);
            setInterval(() => document.hidden || t.UpdateServers(), ServerCheckMs);
            window.addEventListener("pagehide", () => t.StoreValues());
            //  (another window may have created something)
            document.addEventListener("visibilitychange", () => {
                if (document.hidden)
                    return;
                t.Refresh();
                t.UpdateServers();
            });
        }

        /** Give the room of the collapsed parts to the others (the bars are only between open parts). */
        Arrange() {
            const t = this;
            //  (a card restores its collapsed state while the page is built)
            if (!t.Columns)
                return;
            const fit = (split, a, b) => {
                split.Apply();
                split.Bar.hidden = a || b;
                if (a)
                    split.A.style.flex = "none";
                if (b)
                    split.B.style.flex = "none";
            };
            fit(t.Columns, t.Settings.IsCollapsed(), false);
            fit(t.Rows, t.Result.IsCollapsed(), t.HistoryCard.IsCollapsed());
        }

        /**
         * Update the history with the creations of the server.
         * @param {object} r - The answer (ComfyCreateHistory).
         * @param {boolean} [part] - Only some of the creations: the others didn't end.
         */
        Merge(r, part) {
            const t = this;
            //  The clock of the server may differ
            const skew = Date.now() - new Date(r.Now);
            const changed = [];
            //  (the oldest first: a new one goes on top)
            for (const x of [...r.Items].reverse()) {
                let entry = t.History.find(e => e.Id === x.Id);
                if (!entry) {
                    //  (a workflow that the service no longer has can't be selected)
                    const workflow = t.Find(x.Request.Workflow);
                    if (!workflow)
                        continue;
                    const { Workflow, Files, Seed, Id, ...rest } = x.Request;
                    const values = Object.fromEntries(Object.entries(rest).filter(([, v]) => v !== null));
                    const list = t.Kept.get("job|" + x.Id);
                    if (list)
                        values.Files = list;
                    entry = { Key: x.Id, Id: x.Id, Workflow: workflow, Values: values, State: null, Seed: workflow.Parameters.includes("Seed") && Seed >= 0 ? Seed : null, FileNames: x.ReferenceNames || [] };
                    t.History.unshift(entry);
                }
                const state = x.State === ServerState.Stopped ? State.Failed : (x.State === ServerState.Done && !x.HasFile && !entry.Url ? State.Kept : x.State);
                entry.Start = x.State === ServerState.Waiting ? null : new Date(+new Date(x.Start) + skew);
                if (entry.State === state)
                    continue;
                const old = entry.State;
                entry.State = state;
                entry.Ms = x.Ms;
                entry.FileName = x.FileName;
                entry.Mime = (x.Mime || "").split(";")[0];
                entry.Size = x.Size;
                entry.Stopped = x.State === ServerState.Stopped;
                entry.Error = entry.Stopped ? _TF("You stopped it.", "Why nothing was created: the user stopped the AI") : x.Error;
                if (entry.Seed !== null && x.Request.Seed >= 0)
                    entry.Seed = x.Request.Seed;
                if (state === State.Done && old !== null)
                    Sw.Page.Announce(_T("Ready: {0}", entry.FileName, "Read to screen readers when an AI has created a file.{0} is the file name"));
                changed.push(entry);
            }
            if (!part) {
                t.Version = r.Version;
                const ids = new Set(r.Items.map(x => x.Id));
                for (const e of t.History) {
                    //  (an answer from before the entry was sent doesn't have it)
                    if (e.State >= State.Done || e.Sending || ids.has(e.Id) || r.Version < (e.Since || 0))
                        continue;
                    e.State = State.Failed;
                    e.Error = _TF("The service was restarted.", "Why nothing was created: the service stopped while the AI worked");
                    changed.push(e);
                }
            }
            t.Trim();
            if (!changed.length || !t.List)
                return;
            t.UpdateHistory();
            if (changed.includes(t.Entry))
                t.Show(t.Entry);
        }

        /** Drop the oldest finished entries when there are too many. */
        Trim() {
            const t = this;
            while (t.History.length > MaxHistory) {
                const i = t.History.findLastIndex(x => x.State >= State.Done);
                if (i < 0)
                    break;
                t.Free(t.History.splice(i, 1)[0]);
            }
        }

        /** Get the creations of the server once. */
        async Refresh() {
            const t = this;
            try {
                t.Merge(await Sw.Net.Read(Api + "GetJobs", 0, { Reload: true, NoNavigate: true, Detached: true }));
                t.Follow();
            }
            /* SwWeb:allow ux-fbk-5 (nobody asked for it: the page shows what it has) */
            catch {
                //  Tried again when the page is shown the next time
            }
        }

        /** Follow the creations of the server while something waits or runs: every answer is the next change (or nothing new after a while). */
        async Follow() {
            const t = this;
            if (t.Following)
                return;
            t.Following = true;
            let failed = 0;
            while (t.History.some(x => x.State < State.Done && !x.Sending)) {
                try {
                    t.Merge(await Sw.Net.Read(Api + "GetJobs", t.Version, { Reload: true, NoNavigate: true, Detached: true }));
                    failed = 0;
                }
                /* SwWeb:allow ux-fbk-5 (a lost connection is shown by the app, the work continues on the server) */
                catch {
                    ++failed;
                    await new Promise(ok => setTimeout(ok, Math.min(15000, 500 * 2 ** failed)));
                }
            }
            t.Following = false;
        }

        /** @returns {?object} The workflow with a name. */
        Find(name) {
            return this.Workflows.find(w => w.Name === name) || null;
        }

        /** The settings card: the workflow, its form and Create. */
        BuildSettings() {
            const t = this;
            t.WorkflowIcon = el("span.comfy-create-typeicon", { attrs: { "aria-hidden": "true" } });
            t.WorkflowTitle = el("span.comfy-create-wftitle");
            t.WorkflowSub = el("span.comfy-create-wfsub");
            t.WorkflowButton = new Sw.Button({
                Class: "comfy-create-workflow", Title: _TF("Select another workflow", "Tool tip of the button that opens the list of AI workflows"),
                OnClick: async () => {
                    const w = await pickWorkflow(t.Workflows, t.Workflow.Name);
                    if (w && w !== t.Workflow)
                        t.SetWorkflow(w);
                },
            });
            t.WorkflowButton.E.replaceChildren(t.WorkflowIcon, el("span.comfy-create-wftext", null, t.WorkflowTitle, t.WorkflowSub), Sw.Icon("down"));
            t.WorkflowButton.E.setAttribute("aria-haspopup", "dialog");
            t.Notes = el("p.comfy-create-notes.sw-selectable");
            t.FormHost = el("div.comfy-create-formhost");
            t.CreateButton = new Sw.Button({
                Text: _TF("Create", "Text of the button that creates an image, video, sound ... with an AI"), Icon: "sparkle", Kind: "primary", Block: true, Shortcut: "Mod+Enter",
                Title: _TF("Create with these settings", "Tool tip of the button that creates an image, video, sound ... with an AI"), OnClick: () => t.Create(),
            });
            t.ServerSelect = new Sw.Select({
                Label: _TF("Server", "Label of the choice of the computer that an AI runs on"), Value: 0, Items: [],
                Title: _TF("Where it's created", "Tool tip of the choice of the computer that an AI runs on"), OnChange: v => {
                    Sw.Storage.Local.Set(ServerKey, String(v));
                    t.Form.Changed(true);
                },
            });
            const reset = new Sw.Button({
                Icon: "reset", Kind: "ghost", Small: true, Title: _TF("Reset the settings of this workflow", "Tool tip of the button that sets the settings of an AI workflow back to their defaults"),
                OnClick: () => {
                    const text = t.Form.Get();
                    //  The texts and files are the user's work: only the settings go back
                    t.ServerSelect.Set(0);
                    t.SetForm({ Prompt: text.Prompt, Lyrics: text.Lyrics, Files: text.Files });
                    t.SaveValues(t.Form.Get());
                },
            });
            t.Settings = Sw.Card({ Title: _TF("Settings", "Title of the card with the settings of what an AI creates"), Tools: [reset], Body: [t.WorkflowButton.E, t.Notes, t.FormHost], Class: "comfy-create-settings", Collapsible: true, StateKey: "Settings", OnCollapse: () => t.Arrange() });
            t.Settings.E.append(el("div.comfy-create-submit", null, t.CreateButton.E));
        }

        /** @param {object[]} servers - The servers to choose from (ComfyCreateServer), with less than two there is no choice. */
        SetServers(servers) {
            const t = this;
            const known = JSON.stringify(servers);
            if (known === t.Servers)
                return;
            t.Servers = known;
            t.ServerSelect.E.hidden = servers.length < 2;
            const saved = t.ServerSelect.Get() || +Sw.Storage.Local.Get(ServerKey, "0");
            t.ServerSelect.SetOptions([
                { Value: 0, Label: _TF("Automatic", "The choice that lets the service select the computer that an AI runs on"), Hint: _TF("Selected for you", "Hint of the choice that lets the service select the computer that an AI runs on") },
                ...servers.map(x => ({
                    Value: x.Index, Label: x.Name || _T("Server {0}", x.Index, "The name of a computer that an AI runs on.{0} is its number, ex: 2"), Disabled: !x.IsOnline,
                    Hint: x.IsOnline ? null : _TF("Not available now", "Hint of a computer that an AI can't run on, ex: it's turned off"),
                })),
            ], servers.some(x => x.Index === saved) ? saved : 0);
            if (t.Form)
                t.Form.Changed(true);
        }

        /** Read the state of the servers, when there is a choice. */
        async UpdateServers() {
            const t = this;
            if (t.ServerSelect.E.hidden)
                return;
            try {
                t.SetServers(await Sw.Net.Get(Api + "GetServers", { Reload: true, NoNavigate: true, Detached: true }));
            }
            /* SwWeb:allow ux-fbk-5 (nobody asked for it: the last known state stays, another server is used when the selected one is gone) */
            catch {
                //  Read again later
            }
        }

        /** The result card: the viewer and what was used. */
        BuildResult() {
            const t = this;
            const tool = (icon, title, act) => new Sw.Button({ Icon: icon, Kind: "ghost", Small: true, Title: title, OnClick: act });
            t.Tools = [
                new Sw.Button({
                    Text: _TF("Download", "Text of the button that saves a created file"), Icon: "download", Small: true, Title: _TF("Save the file", "Tool tip of the button that saves a created file"),
                    OnClick: () => Sw.Net.Download(t.Entry.Url, t.Entry.FileName),
                }),
                tool("fullscreen", _TF("Full screen", "Tool tip of the button that shows a created file in full screen"), () => Sw.FullScreen.Toggle(t.View)),
                tool("external", _TF("Open in a new tab", "Tool tip of the button that opens a created file in a new browser tab"), async () => Sw.Page.Navigate(await viewerOf(t.Entry) || t.Entry.Url, "_blank")),
            ];
            t.ViewBody = el("div.comfy-create-viewbody");
            const exit = new Sw.Button({ Icon: "fullscreenExit", Class: "comfy-create-exit", Title: _TF("Leave full screen", "Tool tip of the button that leaves the full screen view of a created file"), OnClick: () => Sw.FullScreen.Exit() });
            t.View = el("div.comfy-create-view", null, t.ViewBody, exit.E);
            t.Details = el("div.comfy-create-details");
            const resizer = comfyCreateResizer({
                Host: t.View, Target: t.View, Name: "--comfy-create-view-height", Key: "SysWeaver.ComfyCreate.ResultHeight", Min: 160,
                Label: _TF("Height of the result", "Accessible name of the bar that changes the height of the file that an AI created"),
            });
            t.Result = Sw.Card({ Title: _TF("Result", "Title of the card with the file that an AI created"), Tools: t.Tools, Flush: true, Body: [t.View, resizer, t.Details], Class: "comfy-create-result", Collapsible: true, StateKey: "Result", OnCollapse: () => t.Arrange() });
        }

        /** The history card. */
        BuildHistory() {
            const t = this;
            t.List = Sw.SelectList({
                Label: _TF("History", "Accessible name of the list of files that an AI created on this page"), Class: "comfy-create-history", Render: item => item.Row,
                Empty: { Icon: "history", Title: _TF("Nothing created yet", "Title of the empty history of an AI page"), Text: t.Keeps ? _TF("What you create is listed here", "Text of the empty history of an AI page") : _TF("Results are kept here for a while", "Text of the empty history of an AI page") },
                OnSelect: (key, items, how) => {
                    if (how === "key")
                        t.Select(items[0].Entry);
                },
            });
            //  A click also restores the settings of the shown entry (they may have been changed since)
            t.List.ListE.addEventListener("click", ev => {
                const row = ev.target.closest("li[data-key]");
                const item = row && Sw.IsPureEvent(ev) ? t.List.Item(row.dataset.key) : null;
                if (item)
                    t.Select(item.Entry);
            });
            t.ClearButton = new Sw.Button({
                Icon: "trash", Kind: "ghost", Small: true, Title: _TF("Remove all finished results", "Tool tip of the button that clears the history of an AI page"),
                OnClick: async () => {
                    const n = t.History.filter(x => x.State >= State.Done).length;
                    if (!await Sw.Dialog.Confirm(_TF("Clear the history?", "Title of the question before the history of an AI page is cleared"),
                        _T("The {0} finished results are removed from this page. Download those you want to keep first.", n, "Text of the question before the history of an AI page is cleared.{0} is the number of results"),
                        _TF("Clear", "Text of the button that clears the history of an AI page"), { Danger: true }))
                        return;
                    await Sw.Net.Get(Api + "ClearHistory");
                    t.History.filter(x => x.State >= State.Done).forEach(x => t.Free(x));
                    t.History = t.History.filter(x => x.State < State.Done);
                    if (t.Entry && t.Entry.State >= State.Done)
                        t.Show(null);
                    t.UpdateHistory();
                },
            });
            t.HistoryCard = Sw.Card({ Title: _TF("History", "Title of the card with everything that an AI created on this page"), Tools: [t.ClearButton], Flush: true, Body: t.List.E, Class: "comfy-create-historycard", Collapsible: true, StateKey: "History", OnCollapse: () => t.Arrange() });
            t.UpdateHistory();
        }

        /**
         * Select a workflow and show its form (with the last settings of its task type).
         * @param {object} w - The workflow.
         * @param {object} [values] - The settings to use instead.
         */
        SetWorkflow(w, values) {
            const t = this;
            t.Workflow = w;
            Sw.Storage.Local.Set(WorkflowKey, w.Name);
            const type = comfyCreateTypes.Of(w);
            t.WorkflowIcon.replaceChildren(Sw.Icon(type.Icon));
            t.WorkflowTitle.textContent = titleOf(w);
            t.WorkflowSub.textContent = type.Name + " · " + w.Name;
            const notes = w.Caps && w.Caps.Notes;
            t.Notes.textContent = notes || "";
            t.Notes.hidden = !notes;
            t.SetForm(values || t.Fit(w, t.Values[type.Key] || {}));
        }

        /**
         * The settings of another workflow of the same type, without what this workflow can't do.
         * @param {object} w - The workflow.
         * @param {object} values - The settings.
         * @returns {object} The settings that fit.
         */
        Fit(w, values) {
            const v = Object.assign({}, values);
            //  What was made for another workflow (its size, steps, avoid text ...) doesn't fit this one: only the texts and files are kept
            if (v.Workflow !== w.Name)
                for (const k of Object.keys(v))
                    if (!["Prompt", "Lyrics", "Voice", "Files"].includes(k))
                        delete v[k];
            return v;
        }

        /** @param {object} values - The settings to show in a new form. */
        SetForm(values) {
            const t = this;
            if (t.Form)
                t.Form.Dispose();
            t.Form = new ComfyCreateForm(t.Workflow, values, {
                OnChange: v => t.SaveValues(v),
                Server: t.ServerSelect,
                LastSeed: () => t.Entry && t.Entry.Workflow === t.Workflow ? t.Entry.Seed : null,
            });
            t.FormHost.replaceChildren(t.Form.E);
        }

        /** @param {object} v - The settings: remembered for the task type. */
        SaveValues(v) {
            const t = this;
            const type = comfyCreateTypes.Of(t.Workflow).Key;
            const old = (t.Values[type] || {}).Files || [];
            const list = v.Files || [];
            t.Values[type] = Object.assign({}, v, { Workflow: t.Workflow.Name });
            if (old.length !== list.length || list.some((f, i) => f !== old[i]))
                files.Set("form|" + type, list);
            clearTimeout(t.SaveTimer);
            t.SaveTimer = setTimeout(() => t.StoreValues(), 400);
        }

        /** Write the settings to the local storage (the files are in the database). */
        StoreValues() {
            clearTimeout(this.SaveTimer);
            Sw.Storage.Local.Set(ValuesKey, JSON.stringify(this.Values, (k, x) => k === "Files" ? undefined : x));
        }

        /**
         * Create with the settings of the form: a new history entry, the server runs it when the ones before it are done.
         * @param {?number} [seed] - The seed to use instead of the one of the form.
         */
        Create(seed) {
            const t = this;
            if (!t.Form.Validate()) {
                //  Show what is wrong
                if (t.Settings.IsCollapsed()) {
                    t.Settings.Collapse(false);
                    t.Form.Validate();
                }
                return;
            }
            const values = t.Form.Get();
            t.SaveValues(values);
            const hasSeed = t.Workflow.Parameters.includes("Seed");
            const id = newId();
            const entry = {
                Key: id, Id: id, Workflow: t.Workflow, Values: values, Server: t.ServerSelect.E.hidden ? 0 : t.ServerSelect.Get(), State: State.Waiting, Sending: true, Start: null, Ms: 0,
                FileNames: (values.Files || []).filter(Boolean).map(f => f.Name),
                Seed: hasSeed ? (seed ?? (values.Seed >= 0 ? values.Seed : 1 + Math.floor(Math.random() * (ComfyCreateForm.MaxSeed - 1)))) : null,
            };
            t.History.unshift(entry);
            files.Set("job|" + id, values.Files);
            t.Trim();
            t.Show(entry);
            t.UpdateHistory();
            //  In the order they were asked for
            t.Sent = (t.Sent || Promise.resolve()).then(() => t.Send(entry));
            //  On a phone the result is below the form
            if (t.Result.E.getBoundingClientRect().top > window.innerHeight * 0.6)
                t.Result.E.scrollIntoView({ block: "start", behavior: window.matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth" });
        }

        /**
         * Send an entry to the server, that runs it.
         * @param {object} entry - The new entry.
         */
        async Send(entry) {
            const t = this;
            if (entry.State !== State.Waiting)
                return;
            Sw.Page.SetDirty(DirtyKey, _TF("What you asked for is still being sent.", "Text of the question before a page is left while the settings and files for an AI are sent"), { Work: true });
            try {
                const { Files, ...request } = entry.Values;
                request.Id = entry.Id;
                request.Workflow = entry.Workflow.Name;
                request.ServerIndex = entry.Server;
                if (entry.Seed !== null)
                    request.Seed = entry.Seed;
                //  Empty texts are the choice of the workflow; an emptied negative prompt is sent when there is one to replace
                for (const k of ["Lyrics", "Voice", ...(entry.Workflow.NegativePrompt ? [] : ["NegativePrompt"])])
                    if (!request[k])
                        delete request[k];
                if (Files)
                    request.Files = await Promise.all(Files.filter(Boolean).map(async f => ({ Name: f.Name, Mime: f.Mime, Data: await Sw.Util.ToBase64Async(f.Blob) })));
                //  (Detached: the work of the history, not of the Create button that is ready for the next one. The id makes it safe to repeat.)
                const r = await Sw.Net.Send(Api + "Start", request, { Post: true, Reload: true, NoNavigate: true, Detached: true, Retry: 2 });
                entry.Sending = false;
                entry.Since = r.Version;
                if (entry.State === State.Waiting)
                    t.Merge(r, true);
                else
                    //  Stopped while it was sent
                    await t.StopOnServer(entry);
            }
            /* SwWeb:allow ux-fbk-5 (the error is shown in the result card and the history) */
            catch (e) {
                entry.Sending = false;
                if (entry.State === State.Waiting) {
                    entry.State = State.Failed;
                    entry.Error = Sw.ErrorMessage(e);
                    t.Changed(entry);
                }
            }
            Sw.Page.SetDirty(DirtyKey, null);
            t.Follow();
        }

        /** @param {object} entry - A waiting or running entry to stop. */
        async Stop(entry) {
            const t = this;
            if (!entry.Sending) {
                //  The server says when it has stopped (Follow)
                await t.StopOnServer(entry);
                return;
            }
            entry.State = State.Failed;
            entry.Stopped = true;
            entry.Error = _TF("You stopped it.", "Why nothing was created: the user stopped the AI");
            t.Changed(entry);
        }

        /** @param {object} entry - An entry that the server should stop. */
        async StopOnServer(entry) {
            await Sw.Net.Send(Api + "Stop", entry.Id, { Post: true, NoNavigate: true });
        }

        /** @param {object} entry - An entry whose state changed: update its row and, when it's shown, the result. */
        Changed(entry) {
            this.UpdateHistory();
            if (this.Entry === entry)
                this.Show(entry);
        }

        /** @param {object} entry - A dropped entry: free its files. */
        Free(entry) {
            if (entry.Url)
                URL.revokeObjectURL(entry.Url);
            files.Set("job|" + entry.Id, null);
        }

        /** @param {object} entry - The entry to select: its workflow, its settings and its result. */
        Select(entry) {
            const t = this;
            t.SetWorkflow(entry.Workflow, entry.Values);
            t.SaveValues(entry.Values);
            if (t.Entry !== entry)
                t.Show(entry);
            t.List.Set(entry.Key, true);
        }

        /**
         * Show an entry in the result card.
         * @param {?object} entry - The entry, null for the empty state.
         */
        async Show(entry) {
            const t = this;
            t.Entry = entry;
            Sw.Storage.Session.Set(ShownKey, entry ? entry.Id : "");
            const done = !!entry && entry.State === State.Done;
            t.Tools.forEach(b => {
                b.E.hidden = !done || !entry.Url;
            });
            const facts = done || !!entry && entry.State === State.Kept;
            t.Details.replaceChildren(...(facts ? [t.Facts(entry)] : []));
            t.Details.hidden = !facts;
            //  A button of the replaced state had the focus (Stop, Try again): the new state gets it
            const focused = t.ViewBody.contains(document.activeElement);
            t.Elapsed = null;
            if (done && !entry.Url) {
                t.ViewBody.replaceChildren(el("div.comfy-create-working", null, new Sw.Spinner().E));
                if (await t.LoadFile(entry) && t.Entry === entry)
                    t.Show(entry);
                return;
            }
            if (done) {
                const viewer = await viewerOf(entry);
                if (t.Entry !== entry)
                    return;
                if (!viewer) {
                    t.ViewBody.replaceChildren(el("div.comfy-create-noviewer", null, el("img", { alt: "", src: extIcon(extOf(entry.FileName)) }), el("span.sw-selectable", { text: entry.FileName })));
                    return;
                }
                const frame = Sw.CreateIFrame();
                frame.title = _T("Preview of {0}", entry.FileName, "Accessible name of the frame that shows a created file.{0} is the file name");
                frame.allow = "fullscreen; autoplay";
                frame.src = viewer;
                t.ViewBody.replaceChildren(frame);
                return;
            }
            let view;
            if (!entry)
                view = Sw.StateView({ Kind: "empty", Icon: "sparkle", Title: _TF("Your result shows here", "Title of the empty result of an AI page"), Text: _TF("Describe what you want and press Create", "Text of the empty result of an AI page") }).E;
            else if (entry.State === State.Kept)
                view = Sw.StateView({
                    Kind: "empty", Icon: "history", Title: _TF("The file isn't kept", "Title of the result of an AI page for something whose file is no longer on the server"),
                    Text: entry.FileNames.length && !entry.Values.Files ? _T("The file was removed, the settings are kept. Choose the files again to create it: {0}", entry.FileNames.join(", "), "Text of the result of an AI page for something that was created from files on an earlier visit.{0} is the names of the files")
                        : _TF("The file was removed, the settings are kept. The same settings and seed give the same result.", "Text of the result of an AI page for something that was created on an earlier visit"),
                    Actions: [new Sw.Button({ Text: _TF("Create again", "Text of the button that creates something again that was created on an earlier visit"), Icon: "refresh", Title: _TF("Create with the same settings and seed", "Tool tip of the button that creates something again that was created on an earlier visit"), OnClick: () => t.Again(entry) })],
                }).E;
            else if (entry.State === State.Failed)
                view = Sw.StateView({
                    Kind: entry.Stopped ? "empty" : "error", Icon: entry.Stopped ? "stop" : "warning", Title: entry.Stopped ? _TF("Stopped", "Title of the result of an AI page when the user stopped it") : _TF("It couldn't be created", "Title of the result of an AI page when it failed"),
                    Text: entry.Error, Actions: [new Sw.Button({ Text: _TF("Try again", "Text of the button that creates again with the same settings"), Icon: "refresh", OnClick: () => t.Again(entry) })],
                }).E;
            else {
                t.Elapsed = el("div.comfy-create-elapsed", { attrs: { role: "timer" } });
                view = el("div.comfy-create-working", null, new Sw.Spinner().E,
                    el("div.comfy-create-workingtitle", { text: entry.State === State.Running ? _TF("Creating", "Shown while an AI creates a file") : _TF("Waiting for the one before it", "Shown while an AI job waits for the one before it") }), t.Elapsed,
                    new Sw.Button({ Text: _TF("Stop", "Text of the button that stops an AI job"), Icon: "stop", Title: _TF("Don't wait for this result", "Tool tip of the button that stops an AI job"), OnClick: () => t.Stop(entry) }).E);
            }
            t.ViewBody.replaceChildren(view);
            if (focused)
                Sw.Focus.Show(view);
            t.Tick();
        }

        /**
         * Get the created file of a finished entry from the server.
         * @param {object} entry - The entry, its state changes when there is no file.
         * @returns {Promise<boolean>} True when it has its file.
         */
        async LoadFile(entry) {
            const t = this;
            //  (shown twice while it loads: one request)
            entry.Loading ??= Sw.Net.Get(fileUrl(entry), { Blob: true, NoNavigate: true, Detached: true });
            try {
                const blob = await entry.Loading;
                entry.Url ||= URL.createObjectURL(blob);
                return true;
            }
            /* SwWeb:allow ux-fbk-5 (the result card shows it) */
            catch (e) {
                if (e && e.Status === 404) {
                    entry.State = State.Kept;
                    t.Changed(entry);
                }
                else if (t.Entry === entry)
                    //  (ex: a lost connection, the file is still there)
                    t.ViewBody.replaceChildren(Sw.StateView({
                        Kind: "error", Icon: "warning", Title: _TF("The file couldn't be loaded", "Title of the result of an AI page when the created file couldn't be loaded from the server"),
                        Text: Sw.ErrorMessage(e), Actions: [new Sw.Button({ Text: _TF("Load again", "Text of the button that loads a created file again"), Icon: "refresh", OnClick: () => t.Show(entry) })],
                    }).E);
                return false;
            }
            finally {
                entry.Loading = null;
            }
        }

        /** @param {object} entry - A failed or a kept entry to create again (a kept one with its seed: the same result). */
        Again(entry) {
            const t = this;
            //  (the files of a kept entry are gone: those that the user has chosen again are in the form)
            const chosen = t.Workflow === entry.Workflow && (t.Form.Get().Files || []).some(Boolean);
            if (entry.State === State.Failed || !entry.FileNames.length || entry.Values.Files || !chosen)
                t.Select(entry);
            t.Create(entry.State === State.Kept ? entry.Seed : null);
        }

        /**
         * What was used for a result.
         * @param {object} entry - The finished entry.
         * @returns {Element} The facts.
         */
        Facts(entry) {
            const t = this;
            const facts = [
                { Label: _TF("File", "Label of the name of a created file"), Value: entry.FileName, Title: entry.FileName },
                { Label: _TF("Size", "Label of the size in bytes of a created file"), Value: Sw.Format.Bytes(entry.Size) },
                { Label: _TF("Time", "Label of how long an AI worked on a file"), Value: Sw.Format.DurationMs(entry.Ms) },
                { Label: _TF("Started", "Label of when an AI started to work on a file"), Value: t.StartText(entry), Title: Sw.Format.TimeStamp(entry.Start)[0] },
            ];
            if (entry.Seed !== null)
                facts.push({
                    Label: _TF("Seed", "Label of the random seed of an AI"), Value: String(entry.Seed), Title: _TF("Use this seed for the next one", "Tool tip of the seed of a created file: a click copies it to the settings"),
                    OnClick: () => {
                        if (t.Workflow !== entry.Workflow)
                            t.Select(entry);
                        t.Settings.Collapse(false);
                        t.Form.SeedBox.Set(entry.Seed);
                        t.Form.ShowAdvanced(true);
                    },
                });
            return Sw.Facts({ Items: facts, Card: false }).E;
        }

        /** Show the history (new rows). */
        UpdateHistory() {
            const t = this;
            t.List.SetItems(t.History.map(e => ({ Key: e.Key, Text: t.EntryTitle(e), Entry: e, Row: t.Row(e) })));
            if (t.Entry)
                t.List.Set(t.Entry.Key, true);
            t.ClearButton.E.hidden = !t.History.some(x => x.State >= State.Done);
            t.HistoryCard.SetCount(t.History.length || null);
        }

        /** @returns {string} The first words of what was asked for, else the file or the task. */
        EntryTitle(e) {
            const files = (e.Values.Files || []).filter(Boolean);
            const names = files.length ? files.map(f => f.Name) : e.FileNames || [];
            return (e.Values.Prompt || "").trim() || (names.length ? names.join(", ") : comfyCreateTypes.Of(e.Workflow).Name);
        }

        /**
         * A row of the history.
         * @param {object} e - The entry.
         * @returns {Element[]} The content.
         */
        Row(e) {
            const t = this;
            let picture;
            if (e.State === State.Kept)
                picture = el("img", { alt: "", src: extIcon(extOf(e.FileName)) });
            else if (e.State === State.Done)
                picture = el("img", { alt: "", loading: "lazy", src: e.Mime.startsWith("image/") ? e.Url || fileUrl(e) : extIcon(extOf(e.FileName)), class: e.Mime.startsWith("image/") ? "is-image" : null });
            else if (e.State === State.Running)
                picture = new Sw.Spinner().E;
            else
                picture = Sw.Icon(e.State === State.Waiting ? "clock" : (e.Stopped ? "stop" : "warning"));
            const type = comfyCreateTypes.Of(e.Workflow);
            return [
                el("span.comfy-create-thumb", { class: e.State === State.Failed && !e.Stopped ? "is-error" : null, attrs: { "aria-hidden": "true" } }, picture),
                el("span.sw-selectlist-text", null, el("span.sw-selectlist-title", { text: t.EntryTitle(e) }), el("span.sw-selectlist-sub", { text: type.Name + " · " + titleOf(e.Workflow) })),
                el("span.comfy-create-rowmeta", null, el("span.comfy-create-rowtime", { text: t.TimeText(e) }), el("span", { text: e.Start ? t.StartText(e) : "" })),
            ];
        }

        /** @returns {string} When an entry started: the time, before today with the date. */
        StartText(e) {
            return e.Start.toDateString() === new Date().toDateString() ? Sw.Format.Time(e.Start, false) : Sw.Format.TimeStamp(e.Start)[1];
        }

        /** @returns {string} How long an entry took (or has run so far), or its state. */
        TimeText(e) {
            if (e.State === State.Waiting)
                return _TF("Waiting", "State of an AI job that waits for the one before it");
            if (e.State === State.Running)
                return comfyCreateClock((Date.now() - e.Start) / 1000);
            if (e.State === State.Failed)
                return e.Stopped ? _TF("Stopped", "State of an AI job that the user stopped") : _TF("Failed", "State of an AI job that failed");
            return Sw.Format.DurationMs(e.Ms);
        }

        /** Every second: the time of the running entry. */
        Tick() {
            const t = this;
            const e = t.History.find(x => x.State === State.Running);
            if (!e)
                return;
            const row = t.List.Row(e.Key);
            const time = row && row.querySelector(".comfy-create-rowtime");
            if (time)
                time.textContent = t.TimeText(e);
            if (t.Elapsed && t.Entry === e)
                t.Elapsed.textContent = t.TimeText(e);
        }
    }

    /**
     * Page entry (create.html).
     * @returns {Promise<void>}
     */
    window.comfyCreateMain = () => Sw.Page.Main(async () => {
        const main = document.querySelector("main.ComfyCreate");
        const [workflows, servers, history] = await Promise.all([Sw.Net.Get(Api + "GetWorkflows"), Sw.Net.Get(Api + "GetServers", { Reload: true }), Sw.Net.Get(Api + "GetHistory", { Reload: true })]);
        if (!workflows || !workflows.length) {
            Sw.PageLayout({ Main: main, Type: "dash", Title: _TF("Create", "Title of the page where a user creates images, videos, sounds and more with an AI") }).Add(Sw.StateView({
                Kind: "empty", Icon: "puzzle", Title: _TF("There are no workflows", "Title of the Create page when the service has no AI workflows"), Text: _TF("The service has no ComfyUI workflows to create with.", "Text of the Create page when the service has no AI workflows"),
            }).E);
            return;
        }
        const ids = new Set(history.Items.map(x => x.Id));
        new CreatePage(main, workflows, servers, history, await files.Load(history.User, id => ids.has(id)));
    });
})();
