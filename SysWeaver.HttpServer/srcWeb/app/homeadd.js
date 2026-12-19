/**
 * @file app/homeadd.js - "Add to home page": the dialog that adds a custom card to the home page (Sw.HomeAdd).
 *
 * Loaded on demand by the pages that offer it (explore/table.js: the "Add to home page" tool of a table; chart/chart.js: the chart
 * menu): they include this file with Sw.Net.IncludeJs, then call `Sw.HomeAdd.Available()` and `Sw.HomeAdd.Show(card)`.
 * The page decides what the card shows and suggests its sizes; this file asks for its name, the widths and heights it may take on the
 * home page with its default size (and, for an administrator, whether it is a global card) and stores it with ServiceManager
 * `Api/AddHomeCustomCard`. The home page (app/homecards.js) draws the cards by their kind.
 *
 * Server contract (ServiceManager, ServiceManager.HomeCards.cs): `Api/GetHomeCustomCardRights` -> {CanAdd, CanGlobal, MaxTitle},
 * `Api/AddHomeCustomCard` {Kind, Title, Global, Data[], Open, Config, Size: {W, H, MinW, MaxW, MinH, MaxH}} -> the card (sizes in
 * cells of the home page, each 1, 2, 4, 8 or 16). Urls are sent relative to the site root
 * (Sw.HomeAdd.RootPath); the server refuses data urls the user may not use, and later gives the card only to users who may use
 * every data url (a global card follows the auth of its data).
 *
 * Styles: app/homeadd.css (loaded with the dialog).
 *
 * Globals defined: Sw.HomeAdd.
 */
(() => {
    "use strict";

    const Sw = window.Sw;
    const el = Sw.el;

    /**
     * The url of a ServiceManager api.
     * @param {string} name - The api, ex: "AddHomeCustomCard".
     * @returns {string} The absolute url.
     */
    function apiUrl(name) {
        return new URL("Api/" + name, Sw.Url.Root).href;
    }

    /**
     * A url of this site relative to its root ("Api/debug/ProblemsTable", "explore/table.html?q=..."), the form the server stores.
     * @param {string} url - A url (absolute, or relative to the page).
     * @returns {?string} The path, null when the url is not on this site (or is the root itself).
     */
    function rootPath(url) {
        let abs;
        try {
            abs = new URL(url, window.location.href);
        }
        catch {
            return null;
        }
        const root = new URL(Sw.Url.Root);
        if (abs.origin !== root.origin || !abs.pathname.startsWith(root.pathname))
            return null;
        const rel = abs.pathname.substring(root.pathname.length) + abs.search;
        return rel ? rel : null;
    }

    /** @type {number[]} The widths and heights a home card can have, in cells (as app/homecards.js homeCellSteps). */
    const cellSteps = [1, 2, 4, 8, 16];

    /**
     * A size range with valid values (each one of cellSteps, the minimums not above the maximums, the default inside).
     * @param {?object} r - The suggested range {W, H, MinW, MaxW, MinH, MaxH}.
     * @returns {{W: number, H: number, MinW: number, MaxW: number, MinH: number, MaxH: number}} The range (default 2x4: widths 1 - 4, heights 2 - 8).
     */
    function sizeRange(r) {
        const def = { W: 2, H: 4, MinW: 1, MaxW: 4, MinH: 2, MaxH: 8 };
        const res = {};
        for (const k of Object.keys(def))
            res[k] = r && cellSteps.includes(r[k]) ? r[k] : def[k];
        if (res.MinW > res.MaxW)
            [res.MinW, res.MaxW] = [res.MaxW, res.MinW];
        if (res.MinH > res.MaxH)
            [res.MinH, res.MaxH] = [res.MaxH, res.MinH];
        res.W = Math.min(res.MaxW, Math.max(res.MinW, res.W));
        res.H = Math.min(res.MaxH, Math.max(res.MinH, res.H));
        return res;
    }

    /**
     * The size choices of one direction: the steps the card may take (a Sw.SegmentedRange) and its default step (a Sw.Segmented whose
     * steps outside the range are disabled; the default moves into the range when the range changes). Both have the same steps, one
     * above the other.
     * @param {object} o - What it is.
     * @param {number} o.Min - The smallest step.
     * @param {number} o.Max - The largest step.
     * @param {number} o.Value - The default step.
     * @param {string} o.RangeLabel - The accessible name of the range.
     * @param {string} o.MinLabel - The name of its lower grip.
     * @param {string} o.MaxLabel - The name of its upper grip.
     * @param {string} o.DefaultLabel - The accessible name of the default.
     * @param {function(number): string} o.Text - A step for people ("4 columns").
     * @param {string} o.Outside - Why a default step outside the range can't be chosen.
     * @returns {{Range: object, Default: object, Get: function(): {Min: number, Max: number, Value: number}}} The controls.
     */
    function sizeChoice(o) {
        const items = cellSteps.map(n => ({ Value: n, Text: String(n), Title: o.Text(n) }));
        const def = new Sw.Segmented({ Items: items, Value: o.Value, AriaLabel: o.DefaultLabel, Class: "HomeAddSteps" });
        /**
         * Disable the default steps outside the range and move the default into it.
         * @param {{Min: number, Max: number}} r - The range.
         */
        const limit = r => {
            def.Items.forEach((it, i) => {
                const out = it.Value < r.Min || it.Value > r.Max;
                it.Disabled = out ? o.Outside : false;
                Sw.Disabled.Set(def.Buttons[i], out, out ? o.Outside : undefined);
            });
            const v = def.Get();
            if (v < r.Min || v > r.Max)
                def.Set(Math.min(r.Max, Math.max(r.Min, v)), true);
        };
        const range = new Sw.SegmentedRange({
            Items: items, Value: { Min: o.Min, Max: o.Max }, AriaLabel: o.RangeLabel, MinLabel: o.MinLabel, MaxLabel: o.MaxLabel,
            Class: "HomeAddSteps", OnChange: limit,
        });
        limit(range.Get());
        return {
            Range: range, Default: def,
            Get: () => Object.assign({ Value: def.Get() }, range.Get()),
        };
    }

    /** @type {?Promise<?{CanAdd: boolean, CanGlobal: boolean, MaxTitle: number}>} The rights of the user (asked once per page). */
    let rights = null;

    /**
     * What the signed in user may do (ServiceManager Api/GetHomeCustomCardRights), asked once per page.
     * @returns {Promise<?{CanAdd: boolean, CanGlobal: boolean, MaxTitle: number}>} The rights, null without the api or when signed out.
     */
    function getRights() {
        if (!rights)
            rights = Sw.Net.Get(apiUrl("GetHomeCustomCardRights"), { NoNavigate: true, Detached: true })
                .then(r => r && typeof r === "object" ? r : null, e => {
                    console.info("Add to home page: not available: " + Sw.ErrorMessage(e));
                    return null;
                });
        return rights;
    }

    /**
     * May the user add cards to the home page (the api exists and the user is signed in)? No request when the access is known.
     * @returns {Promise<boolean>}
     */
    async function available() {
        try {
            if ((await Sw.Access.CanCall(apiUrl("AddHomeCustomCard"))) === false)
                return false;
        }
        catch {
            return false;
        }
        const r = await getRights();
        return !!(r && r.CanAdd);
    }

    /**
     * Ask for the name of a new home card (and "Global" for an administrator), then add it.
     * @param {object} card - The card.
     * @param {string} card.Kind - How the home page draws it: "Table" or "Chart".
     * @param {string} card.Title - The suggested name (the user can change it).
     * @param {string[]} card.Data - The urls of the data it shows (absolute or relative to the page; only urls of this site).
     * @param {string} card.Open - The page the link in the head of the card opens (absolute or relative to the page).
     * @param {object} [card.Config] - What the kind needs to draw it (stored as json).
     * @param {object} [card.Size] - The suggested sizes in cells of the home page {W, H, MinW, MaxW, MinH, MaxH} (each 1, 2, 4, 8 or 16;
     *   W x H the default size): the page estimates them from its content (the user can change them).
     * @param {string} [card.Icon] - The icon of the dialog (a Sw.Icon name).
     * @returns {Promise<?object>} The added card (ServiceManager.HomeCustomCard), null when cancelled.
     */
    async function show(card) {
        const r = await getRights();
        if (!r || !r.CanAdd) {
            Sw.Fail(_TF("Cards can't be added to the home page here: sign in, or ask an administrator to turn on the service manager.", "Message when the Add to home page command can't be used (signed out, or the server has no service manager)"));
            return null;
        }
        const data = (card.Data || []).map(rootPath);
        const open = rootPath(card.Open);
        if (!data.length || data.some(x => !x) || !open) {
            console.warn("Sw.HomeAdd.Show: the data and page urls must be urls of this site", card);
            Sw.Fail(_TF("This view can't be added to the home page.", "Message when a page offers Add to home page for data that is not on this site"));
            return null;
        }
        const max = r.MaxTitle > 0 ? r.MaxTitle : 80;
        const suggested = String(card.Title || "").replace(/\s+/g, " ").trim().substring(0, max);
        const name = new Sw.TextBox({
            Label: _TF("Name", "Label of the name field of the dialog that adds a card to the home page"),
            Value: suggested,
            MaxLength: max,
            Required: _TF("Give the card a name", "Error under the empty name field of the dialog that adds a card to the home page"),
            Hint: _TF("Shown as the title of the card.", "Hint under the name field of the dialog that adds a card to the home page"),
        });
        const global = r.CanGlobal ? new Sw.Toggle({
            Label: _TF("Show for every user (global)", "Switch in the dialog that adds a card to the home page: make the card a global card"),
            Title: _TF("Every user who may read this data gets the card. Only administrators can delete it.", "Tool tip of the global switch in the dialog that adds a card to the home page"),
        }) : null;
        await Sw.Net.IncludeCss(null, new URL("app/homeadd.css", Sw.Url.Root).href, true);
        const size = sizeRange(card.Size);
        const colText = n => n === 1
            ? _TF("1 column", "A width of a card of the home page: one column of the page")
            : _T("{0} columns", n, "A width of a card of the home page in columns of the page, ex: 4 columns. {0} is the number (2, 4, 8 or 16)");
        const rowText = n => n === 1
            ? _TF("1 row", "A height of a card of the home page: one row of the page")
            : _T("{0} rows", n, "A height of a card of the home page in rows of the page, ex: 4 rows. {0} is the number (2, 4, 8 or 16)");
        const widths = sizeChoice({
            Min: size.MinW, Max: size.MaxW, Value: size.W, Text: colText,
            RangeLabel: _TF("Widths the card may take, in columns", "Accessible name of the range of widths in the dialog that adds a card to the home page"),
            MinLabel: _TF("Smallest width", "Accessible name of the lower grip of the range of widths in the dialog that adds a card to the home page"),
            MaxLabel: _TF("Largest width", "Accessible name of the upper grip of the range of widths in the dialog that adds a card to the home page"),
            DefaultLabel: _TF("Default width, in columns", "Accessible name of the default width choice in the dialog that adds a card to the home page"),
            Outside: _TF("Outside the widths the card may take", "Reason why a default width is disabled in the dialog that adds a card to the home page"),
        });
        const heights = sizeChoice({
            Min: size.MinH, Max: size.MaxH, Value: size.H, Text: rowText,
            RangeLabel: _TF("Heights the card may take, in rows", "Accessible name of the range of heights in the dialog that adds a card to the home page"),
            MinLabel: _TF("Smallest height", "Accessible name of the lower grip of the range of heights in the dialog that adds a card to the home page"),
            MaxLabel: _TF("Largest height", "Accessible name of the upper grip of the range of heights in the dialog that adds a card to the home page"),
            DefaultLabel: _TF("Default height, in rows", "Accessible name of the default height choice in the dialog that adds a card to the home page"),
            Outside: _TF("Outside the heights the card may take", "Reason why a default height is disabled in the dialog that adds a card to the home page"),
        });
        /**
         * A row of the size grid: its label (the controls have their own accessible names) and its control.
         * @param {string} text - The label.
         * @param {object} ctl - The control.
         * @returns {HTMLElement[]} The cells.
         */
        const sizeRow = (text, ctl) => [el("span.HomeAddSizeLabel", { text, attrs: { "aria-hidden": "true" } }), ctl.E];
        const sizeBox = el("div.HomeAddSize", { attrs: { role: "group", "aria-labelledby": "HomeAddSizeTitle", "aria-describedby": "HomeAddSizeHint" } },
            el("div.sw-field-label", { id: "HomeAddSizeTitle", text: _TF("Size on the home page", "Label of the size choices in the dialog that adds a card to the home page") }),
            el("div.HomeAddSizeGrid", null,
                ...sizeRow(_TF("Widths", "Label of the range of widths (in columns) in the dialog that adds a card to the home page"), widths.Range),
                ...sizeRow(_TF("Default", "Label of the default width in the dialog that adds a card to the home page"), widths.Default),
                ...sizeRow(_TF("Heights", "Label of the range of heights (in rows) in the dialog that adds a card to the home page"), heights.Range),
                ...sizeRow(_TF("Default", "Label of the default height in the dialog that adds a card to the home page"), heights.Default)),
            el("div.sw-field-hint", { id: "HomeAddSizeHint", text: _TF("In columns and rows of the home page. Users pick a size in these ranges; a phone shows two columns.", "Hint under the size choices in the dialog that adds a card to the home page") }));
        const content = el("div.sw-stack.HomeAddForm", null,
            el("p.sw-dialog-text", { text: _TF("The card shows this data with the current filters, order and columns. The link in its head opens the full view.", "Text of the dialog that adds a card to the home page") }),
            name.E,
            sizeBox,
            global ? new Sw.Field({ Control: global, Hint: _TF("Every user who may read this data gets the card. Only administrators can delete it.", "Tool tip of the global switch in the dialog that adds a card to the home page") }).E : null);
        return Sw.Dialog.Show({
            Title: _TF("Add to home page", "Title of the dialog that adds a card to the home page"),
            Icon: card.Icon || "home",
            Id: "home.add",
            Content: content,
            OnShow: () => name.Focus(true),
            Buttons: [
                { Text: _TF("Cancel", "Button of the dialog that adds a card to the home page: close without adding"), Dismiss: true },
                {
                    Text: _TF("Add card", "Button of the dialog that adds a card to the home page"), Kind: "primary", Icon: "plus",
                    OnClick: async close => {
                        if (name.Validate())
                            return false;
                        const title = String(name.Get() || "").trim();
                        let added;
                        try {
                            added = await Sw.Net.Send(apiUrl("AddHomeCustomCard"), {
                                Kind: card.Kind, Title: title, Global: !!(global && global.Get()), Data: data, Open: open,
                                Config: card.Config === undefined || card.Config === null ? null : JSON.stringify(card.Config),
                                Size: (() => {
                                    const w = widths.Get();
                                    const h = heights.Get();
                                    return { W: w.Value, H: h.Value, MinW: w.Min, MaxW: w.Max, MinH: h.Min, MaxH: h.Max };
                                })(),
                            });
                        }
                        catch (e) {
                            Sw.Fail(_T("The card was not added: {0}", Sw.ErrorMessage(e), "Message when adding a card to the home page failed. {0} is the reason"));
                            return false;
                        }
                        Sw.Toast(_T("\"{0}\" is on your home page", title, "Message after a card was added to the home page. {0} is the name of the card"), { Kind: "success" });
                        close(added || true);
                        return false;
                    },
                },
            ],
        });
    }

    /**
     * @namespace Sw.HomeAdd - add custom cards to the home page (see the file header).
     */
    Sw.HomeAdd = {
        /** May the user add cards (see available). */
        Available: available,
        /** Ask for the name and add a card (see show). */
        Show: show,
        /** A url of this site relative to its root (see rootPath). */
        RootPath: rootPath,
    };
})();
