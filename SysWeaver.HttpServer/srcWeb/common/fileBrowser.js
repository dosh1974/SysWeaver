/**
 * @file common/fileBrowser.js - Sw.FileBrowser: the one file browser of the framework (a card with a list of files / folders / links), used by
 * the explore listing (`<folder>/explore`, explore/explore.js) and the user's file browser (userStorage/index.html, userStorage.js), so both
 * look and behave the same. Opt-in library: a page includes `../common/fileBrowser.js` and `../common/fileBrowser.css` after the Sw bundles.
 *
 * The card, top to bottom:
 *  - The head: a title (h2) or the page's navigation bar (`Nav`: the explore path bar), and the item count ("12" or "5 of 12" when filtered).
 *  - The tool bar: the modes (`Modes`, ex: Files | Links), the search box (all words must match, updates while typing, "/" focuses it), the
 *    Filter menu (check items in groups: any item of a group, every group; the active filters are removable chips beside it), the Sort menu
 *    (every column, ascending / descending, folders first; works in every view), the views (list, details, large icons) and the preview
 *    panel toggle.
 *  - The selection bar (`Multi` only): the number selected, the page's selection actions, Clear.
 *  - The list (`ul[role=listbox]`, one Tab stop, the active row in aria-activedescendant) and the preview panel beside it (wide cards) or
 *    as a dialog from the item menu (narrow cards, below 760 px of card width). Between the list and the preview a bar (Sw.Split: drag,
 *    arrows, double click / Enter resets) sets their widths. The dialog preview follows the dialog's size (width and height).
 * Dates: FileBrowser.Time / TimeStamp (Sw.Format.TimeStamp: the format locale of the settings menu, like the data tables); the browser
 * writes its rows again on the event "format.locale".
 *
 * Input (UX guide 1.7.0): a click selects (and previews), a double click / Enter opens, the name is a real link (a plain click opens it,
 * Ctrl / middle click a new tab, Alt+click copies its address); a modifier click only moves the focus (INP-2) except Ctrl / Shift in a
 * multi select list (toggle, range); the ⋮ button, a pure right click, a long press, the Menu key and Shift+F10 open the item menu;
 * arrows / Home / End move (Shift extends), Space toggles (Multi), Ctrl+A selects all (Multi), Delete calls `OnDelete`, Alt+Up / Backspace
 * call `OnUp`, typing jumps to the next item whose name starts with the typed text. In the details view the column heads sort (a second
 * click flips the direction) and the column menu at their end shows / hides the optional columns.
 *
 * Remembered (localStorage, `<StateKey>.<name>`): View, Preview, Sort ([{ Key, Desc }], newest key first, at most 3), Cols ({ mode: hidden
 * keys }), FoldersFirst, Mode, Split (the size of the list, a fraction). The search and the filters are kept for the tab (sessionStorage `<StateKey>.Find`), so Back and a reload
 * restore them (SAF-12).
 *
 * Options:
 *  - StateKey (string, required), Label (accessible name of the list), Title (string or fn(mode)), Nav (element: replaces the title),
 *    Span (grid span, default 12), Class.
 *  - Modes [{ Value, Text, Icon }], Mode, OnMode(mode).
 *  - Items(mode) -> the items; Key(it) -> string (unique); Name(it) -> string; Search(it) -> the text searched (default the name);
 *    Link(it) -> { Url, Target, Title, View } | null (the name link; View: open with the registered viewer); IsFolder(it) (folders first);
 *    Icon(it) -> element (24 px); Picture(it) -> element (the large icon / thumbnail, in a 4:3 box); Flags(it) -> nodes after the name;
 *    Meta(it) -> text or node (the right column of the list view); Tip(it) -> the tool tip of a row / tile (what the item is).
 *  - Columns(mode) -> [{ Key, Text, Title, W (width in rem), End (right aligned), Value(it) (sort value; strings sort naturally),
 *    DescFirst, Render(it) -> node | text, Hidden (hidden by default), Fixed (can't be hidden), Phone (kept on narrow cards) }];
 *    the name column is always there (NameText, NameTitle: its head and tool tip).
 *  - Filters(mode, items) -> [{ Key, Title, Items: [{ Value, Text, Icon, Test(it) }] }] (values without items are left out).
 *  - Menu(it, selected items, { Narrow, Preview() }) -> Sw.Menu items; Open(it) (double click, Enter).
 *  - Preview(it) -> nodes (the body under the panel head: icon and name), PreviewBadge(it) -> node, PreviewKey(it) (re-render when it
 *    changes), PreviewMany(items) -> nodes (several selected).
 *  - Empty(mode) -> Sw.StateView options (nothing stored); a search / filter that matches nothing shows "Nothing matches" with "Clear".
 *  - Multi (bool), Selection: { Actions(mode) -> components, Update(items, mode) } (the selection bar),
 *    OnDelete(items), OnUp(), OnSelect(items).
 *
 * Returns { E, Card, List, Show(), Select(keys), Selected(), Mode(), SetMode(mode), FocusSearch(), Refresh() }.
 */
"use strict";

(function () {
    if (window.Sw && window.Sw.FileBrowser)
        return;
    const Sw = window.Sw;
    const el = (spec, o, ...kids) => Sw.el(spec, o, ...kids);

    /** Natural order for names ("file2" before "file10"), case insensitive. */
    const collator = typeof Intl !== "undefined" && Intl.Collator ? new Intl.Collator(undefined, { numeric: true, sensitivity: "base" }) : null;

    /**
     * Compare two sort values: strings naturally, numbers / dates by value, empty values first.
     * @param {*} a Value.
     * @param {*} b Value.
     * @returns {number}
     */
    function cmp(a, b) {
        const ea = a === null || a === undefined || a === "";
        const eb = b === null || b === undefined || b === "";
        if (ea || eb)
            return ea === eb ? 0 : (ea ? -1 : 1);
        if (typeof a === "string" && typeof b === "string")
            return collator ? collator.compare(a, b) : (a.toLowerCase() < b.toLowerCase() ? -1 : (a.toLowerCase() > b.toLowerCase() ? 1 : 0));
        return a < b ? -1 : (a > b ? 1 : 0);
    }

    function load(store, key, def) {
        try {
            const v = store.getItem(key);
            return v === null ? def : JSON.parse(v);
        }
        catch {
            return def;
        }
    }

    function save(store, key, v) {
        try {
            if (v === null || v === undefined)
                store.removeItem(key);
            else
                store.setItem(key, JSON.stringify(v));
        }
        catch {
            //  (private mode, blocked storage: not remembered)
        }
    }

    const local = () => window.localStorage;
    const session = () => window.sessionStorage;

    /** Card width below which the preview is a dialog and the details view keeps only the Phone columns. */
    const NarrowPx = 760;

    let seq = 0;

    /**
     * The file browser card.
     * @param {object} o Options (see the file description).
     * @returns {object} The browser.
     */
    function FileBrowser(o) {
        const K = o.StateKey || "SysWeaver.FileBrowser";
        const id = "sw-fb" + (++seq);
        const multi = !!o.Multi;
        const modes = o.Modes || null;
        const keyOf = it => String(o.Key(it));
        const nameOf = it => String(o.Name(it) || "");
        const searchOf = it => (o.Search ? o.Search(it) : nameOf(it)) || "";

        // -------------------------------------------------------------- state

        let mode = modes ? (modes.some(m => m.Value === load(local(), K + ".Mode", o.Mode)) ? load(local(), K + ".Mode", o.Mode) : (o.Mode || modes[0].Value)) : (o.Mode || "");
        let view = ["list", "details", "icons"].includes(load(local(), K + ".View", o.View || "details")) ? load(local(), K + ".View", o.View || "details") : "details";
        let preview = !!load(local(), K + ".Preview", o.Preview !== false);
        let sort = load(local(), K + ".Sort", null);
        if (sort && !Array.isArray(sort))
            sort = sort.Key ? [{ Key: sort.Key, Desc: !!sort.Desc }] : null;
        if (!sort || !sort.length)
            sort = (o.Sort || [{ Key: "Name", Desc: false }]).slice();
        let hiddenCols = load(local(), K + ".Cols", null) || {};
        let foldersFirst = load(local(), K + ".FoldersFirst", true) !== false;
        const find = load(session(), K + ".Find", null) || {};
        let query = typeof find.Q === "string" ? find.Q : "";
        /** @type {Object<string, Set<string>>} Active filter values per group (per mode). */
        let filters = {};
        if (find.F && typeof find.F === "object")
            for (const g of Object.keys(find.F))
                if (Array.isArray(find.F[g]))
                    filters[g] = new Set(find.F[g].map(String));
        /** @type {Set<string>} Selected keys. */
        let sel = new Set();
        let active = null;
        let anchor = null;
        let narrow = false;
        let shown = [];
        let all = [];

        const saveFind = () => {
            const f = {};
            for (const g of Object.keys(filters))
                if (filters[g].size)
                    f[g] = [...filters[g]];
            save(session(), K + ".Find", query || Object.keys(f).length ? { Q: query, F: f } : null);
        };

        // -------------------------------------------------------------- parts

        const titleE = el("h2.sw-fb-title");
        const countE = el("span.sw-badge.sw-count.sw-fb-count", { attrs: { "aria-live": "off" } });
        const headE = el("div.sw-fb-head", null, o.Nav || titleE, countE);

        const modeSeg = modes ? new Sw.Segmented({
            AriaLabel: o.ModesLabel || _TF("Show", "Accessible name of the choice between the kinds of items of a file browser (ex: files or links)"), Small: true,
            Items: modes, Value: mode,
            OnChange: v => {
                mode = v;
                save(local(), K + ".Mode", v);
                sel = new Set();
                active = null;
                render();
                if (o.OnMode)
                    o.OnMode(v);
            },
        }) : null;

        const searchBox = new Sw.TextBox({
            Placeholder: _TF("Search", "Placeholder of the search box of a file browser (filters the items by name while typing)"), Icon: "search", Clear: true,
            AriaLabel: _TF("Search by name", "Accessible name of the search box of a file browser"),
            Title: _TF("Show only the items whose name contains every word you type (/)", "Tool tip of the search box of a file browser; (/) is the keyboard shortcut that focuses it"),
            Value: query,
            OnInput: v => searchSoon(v),
            OnChange: v => searchSoon(v, true),
        });
        searchBox.E.classList.add("sw-fb-search");
        let searchTimer = 0;
        function searchSoon(v, now) {
            clearTimeout(searchTimer);
            const run = () => {
                const q = (v || "").trim();
                if (q === query)
                    return;
                query = q;
                saveFind();
                render(true);
            };
            if (now)
                run();
            else
                searchTimer = setTimeout(run, 300);
        }

        const filterB = new Sw.Button({
            Text: _TF("Filter", "Button of a file browser that opens the filter menu (show only some kinds of items)"), Icon: "filter", Kind: "ghost", Small: true, Class: "sw-fb-filterbtn",
            Title: _TF("Show only some kinds of items", "Tool tip of the filter button of a file browser"),
            Menu: () => filterMenu(),
        });
        const chipsE = el("span.sw-fb-chips", { attrs: { role: "group", "aria-label": _TF("Active filters", "Accessible name of the removable chips of the active filters of a file browser") } });

        const sortB = new Sw.Button({
            Text: "", Icon: "sort", Kind: "ghost", Small: true, Class: "sw-fb-sortbtn",
            Title: _TF("Choose the order of the items", "Tool tip of the sort button of a file browser"),
            Menu: () => sortMenu(),
        });

        const viewSeg = new Sw.Segmented({
            AriaLabel: _TF("View", "Accessible name of the choice of view (list, details, large icons) of a file browser"), Small: true, Class: "sw-fb-views",
            Items: [
                { Value: "list", Icon: "list", Title: _TF("List", "View of a file browser: a simple list (icon, name, size)") },
                { Value: "details", Icon: "columns", Title: _TF("Details", "View of a file browser: a list with columns") },
                { Value: "icons", Icon: "grid", Title: _TF("Large icons", "View of a file browser: thumbnails or large file type icons") },
            ],
            Value: view,
            OnChange: v => {
                view = v;
                save(local(), K + ".View", v);
                render();
            },
        });
        /** The views: one menu button on narrow cards (the tool bar fits a phone). */
        const viewIcons = { list: "list", details: "columns", icons: "grid" };
        const viewB = new Sw.Button({
            Icon: viewIcons[view], Kind: "ghost", Small: true, Class: "sw-fb-viewbtn",
            Title: _TF("Choose the view: list, details or large icons", "Tool tip of the view button of a file browser on narrow screens"),
            AriaLabel: _TF("View", "Accessible name of the choice of view (list, details, large icons) of a file browser"),
            Menu: () => [
                { Title: _TF("View", "Accessible name of the choice of view (list, details, large icons) of a file browser") },
                ...[["list", _TF("List", "View of a file browser: a simple list (icon, name, size)")], ["details", _TF("Details", "View of a file browser: a list with columns")], ["icons", _TF("Large icons", "View of a file browser: thumbnails or large file type icons")]]
                    .map(([v, text]) => ({ Text: text, Icon: viewIcons[v], Radio: true, Checked: view === v, OnClick: () => { view = v; save(local(), K + ".View", v); render(); } })),
            ],
        });
        const previewB = new Sw.Button({
            Icon: "sidebar", Kind: "ghost", Small: true, Pressable: true, Pressed: preview, Class: "sw-fb-previewbtn",
            Title: _TF("Show or hide the preview panel next to the list", "Tool tip of the preview button of a file browser"),
            AriaLabel: _TF("Preview panel", "Accessible name of the preview button of a file browser"),
            OnClick: () => {
                preview = !preview;
                save(local(), K + ".Preview", preview);
                layout();
            },
        });

        const toolsE = el("div.sw-fb-toolbar", { attrs: { role: "toolbar", "aria-label": _TF("Search, filter, sort and view", "Accessible name of the tool bar of a file browser") } },
            modeSeg, searchBox, el("span.sw-fb-filter", null, filterB, chipsE), el("span.sw-fb-grow"), sortB, viewSeg, viewB, previewB);

        //  The selection bar (Multi): always there, so nothing moves when the selection changes
        const selText = el("span.sw-fb-seltext.sw-selectable");
        const selActs = el("span.sw-fb-selacts");
        const clearB = new Sw.Button({
            Icon: "close", Kind: "ghost", Small: true,
            Title: _TF("Clear the selection", "Tool tip of the button of a file browser that unselects everything"),
            OnClick: () => {
                sel = new Set();
                paint();
            },
        });
        const selBar = multi ? el("div.sw-fb-selbar", null, selText, el("span.sw-fb-grow"), selActs, clearB) : null;

        const colHead = el("div.sw-fb-colhead", { attrs: { role: "group", "aria-label": _TF("Sort by column", "Accessible name of the column heads of the details view of a file browser") } });
        const ul = el("ul.sw-fb-list", { id: id + "-list", tabIndex: 0, attrs: { role: "listbox", "aria-multiselectable": multi ? "true" : null, "aria-label": o.Label || _TF("Items", "Accessible name of the list of a file browser") } });
        const emptyE = el("div.sw-fb-empty");
        const scroller = el("div.sw-fb-scroll", null, colHead, ul, emptyE);
        const pane = el("aside.sw-fb-preview", { attrs: { "aria-label": _TF("Preview", "Accessible name of the preview panel of a file browser") } });
        //  The list and the preview side by side with a bar between them (drag, arrows, double click / Enter resets; remembered)
        const split = new Sw.Split({
            A: scroller, B: pane, Size: 0.68, Min: 240, Key: K + ".Split",
            Label: _TF("Resize the list and the preview", "Accessible name of the bar between the list and the preview panel of a file browser"),
        });
        const main = el("div.sw-fb-main", null, split.E);

        const card = Sw.Card({ Span: o.Span || 12, Flush: true, Class: "sw-fb" + (o.Class ? " " + o.Class : ""), Label: o.Label, Body: [headE, toolsE, selBar, main] });
        card.E.classList.toggle("sw-fb-multi", multi);
        if (card.HeadE)
            card.HeadE.hidden = true;

        //  Narrow cards: the preview is a dialog, the details view keeps the Phone columns
        //  Dates follow the format locale of the settings menu: a change there writes every date again
        if (Sw.Events && Sw.Events.On)
            Sw.Events.On("format.locale", () => {
                previewKey = null;
                render();
            });
        if (typeof ResizeObserver === "function") {
            new ResizeObserver(() => {
                const w = card.E.getBoundingClientRect().width;
                const n = w > 0 && w < NarrowPx;
                if (n !== narrow) {
                    narrow = n;
                    render();
                }
            }).observe(card.E);
        }

        //  "/" focuses the search (not while typing in a field)
        if (Sw.Keys && Sw.Keys.Add)
            Sw.Keys.Add("/", () => searchBox.Focus(true), { Title: _TF("Search the list", "Description of the / keyboard shortcut of a file browser"), Scope: card.E });

        // -------------------------------------------------------------- columns

        const allColumns = () => (o.Columns ? o.Columns(mode) : []) || [];
        const isHidden = c => {
            const h = hiddenCols[mode];
            return Array.isArray(h) ? h.includes(c.Key) : !!c.Hidden;
        };
        const nameCol = () => ({ Key: "Name", Text: o.NameText || _TF("Name", "Column head of a file browser: the name of the item"), Title: o.NameTitle, Value: it => nameOf(it), Fixed: true });
        /** The columns shown in the details view (narrow cards: the Phone columns). */
        const visibleColumns = () => allColumns().filter(c => !isHidden(c) && (!narrow || c.Phone));
        /** Every column that can sort (the name first). */
        const sortColumns = () => [nameCol(), ...allColumns()];

        // -------------------------------------------------------------- items

        function filterGroups(items) {
            const gs = (o.Filters ? o.Filters(mode, items) : []) || [];
            return gs.map(g => ({ Key: g.Key, Title: g.Title, Items: (g.Items || []).map(x => ({ ...x, Value: String(x.Value), Count: items.filter(x.Test).length })).filter(x => x.Count > 0 || (filters[g.Key] && filters[g.Key].has(x.Value))) })).filter(g => g.Items.length);
        }

        /** The active filter values of a group that exist in this mode. */
        const activeIn = g => g.Items.filter(x => filters[g.Key] && filters[g.Key].has(x.Value));
        /** The number of active filter values of this mode. */
        const activeCount = () => filterGroups(all).reduce((s, g) => s + activeIn(g).length, 0);

        function compute() {
            all = (o.Items(mode) || []).slice();
            let list = all;
            const words = query.toLowerCase().split(/\s+/).filter(Boolean);
            if (words.length)
                list = list.filter(it => {
                    const t = searchOf(it).toLowerCase();
                    return words.every(w => t.includes(w));
                });
            for (const g of filterGroups(all)) {
                const on = activeIn(g);
                if (on.length)
                    list = list.filter(it => on.some(x => x.Test(it)));
            }
            const cols = sortColumns();
            const keys = sort.map(s => ({ c: cols.find(c => c.Key === s.Key), d: s.Desc ? -1 : 1 })).filter(x => x.c && x.c.Value);
            const folder = o.IsFolder && foldersFirst ? o.IsFolder : null;
            const decorated = list.map(it => ({ it, f: folder ? (folder(it) ? 0 : 1) : 0, v: keys.map(k => k.c.Value(it)), n: nameOf(it) }));
            decorated.sort((a, b) => {
                if (a.f !== b.f)
                    return a.f - b.f;
                for (let i = 0; i < keys.length; ++i) {
                    const d = cmp(a.v[i], b.v[i]);
                    if (d)
                        return d * keys[i].d;
                }
                return cmp(a.n, b.n);
            });
            shown = decorated.map(x => x.it);
        }

        const byKey = k => all.find(it => keyOf(it) === k) || null;
        const selectedItems = () => shown.filter(it => sel.has(keyOf(it)));

        // -------------------------------------------------------------- the tool bar

        function updateTools() {
            if (o.Title !== undefined && !o.Nav)
                titleE.textContent = typeof o.Title === "function" ? o.Title(mode) : (o.Title || "");
            countE.textContent = shown.length === all.length ? Sw.Format.Number(all.length)
                : _T("{0} of {1}", Sw.Format.Number(shown.length), Sw.Format.Number(all.length), "Count of a file browser while a search or a filter hides items.{0} is the number of items shown, {1} the number of all items");
            countE.title = shown.length === all.length
                ? _T("Items: {0}", Sw.Format.Number(all.length), "Tool tip of the item count of a file browser.{0} is the number of items")
                : _T("{0} of {1} items match the search and the filters", Sw.Format.Number(shown.length), Sw.Format.Number(all.length), "Tool tip of the item count of a file browser while a search or a filter hides items.{0} shown, {1} all");
            //  Sort: "Sort: Name ↑"
            const s = sort[0];
            const c = s && sortColumns().find(x => x.Key === s.Key);
            sortB.SetContent(c && narrow ? c.Text : c ? _T("Sort: {0}", c.Text, "Text of the sort button of a file browser.{0} is the column the list is sorted by, ex: Name") : _TF("Sort", "Text of the sort button of a file browser (not sorted)"), s && s.Desc ? "down" : "up");
            //  Filter: the count of active filters, and a chip per active value
            const groups = filterGroups(all);
            const chips = [];
            let n = 0;
            for (const g of groups)
                for (const x of activeIn(g)) {
                    ++n;
                    const chip = new Sw.Chip({
                        Text: x.Text, Icon: x.Icon, Removable: true, Pressable: false,
                        Title: _T("Remove the filter {0}", x.Text, "Tool tip of the chip of an active filter of a file browser.{0} is what the filter shows, ex: Images"),
                        OnRemove: () => setFilter(g.Key, x.Value, false, true),
                        OnClick: () => setFilter(g.Key, x.Value, false, true),
                    });
                    chips.push(chip);
                }
            chipsE.replaceChildren(...chips.map(c => c.E));
            filterB.SetContent(n ? _T("Filter ({0})", Sw.Format.Number(n), "Text of the filter button of a file browser while filters are active.{0} is the number of active filters") : _TF("Filter", "Button of a file browser that opens the filter menu (show only some kinds of items)"), "filter");
            filterB.SetDisabled(!groups.length, _TF("There is nothing to filter here", "Why the filter button of a file browser is disabled (all items are of one kind)"));
            viewSeg.Set(view, true);
            viewSeg.E.hidden = narrow;
            viewB.E.hidden = !narrow;
            viewB.SetIcon(viewIcons[view]);
            if (modeSeg)
                modeSeg.Set(mode, true);
            previewB.E.hidden = narrow;
            if (previewB.SetPressed)
                previewB.SetPressed(preview);
        }

        function setFilter(group, value, on, focusFilter) {
            const s = filters[group] || (filters[group] = new Set());
            if (on)
                s.add(value);
            else
                s.delete(value);
            if (!s.size)
                delete filters[group];
            saveFind();
            render(true);
            if (focusFilter)
                filterB.Focus();
        }

        function clearFind() {
            filters = {};
            query = "";
            searchBox.Set("", true);
            saveFind();
            render(true);
        }

        function filterMenu() {
            const items = [];
            for (const g of filterGroups(all)) {
                if (items.length)
                    items.push("-");
                items.push({ Title: g.Title });
                for (const x of g.Items) {
                    const on = !!(filters[g.Key] && filters[g.Key].has(x.Value));
                    items.push({
                        Text: x.Text, Icon: x.Icon, Checked: on, Keep: true, Hint: Sw.Format.Number(x.Count),
                        OnClick: () => setFilter(g.Key, x.Value, !(filters[g.Key] && filters[g.Key].has(x.Value))),
                    });
                }
            }
            const any = activeCount() > 0;
            items.push("-", {
                Text: _TF("Clear the filters", "Menu item of the filter menu of a file browser that shows every item again"), Icon: "clearInput",
                Disabled: !any, Desc: any ? null : _TF("No filter is active", "Why the clear filters menu item of a file browser is disabled"),
                OnClick: () => {
                    filters = {};
                    saveFind();
                    render(true);
                },
            });
            return items;
        }

        function setSort(key, desc) {
            const c = sortColumns().find(x => x.Key === key);
            const cur = sort[0] && sort[0].Key === key;
            if (desc === undefined)
                desc = cur ? !sort[0].Desc : !!(c && c.DescFirst);
            sort = [{ Key: key, Desc: !!desc }, ...sort.filter(s => s.Key !== key)].slice(0, 3);
            save(local(), K + ".Sort", sort);
            render();
            if (active)
                setActive(active);
        }

        function sortMenu() {
            const s = sort[0] || { Key: "Name", Desc: false };
            const items = [{ Title: _TF("Sort by", "Heading of the sort menu of a file browser (a list of the columns follows)") }];
            for (const c of sortColumns())
                if (c.Value)
                    items.push({ Text: c.Text, Title: c.Title || null, Radio: true, Checked: c.Key === s.Key, OnClick: () => setSort(c.Key, c.Key === s.Key ? s.Desc : !!c.DescFirst) });
            items.push("-",
                { Text: _TF("Ascending (A to Z, 1 to 9)", "Menu item of the sort menu of a file browser: the smallest values first"), Icon: "up", Radio: true, Checked: !s.Desc, OnClick: () => setSort(s.Key, false) },
                { Text: _TF("Descending (Z to A, 9 to 1)", "Menu item of the sort menu of a file browser: the largest values first"), Icon: "down", Radio: true, Checked: !!s.Desc, OnClick: () => setSort(s.Key, true) });
            if (o.IsFolder)
                items.push("-", {
                    Text: _TF("Folders first", "Check item of the sort menu of a file browser: list the folders before the files"), Icon: "folder", Checked: foldersFirst,
                    OnClick: () => {
                        foldersFirst = !foldersFirst;
                        save(local(), K + ".FoldersFirst", foldersFirst);
                        render();
                    },
                });
            return items;
        }

        function columnsMenu() {
            const items = [{ Title: _TF("Columns", "Heading of the menu of a file browser that shows or hides the columns of the details view") }];
            for (const c of allColumns()) {
                const on = !isHidden(c);
                items.push({
                    Text: c.Text, Title: c.Title || null, Checked: on, Keep: true, Disabled: !!c.Fixed,
                    OnClick: () => {
                        const h = new Set(allColumns().filter(isHidden).map(x => x.Key));
                        if (h.has(c.Key) === false)
                            h.add(c.Key);
                        else
                            h.delete(c.Key);
                        hiddenCols[mode] = [...h];
                        save(local(), K + ".Cols", hiddenCols);
                        render();
                    },
                });
            }
            items.push("-", {
                Text: _TF("Default columns", "Menu item of the columns menu of a file browser that shows the default columns again"), Icon: "reset",
                OnClick: () => {
                    delete hiddenCols[mode];
                    save(local(), K + ".Cols", hiddenCols);
                    render();
                },
            });
            return items;
        }

        // -------------------------------------------------------------- rendering

        /** The grid columns of the rows (and of the column heads) of the current view. */
        function gridTemplate(cols) {
            const check = multi ? "20px " : "";
            if (view === "list")
                return check + "24px minmax(0, 1fr) auto 32px";
            return check + "24px minmax(10rem, 1fr) " + cols.map(c => (c.W || 6) + "rem").join(" ") + (cols.length ? " " : "") + "32px";
        }

        function renderHead(cols) {
            const on = view === "details";
            colHead.hidden = !on;
            if (!on) {
                colHead.replaceChildren();
                return;
            }
            const s = sort[0] || {};
            const head = c => {
                const cur = s.Key === c.Key;
                const next = cur ? !s.Desc : !!c.DescFirst;
                const tip = next
                    ? _T("Sort by {0}, largest first", c.Text, "Tool tip of a column head of a file browser.{0} is the column name")
                    : _T("Sort by {0}, smallest first", c.Text, "Tool tip of a column head of a file browser.{0} is the column name");
                const b = el("button.sw-fb-sort" + (cur ? ".sw-fb-sorted" : ""), {
                    type: "button", title: (c.Title ? c.Title + "\n\n" : "") + tip,
                    attrs: { "aria-label": cur ? _T("{0}, sorted {1}", c.Text, s.Desc ? _TF("descending", "Sort direction, said after a column name") : _TF("ascending", "Sort direction, said after a column name"), "Accessible name of the sorted column head of a file browser.{0} is the column, {1} the direction") : c.Text },
                }, el("span", { text: c.Text }), Sw.Icon(cur && s.Desc ? "down" : "up"));
                b.addEventListener("click", ev => {
                    if (Sw.ModifierClick && Sw.ModifierClick(ev, b))
                        return;
                    setSort(c.Key);
                    const nb = colHead.querySelector("[data-key=\"" + CSS.escape(c.Key) + "\"] button");
                    if (nb)
                        nb.focus();
                });
                return el("span.sw-fb-h" + (c.End ? ".sw-fb-end" : ""), { dataset: { key: c.Key } }, b);
            };
            const colsB = new Sw.Button({
                Icon: "columns", Kind: "ghost", Small: true, Class: "sw-fb-colsbtn",
                Title: _TF("Show or hide columns", "Tool tip of the columns button at the end of the column heads of a file browser"),
                AriaLabel: _TF("Columns", "Accessible name of the columns button of a file browser"),
                Menu: () => columnsMenu(),
            });
            colHead.style.setProperty("--sw-fb-cols", gridTemplate(cols));
            colHead.replaceChildren(...[multi ? el("span") : null, el("span"), head(nameCol()), ...cols.map(head), narrow ? el("span") : colsB.E].filter(Boolean));
        }

        function nameLink(it) {
            const n = nameOf(it);
            const l = o.Link ? o.Link(it) : null;
            if (!l || !l.Url)
                return el("span.sw-fb-name", { text: n, title: n });
            //  (the link's tool tip has the item's information too: it covers most of the row)
            const tip = o.Tip ? o.Tip(it) : "";
            const a = Sw.Cells.CreateLink(l.Url, n, l.Target || "_self", (tip ? tip + "\n\n" : "") + (l.Title || n), false, { UseView: !!l.View, Class: "sw-fb-name" });
            a.tabIndex = -1;
            return a;
        }

        function kebab(it) {
            const b = new Sw.Button({
                Icon: "moreV", Kind: "ghost", Small: true, Class: "sw-fb-kebab",
                AriaLabel: _T("Actions of {0}", nameOf(it), "Accessible name of the menu button of an item of a file browser.{0} is the name of the item"),
                Title: _TF("Actions", "Tool tip of the menu button of an item of a file browser"),
                Menu: () => {
                    const k = keyOf(it);
                    if (!sel.has(k)) {
                        sel = new Set([k]);
                        anchor = k;
                    }
                    active = k;
                    paint();
                    return menuOf(it);
                },
            });
            b.E.tabIndex = -1;
            return b;
        }

        function menuOf(it) {
            const items = o.Menu ? (o.Menu(it, selectedItems(), { Narrow: narrow || !preview, Preview: () => previewDialog(it) }) || []) : [];
            return items;
        }

        function cellOf(c, it) {
            const v = c.Render ? c.Render(it) : (c.Value ? c.Value(it) : "");
            const e = el("span.sw-fb-c" + (c.End ? ".sw-fb-end" : ""), { dataset: { col: c.Key } });
            if (v instanceof Node || (v && v.E instanceof Node))
                e.append(v.E || v);
            else if (v !== null && v !== undefined && v !== "")
                e.textContent = String(v);
            return e;
        }

        let rowSeq = 0;

        function rowOf(it, cols) {
            const k = keyOf(it);
            //  The tool tip of the row (or tile): what the item is, at a glance (Tip(it): name, kind, size, dates ...)
            const li = el("li.sw-fb-row", { id: id + "-r" + (++rowSeq), title: o.Tip ? o.Tip(it) || null : nameOf(it), attrs: { role: "option", "aria-selected": "false" }, dataset: { key: k } });
            if (multi)
                li.append(el("span.sw-fb-check", { attrs: { "aria-hidden": "true" } }, Sw.Icon("check")));
            if (view === "icons") {
                const pic = o.Picture ? o.Picture(it) : null;
                li.append(el("span.sw-fb-pic", null, pic || (o.Icon ? o.Icon(it, true) : null)), el("span.sw-fb-bigname", null, nameLink(it)), kebab(it).E);
                return li;
            }
            const flags = o.Flags ? (o.Flags(it) || []) : [];
            li.append(el("span.sw-fb-ico", null, o.Icon ? o.Icon(it) : null), el("span.sw-fb-namecell", null, nameLink(it), ...flags));
            if (view === "list") {
                const m = o.Meta ? o.Meta(it) : "";
                li.append(el("span.sw-fb-meta", null, m instanceof Node ? m : (m ? String(m) : "")));
            }
            else
                for (const c of cols)
                    li.append(cellOf(c, it));
            li.append(kebab(it).E);
            return li;
        }

        /**
         * Rebuild the list.
         * @param {boolean} [announce] Say the number of items shown (after a search or a filter change, FBK-7).
         */
        function render(announce) {
            const keep = Sw.Focus && Sw.Focus.Keep ? Sw.Focus.Keep(main) : null;
            compute();
            const cols = visibleColumns();
            //  The selection keeps the items that are still listed
            const keys = new Set(shown.map(keyOf));
            sel = new Set([...sel].filter(k => keys.has(k)));
            if (active && !keys.has(active))
                active = null;
            updateTools();
            ul.className = "sw-fb-list sw-fb-view-" + view;
            ul.style.setProperty("--sw-fb-cols", gridTemplate(cols));
            //  (the details view scrolls sideways when its columns don't fit)
            const minRem = view === "details" ? (multi ? 1.25 : 0) + 1.5 + 10 + cols.reduce((s, c) => s + (c.W || 6), 0) + 2 + (cols.length + 3) * 0.75 + 1.5 : 0;
            scroller.style.setProperty("--sw-fb-min", minRem ? minRem + "rem" : "0");
            renderHead(cols);
            ul.replaceChildren(...shown.map(it => rowOf(it, cols)));
            ul.hidden = !shown.length;
            emptyE.hidden = !!shown.length;
            if (!shown.length) {
                const found = query || activeCount();
                const s = found
                    ? {
                        Icon: "search", Title: _TF("Nothing matches", "Empty state of a file browser when the search or the filters hide every item"),
                        Text: _TF("Try other words, or clear the search and the filters.", "Text of the empty state of a file browser when the search or the filters hide every item"),
                        Actions: [new Sw.Button({ Text: _TF("Clear search and filters", "Button of the empty state of a file browser that shows every item again"), Icon: "clearInput", Small: true, OnClick: () => clearFind() })],
                    }
                    : (o.Empty ? o.Empty(mode) : { Icon: "folder", Title: _TF("Nothing here", "Empty state of a file browser without items") });
                emptyE.replaceChildren(Sw.StateView(Object.assign({ Kind: "empty", Small: true }, s)).E);
            }
            layout();
            paint();
            if (keep)
                keep.Restore();
            if (announce && Sw.Page && Sw.Page.Announce) {
                clearTimeout(render.T);
                render.T = setTimeout(() => Sw.Page.Announce(shown.length === all.length
                    ? _T("Items: {0}", Sw.Format.Number(all.length), "Said after a search or a filter change of a file browser when every item is shown.{0} is the number")
                    : _T("Shown: {0} of {1}", Sw.Format.Number(shown.length), Sw.Format.Number(all.length), "Said after a search or a filter change of a file browser.{0} shown, {1} all")), 600);
            }
        }

        /**
         * The height of the list (and the preview) on wide screens: the window minus what is above the list (FitPage: everything above it on
         * the page, so the page itself needs no scrolling; else the card's head and bars, so the card fits once scrolled to), and the page
         * padding under it.
         */
        function fit() {
            const r = scroller.getBoundingClientRect();
            if (!r.height && !r.width)
                return;
            const top = o.FitPage ? r.top + window.scrollY : r.top - card.E.getBoundingClientRect().top;
            const pad = parseFloat(getComputedStyle(document.documentElement).getPropertyValue("--sw-page-px")) || 24;
            card.E.style.setProperty("--sw-fb-top", Math.round(top + pad + 2) + "px");
        }
        window.addEventListener("resize", Sw.Debounce ? Sw.Debounce(fit, 100) : fit);

        /** The preview panel beside the list (wide cards with the preview on). */
        function layout() {
            requestAnimationFrame(fit);
            const side = preview && !narrow;
            main.classList.toggle("sw-fb-with-preview", side);
            if (split.Collapsed !== (side ? null : "B"))
                split.Collapse(side ? null : "B");
            card.E.classList.toggle("sw-fb-narrow", narrow);
            if (previewB.SetPressed)
                previewB.SetPressed(preview);
            pane.hidden = !side;
            if (side)
                renderPreview();
            else
                previewKey = null;
        }

        function rowEl(k) {
            return k ? ul.querySelector("li[data-key=\"" + CSS.escape(k) + "\"]") : null;
        }

        function setActive(k, noScroll) {
            active = k;
            let r = null;
            for (const li of ul.children) {
                const on = li.dataset.key === k;
                li.classList.toggle("sw-fb-active", on);
                if (on)
                    r = li;
            }
            if (r) {
                ul.setAttribute("aria-activedescendant", r.id);
                if (!noScroll)
                    r.scrollIntoView({ block: "nearest" });
            }
            else
                ul.removeAttribute("aria-activedescendant");
        }

        /** Show the selection (rows, selection bar, preview). */
        function paint() {
            for (const li of ul.children) {
                const on = sel.has(li.dataset.key);
                li.setAttribute("aria-selected", on ? "true" : "false");
                li.classList.toggle("sw-fb-selected", on);
            }
            setActive(active, true);
            if (multi) {
                const n = sel.size;
                selText.textContent = n
                    ? _T("{0} selected", Sw.Format.Number(n), "The number of selected items of a file browser.{0} is the number")
                    : _TF("Nothing selected", "Selection bar of a file browser when no item is selected (the buttons beside it act on the selected items)");
                clearB.E.hidden = !n;
                if (n !== paint.N && Sw.Page && Sw.Page.Announce) {
                    paint.N = n;
                    clearTimeout(paint.T);
                    paint.T = setTimeout(() => Sw.Page.Announce(selText.textContent), 700);
                }
                if (o.Selection && o.Selection.Update)
                    o.Selection.Update(selectedItems(), mode);
            }
            if (!pane.hidden)
                renderPreview();
        }

        // -------------------------------------------------------------- selection by pointer and keys

        function choose(k, how) {
            if (how === "toggle" && multi) {
                if (sel.has(k))
                    sel.delete(k);
                else
                    sel.add(k);
                anchor = k;
            }
            else if (how === "range" && multi && anchor) {
                const ks = shown.map(keyOf);
                const a = ks.indexOf(anchor), b = ks.indexOf(k);
                if (a >= 0 && b >= 0)
                    sel = new Set(ks.slice(Math.min(a, b), Math.max(a, b) + 1));
            }
            else {
                sel = new Set([k]);
                anchor = k;
            }
            setActive(k);
            paint();
            if (o.OnSelect)
                o.OnSelect(selectedItems());
        }

        const rowOfEvent = ev => {
            const t = ev.target instanceof Element ? ev.target : null;
            const li = t && t.closest("li.sw-fb-row");
            return li && ul.contains(li) ? li : null;
        };

        ul.addEventListener("click", ev => {
            const li = rowOfEvent(ev);
            if (!li || ev.target.closest(".sw-fb-kebab"))
                return;
            //  The name is a real link: it opens (its own click handler), the row is not selected first
            if (ev.target.closest("a[href]"))
                return;
            const k = li.dataset.key;
            if (multi && ev.target.closest(".sw-fb-check"))
                choose(k, "toggle");
            else if (multi && ev.shiftKey && !ev.ctrlKey && !ev.metaKey && !ev.altKey)
                choose(k, "range");
            else if (multi && (ev.ctrlKey || ev.metaKey) && !ev.altKey && !ev.shiftKey)
                choose(k, "toggle");
            else if (!Sw.IsPureEvent(ev)) {
                //  A modifier click only moves the focus (UX guide INP-2)
                setActive(k, true);
                if (Sw.Focus && Sw.Focus.Show)
                    Sw.Focus.Show(ul);
                else
                    ul.focus();
                return;
            }
            else
                choose(k, "one");
            ul.focus({ preventScroll: true });
        });
        ul.addEventListener("dblclick", ev => {
            const li = rowOfEvent(ev);
            if (li && !ev.target.closest(".sw-fb-kebab, a[href], .sw-fb-check") && Sw.IsPureEvent(ev))
                open(byKey(li.dataset.key));
        });
        if (Sw.LongPress)
            Sw.LongPress(ul, ev => {
                const key = ev.type === "keydown";
                const li = key ? rowEl(active) : rowOfEvent(ev);
                if (!li)
                    return;
                const k = li.dataset.key;
                if (!sel.has(k))
                    choose(k, "one");
                else
                    setActive(k, true);
                const it = byKey(k);
                if (!it)
                    return;
                const at = key || !ev.clientX ? li : { X: ev.clientX, Y: ev.clientY };
                Sw.Menu.Show(at, menuOf(it), { Label: _T("Actions of {0}", nameOf(it), "Accessible name of the menu button of an item of a file browser.{0} is the name of the item") });
            });

        let typed = "", typedAt = 0;

        ul.addEventListener("keydown", ev => {
            const ks = shown.map(keyOf);
            if (!ks.length)
                return;
            if (ev.altKey) {
                if (ev.key === "ArrowUp" && o.OnUp) {
                    ev.preventDefault();
                    o.OnUp();
                }
                return;
            }
            const mod = ev.ctrlKey || ev.metaKey;
            const i = ks.indexOf(active);
            //  The large icons are a grid: up / down move a row of tiles
            let perRow = 1;
            if (view === "icons" && ul.children.length > 1) {
                const top = ul.children[0].offsetTop;
                perRow = [...ul.children].filter(x => x.offsetTop === top).length || 1;
            }
            const page = Math.max(1, Math.floor(scroller.clientHeight / ((ul.children[0] && ul.children[0].offsetHeight) || 36)) - 1) * perRow;
            let to = null;
            switch (ev.key) {
                case "ArrowDown": to = i < 0 ? 0 : Math.min(ks.length - 1, i + perRow); break;
                case "ArrowUp": to = i < 0 ? ks.length - 1 : Math.max(0, i - perRow); break;
                case "ArrowRight": if (view !== "icons") return; to = Math.min(ks.length - 1, i + 1); break;
                case "ArrowLeft": if (view !== "icons") return; to = Math.max(0, i - 1); break;
                case "PageDown": to = Math.min(ks.length - 1, Math.max(0, i) + page); break;
                case "PageUp": to = Math.max(0, i - page); break;
                case "Home": to = 0; break;
                case "End": to = ks.length - 1; break;
                case " ":
                    if (active) {
                        ev.preventDefault();
                        choose(active, multi ? "toggle" : "one");
                    }
                    return;
                case "Enter":
                    if (active && !mod) {
                        ev.preventDefault();
                        open(byKey(active));
                    }
                    return;
                case "Delete":
                    if (o.OnDelete && sel.size) {
                        ev.preventDefault();
                        o.OnDelete(selectedItems());
                    }
                    return;
                case "Backspace":
                    if (o.OnUp && !mod) {
                        ev.preventDefault();
                        o.OnUp();
                    }
                    return;
                case "Escape":
                    if (multi && sel.size) {
                        ev.preventDefault();
                        ev.stopPropagation();
                        sel = new Set();
                        paint();
                    }
                    return;
                default:
                    if (mod && (ev.key === "a" || ev.key === "A") && multi) {
                        ev.preventDefault();
                        sel = new Set(ks);
                        paint();
                        return;
                    }
                    //  Type ahead: the next item whose name starts with the typed text
                    if (!mod && ev.key.length === 1 && ev.key !== " ") {
                        const now = Date.now();
                        typed = now - typedAt > 800 ? ev.key.toLowerCase() : typed + ev.key.toLowerCase();
                        typedAt = now;
                        const names = shown.map(it => nameOf(it).toLowerCase());
                        const start = typed.length === 1 ? i + 1 : Math.max(0, i);
                        for (let n = 0; n < names.length; ++n) {
                            const j = (start + n) % names.length;
                            if (names[j].startsWith(typed)) {
                                ev.preventDefault();
                                choose(ks[j], "one");
                                return;
                            }
                        }
                    }
                    return;
            }
            ev.preventDefault();
            const k = ks[to];
            if (ev.shiftKey && multi)
                choose(k, "range");
            else if (mod)
                setActive(k);
            else
                choose(k, "one");
        });

        function open(it) {
            if (it && o.Open)
                o.Open(it);
        }

        // -------------------------------------------------------------- preview

        let previewKey = null;

        function previewHead(it) {
            const badge = o.PreviewBadge ? o.PreviewBadge(it) : null;
            return el("div.sw-fb-pv-head", null, el("span.sw-fb-ico", null, o.Icon ? o.Icon(it) : null), el("h3.sw-fb-pv-title.sw-selectable", { text: nameOf(it), title: nameOf(it) }), badge);
        }

        function previewItem() {
            if (sel.size > 1)
                return null;
            if (active && sel.has(active))
                return byKey(active);
            if (sel.size === 1)
                return byKey([...sel][0]);
            return null;
        }

        function renderPreview() {
            const it = previewItem();
            const many = !it && sel.size > 1;
            const key = mode + "|" + (it ? keyOf(it) + "|" + (o.PreviewKey ? o.PreviewKey(it) : "") : (many ? "many|" + [...sel].join("|") : ""));
            if (key === previewKey)
                return;
            previewKey = key;
            if (it)
                pane.replaceChildren(previewHead(it), ...((o.Preview ? o.Preview(it) : []) || []).filter(Boolean));
            else if (many)
                pane.replaceChildren(...(o.PreviewMany ? o.PreviewMany(selectedItems()) : [el("p.sw-fb-pv-many", { text: _T("{0} selected", Sw.Format.Number(sel.size), "The number of selected items of a file browser.{0} is the number") })]).filter(Boolean));
            else
                pane.replaceChildren(Sw.StateView({
                    Kind: "empty", Small: true, Icon: "eye",
                    Title: _TF("Nothing to preview", "Empty state of the preview panel of a file browser"),
                    Text: _TF("Select an item to see it here.", "Text of the empty state of the preview panel of a file browser"),
                }).E);
        }

        /** The preview as a dialog (narrow cards, or the panel is off). */
        function previewDialog(it) {
            return Sw.Dialog.Show({
                Title: nameOf(it), Id: "sw-fb-preview", Class: "sw-fb-pvdialog", Wide: true,
                Content: el("div.sw-fb-pvbody", null, ...((o.Preview ? o.Preview(it) : []) || []).filter(Boolean)),
                Buttons: [{ Text: _TF("Close", "Button of the preview dialog of a file browser"), Kind: "primary", Dismiss: true }],
            });
        }

        // -------------------------------------------------------------- api

        if (multi && o.Selection && o.Selection.Actions)
            selActs.replaceChildren(...(o.Selection.Actions(mode) || []).map(x => x && x.E ? x.E : x).filter(Boolean));

        return {
            E: card.E,
            Card: card,
            List: ul,
            /** Rebuild from Items(mode) (after the data changed). */
            Show() {
                previewKey = null;
                render();
            },
            Refresh() {
                previewKey = null;
                render();
            },
            /** @param {string[]} keys Select these items (the first is active and scrolled into view). */
            Select(keys) {
                sel = new Set((keys || []).map(String));
                active = keys && keys.length ? String(keys[0]) : null;
                anchor = active;
                previewKey = null;
                render();
                if (active)
                    setActive(active);
            },
            Selected: () => selectedItems(),
            Mode: () => mode,
            /** @param {string} m Switch the mode (ex: show the links), keeps the selection given after it with Select. */
            SetMode(m) {
                if (!modes || m === mode)
                    return;
                mode = m;
                save(local(), K + ".Mode", m);
                sel = new Set();
                active = null;
                render();
            },
            /** Clear the search and the filters. */
            ClearFind: () => clearFind(),
            FocusSearch: () => searchBox.Focus(true),
            Focus: () => ul.focus(),
        };
    }

    Sw.FileBrowser = FileBrowser;

    // ------------------------------------------------------------------ shared helpers of the pages

    /** The kinds of files (by mime type, else extension) used by the type filters and the preview. */
    const Kinds = {
        image: /^image\//,
        video: /^video\//,
        audio: /^audio\//,
        text: /^text\/|json|xml|javascript|ecmascript|yaml|toml|x-sh|markdown|csv/,
    };
    /** The kind of the common extensions (the first kind of an extension wins: svg is an image). */
    const ExtKinds = [
        ["image", "png jpg jpeg gif webp avif bmp ico svg tif tiff heic"],
        ["video", "mp4 webm mkv mov avi m4v ogv"],
        ["audio", "mp3 wav ogg oga flac aac m4a opus mid midi"],
        ["text", "txt md markdown json xml csv tsv log js mjs ts css scss less html htm xhtml cs java py rb go rs c cpp h hpp sh bat ps1 yml yaml toml ini cfg conf sql"],
        ["document", "pdf doc docx xls xlsx ppt pptx odt ods odp rtf epub"],
        ["archive", "zip 7z rar gz tgz tar bz2 xz zst br"],
        ["font", "ttf otf woff woff2 eot"],
    ];
    const extKind = {};
    for (const [k, list] of ExtKinds)
        for (const e of list.split(" "))
            if (!extKind[e])
                extKind[e] = k;

    /**
     * The kind of a file: "image", "video", "audio", "text", "document", "archive", "font" or "other".
     * @param {string} mime Mime type (may be empty).
     * @param {string} ext Extension (lower case, no dot).
     * @returns {string}
     */
    FileBrowser.Kind = function (mime, ext) {
        mime = (mime || "").toLowerCase();
        for (const k of ["image", "video", "audio"])
            if (Kinds[k].test(mime))
                return k;
        const e = extKind[(ext || "").toLowerCase()];
        if (e)
            return e;
        if (Kinds.text.test(mime))
            return "text";
        return "other";
    };

    /**
     * The file type filter group (images, videos, sounds, text and code, documents, archives, fonts, other files).
     * @param {function(*):string} kindOf The kind of an item (FileBrowser.Kind), null for items that are no files.
     * @returns {object} The group.
     */
    FileBrowser.KindFilter = function (kindOf) {
        const k = v => it => kindOf(it) === v;
        return {
            Key: "kind", Title: _TF("File type", "Heading of the file type group of the filter menu of a file browser"),
            Items: [
                { Value: "image", Text: _TF("Images", "Filter of a file browser: only image files"), Icon: "image", Test: k("image") },
                { Value: "video", Text: _TF("Videos", "Filter of a file browser: only video files"), Icon: "play", Test: k("video") },
                { Value: "audio", Text: _TF("Sounds", "Filter of a file browser: only audio files"), Icon: "mic", Test: k("audio") },
                { Value: "text", Text: _TF("Text and code", "Filter of a file browser: only text, data and source code files"), Icon: "fileCode", Test: k("text") },
                { Value: "document", Text: _TF("Documents", "Filter of a file browser: only office documents and pdf files"), Icon: "fileText", Test: k("document") },
                { Value: "archive", Text: _TF("Archives", "Filter of a file browser: only zip and other archive files"), Icon: "archive", Test: k("archive") },
                { Value: "font", Text: _TF("Fonts", "Filter of a file browser: only font files"), Icon: "text", Test: k("font") },
                { Value: "other", Text: _TF("Other files", "Filter of a file browser: files of no other type"), Icon: "file", Test: k("other") },
            ],
        };
    };

    /**
     * The preview of a file: an image, a video, a sound, the registered viewer in a frame, the start of a text file, else a note.
     * @param {object} f { Url (the file), Name, Mime, Ext, Size, Viewer (url of the viewer page, or true: look it up with
     *   Api/GetExtensionViewer), Icon (element for "no preview") }.
     * @returns {HTMLElement} The preview box (it fills in later for a looked up viewer or a text).
     */
    FileBrowser.FilePreview = function (f) {
        const box = el("div.sw-fb-pv-show");
        const kind = FileBrowser.Kind(f.Mime, f.Ext);
        const none = text => el("div.sw-fb-pv-none", null, f.Icon || null, el("p", { text: text || _TF("There is no preview of this type of file", "Text of the preview panel of a file browser for a file that can't be previewed") }));
        const showText = () => {
            if (kind !== "text" || !(f.Size < 512 * 1024)) {
                box.replaceChildren(none());
                return;
            }
            const pre = el("pre.sw-fb-pv-text.sw-selectable", { attrs: { tabindex: "0", "aria-label": _T("Start of {0}", f.Name, "Accessible name of the text preview of a file in a file browser.{0} is the file name") } });
            box.replaceChildren(Sw.StateView({ Kind: "loading", Small: true, Lines: 4 }).E);
            Sw.Net.Get(f.Url, { Text: true, NoNavigate: true, Detached: true }).then(t => {
                if (!box.isConnected && box.parentNode === null)
                    return;
                pre.textContent = String(t || "").substring(0, 100000);
                box.replaceChildren(pre);
            }, () => box.replaceChildren(none(_TF("The file could not be read", "Text of the preview panel of a file browser when the file could not be loaded"))));
        };
        const frame = url => {
            const i = el("iframe.sw-fb-pv-frame", { title: _T("Preview of {0}", f.Name, "Accessible name of the preview frame of a file browser.{0} is the file name") });
            if (Sw.FadeSrc)
                Sw.FadeSrc(i);
            i.src = url;
            box.replaceChildren(i);
        };
        if (kind === "image") {
            const img = el("img.sw-fb-pv-img", { alt: f.Name, attrs: { draggable: "false" } });
            if (Sw.FadeSrc)
                Sw.FadeSrc(img);
            img.addEventListener("error", () => box.replaceChildren(none(_TF("The image could not be shown", "Text of the preview panel of a file browser when an image failed to load"))), { once: true });
            img.src = f.Url;
            box.append(img);
        }
        else if (kind === "video")
            box.append(el("video.sw-fb-pv-media", { src: f.Url, controls: true, preload: "metadata" }));
        else if (kind === "audio")
            box.append(el("audio.sw-fb-pv-audio", { src: f.Url, controls: true, preload: "metadata" }));
        else if (typeof f.Viewer === "string" && f.Viewer)
            frame(f.Viewer);
        else if (f.Viewer === true) {
            box.append(Sw.StateView({ Kind: "loading", Small: true, Lines: 3 }).E);
            FileBrowser.ViewerOf(f.Url).then(u => u ? frame(u) : showText(), () => showText());
        }
        else
            showText();
        return box;
    };

    /**
     * A time stamp as the user chose to see dates (the format locale of the settings menu, like the data tables: Sw.Format.TimeStamp; the
     * value is UTC and shown in the viewer's zone).
     * @param {string|number|Date} v The time.
     * @returns {string[]} [tool tip, text]; ["", ""] for no time.
     */
    FileBrowser.TimeStamp = function (v) {
        if (!v || v === "0001-01-01T00:00:00")
            return ["", ""];
        return Sw.Format.TimeStamp(v);
    };

    /**
     * A time stamp element (FileBrowser.TimeStamp: the text, the full time as tool tip).
     * @param {string|number|Date} v The time.
     * @returns {?HTMLSpanElement} Null for no time.
     */
    FileBrowser.Time = function (v) {
        const t = FileBrowser.TimeStamp(v);
        return t[1] ? el("span.sw-fb-time", { text: t[1], title: t[0] }) : null;
    };

    const editors = new Map();

    /** The lower case extension of an url ("" without one). */
    const extOfUrl = url => {
        const path = String(url || "").split(/[?#]/)[0];
        const dot = path.lastIndexOf(".");
        return dot > path.lastIndexOf("/") ? path.substring(dot + 1).toLowerCase() : "";
    };

    /**
     * Does a file type have a registered editor (Api/GetExtensionEditorFormat, one lookup per extension)?
     * @param {string} ext The extension (lower case, no dot) or a file url.
     * @returns {Promise<boolean>}
     */
    FileBrowser.HasEditor = function (ext) {
        ext = ext && ext.indexOf("/") >= 0 ? extOfUrl(ext) : (ext || "").toLowerCase();
        if (!ext)
            return Promise.resolve(false);
        if (!editors.has(ext)) {
            const p = Sw.Net.Send(Sw.Url.Root + "Api/GetExtensionEditorFormat", ext, { NoNavigate: true, Detached: true }).then(u => !!u, () => false);
            p.then(v => { p.Value = v; });
            editors.set(ext, p);
        }
        return editors.get(ext);
    };

    /**
     * The answer of HasEditor once it is known (true / false), undefined while it is still asked (call HasEditor first).
     * @param {string} ext The extension (lower case, no dot).
     * @returns {boolean|undefined}
     */
    FileBrowser.KnowsEditor = function (ext) {
        const p = editors.get((ext || "").toLowerCase());
        return p ? p.Value : undefined;
    };

    const viewers = new Map();

    /**
     * The registered viewer page of a file (Api/GetExtensionViewer, one lookup per extension).
     * @param {string} url The file.
     * @returns {Promise<string|null>} The viewer url (absolute), null without one.
     */
    FileBrowser.ViewerOf = function (url) {
        const abs = Sw.Url.Absolute ? Sw.Url.Absolute(url) : new URL(url, document.baseURI).href;
        const path = abs.split(/[?#]/)[0];
        const slash = path.lastIndexOf("/");
        const dot = path.lastIndexOf(".");
        const ext = dot > slash ? path.substring(dot + 1).toLowerCase() : "";
        if (!ext)
            return Promise.resolve(null);
        //  The viewer format of the extension ("view/markdown.html?r={0}", from the site root; cached by the server and here)
        if (!viewers.has(ext))
            viewers.set(ext, Sw.Net.Send(Sw.Url.Root + "Api/GetExtensionViewerFormat", ext, { NoNavigate: true, Detached: true }).then(u => u || null, () => null));
        return viewers.get(ext).then(fmt => {
            if (!fmt)
                return null;
            const u = fmt.split("{0}").join(encodeURIComponent(abs));
            return Sw.Url.IsAbsolute(u) ? u : Sw.Url.Root + u;
        });
    };
})();
