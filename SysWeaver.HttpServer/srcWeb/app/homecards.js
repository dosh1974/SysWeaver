/**
 * @file homecards.js - the card dashboard of the home page (app/Home.html; home.js defines the built-in cards and starts it).
 *
 * Every part of the home page below the header is a card in one grid (section.HomeDash): built-in cards (home.js) and cards that services
 * supply as plugins (srcData/Plugins/Home/<Name>.js + <Name>.json in the assembly of a service, listed by `Api/HomeCardPlugins`, the script
 * from `Api/HomeCard.js?"<Name>"`; the script defines the global function `swHomeCard_<Name>(ctx)`, see app/README.md "Home card plugins").
 *
 * The grid is made of cells: a power of two columns at least `--home-col` wide (as many as fit: 2 on a phone, 4 on a laptop, 8 on a wide
 * screen) and rows of `--home-row`. Every card size in cells, "<columns>x<rows>", is a power of two each way (1, 2, 4, 8 or 16: 1x2 a KPI
 * tile, 2x4 a list ...), so cards tile the grid without gaps. A card supports a range of widths and heights (HomeCardDef.Size: MinW - MaxW
 * x MinH - MaxH) and has a default size; the user picks a width and a height in that range. A size wider than the grid has columns now
 * becomes the widest size of the card that fits (else as wide as the grid). The cards flow in the user's order and later cards fill the
 * gaps (grid-auto-flow: dense). Content that doesn't fit its card scrolls (both ways).
 *
 * The user arranges the dashboard:
 *  - hide a card or change its size: its menu (right click, the Menu key / Shift+F10 in the card, a long press on touch, or a click on the
 *    free area of the card) has "Hide card" (a toast offers Undo) and "Size" (a width and a height); with a mouse the corner handle of a
 *    card resizes it (drag: it snaps to the sizes of the card; a click opens the size menu);
 *  - reorder: drag a card (mouse / pen: press and move; touch: a long press lifts the card, then move it; a long press without moving
 *    opens the menu), or "Move earlier / later / to the start / to the end" in the menu;
 *  - "Manage" (page header) opens a dialog with every card: search, sort (dashboard order, name, source), a check box per card to show
 *    it, its width and height, and a drag handle to reorder (also Up / Down on the focused handle).
 * Custom cards: a user makes a card from a page ("Add to home page" on a table or a chart, app/homeadd.js); the server keeps them
 * (`Api/GetHomeCustomCards`, ServiceManager: the user's own cards and the global cards, only those whose data the user may read). Each
 * has a kind (homeCustomKinds: "Table" draws the table with Sw.Table in its Static mode, "Chart" the live chart with
 * Sw.Chart.AddFromParams; their scripts and styles load when the first such card is shown) and the sizes its maker chose; the link in its
 * head ("Open table" / "Open chart") opens the page it was made from (with its filters, order and columns), and its menu and the Manage
 * dialog can delete it (a global card: Admin or Debug role only).
 * The layout (the order, the hidden cards and the chosen sizes) is stored per application and user on the server (`Api/GetHomeLayout` /
 * `Api/SetHomeLayout`, ServiceManager, KeyValueStore.UserApp) and cached in localStorage (`SysWeaver.Home.Layout.<nick>`) for the first
 * paint; without the server apis (or signed out) it is kept in localStorage only. The cards that had content on the last visit are
 * remembered (`SysWeaver.Home.Shown.<nick>`: id -> size), so their place is reserved from the first paint (UX guide LAY-1) and filled in place.
 *
 * Globals defined: HomeCardContext, HomeDashboard, homeSortable, homeCellSteps, homeParseSize, homeSizeRange, homeCardSizes, homeColsText,
 * homeRowsText, homeTrend, homeCustomKinds.
 */

/**
 * The sizes a card supports in cells (every power of two from MinW to MaxW columns and from MinH to MaxH rows) and its default size W x H.
 * @typedef {{W: number, H: number, MinW: number, MaxW: number, MinH: number, MaxH: number}} HomeSizeRange
 */

/**
 * A card of the home page (built in, or a plugin: the plugin's json gives the Title, Desc, Icon, Size, Show and Order, its script the rest).
 * @typedef {object} HomeCardDef
 * @property {string} Id - The id of the card: built-in "Home.<Name>", a plugin card "P.<plugin name>".
 * @property {string} Title - The name of the card (Manage dialog, menus).
 * @property {string} [Desc] - One line about what it shows (Manage dialog).
 * @property {string} [Icon] - A Sw.Icon name (Manage dialog).
 * @property {HomeSizeRange} [Size] - The sizes the card supports and its default size (default 2x4: widths 1 - 4, heights 2 - 8). A
 *   phone has two columns: a wider card is shown two columns wide there.
 * @property {boolean} [Show] - False: hidden until the user shows it (a new user, a card the user's layout doesn't list); default true.
 * @property {number} [Order] - The default place (lower first; built-in cards 100 - 900, plugins 1000 by default).
 * @property {function(HomeCardContext): (boolean|Promise<boolean>)} [Available] - May the user have the card (ex: the access to its api)?
 *   Unavailable cards are left out, also in the Manage dialog.
 * @property {function(HomeCardContext): (HTMLElement|{E: HTMLElement}|null|Promise<HTMLElement|{E: HTMLElement}|null>)} Create - Build the
 *   card (an element: a .sw-card, Sw.Card(...).E, Sw.Kpi(...).E ...) for ctx.Size; null: nothing to show now (the place goes away).
 * @property {function(): HTMLElement} [Skeleton] - The reserved card while it loads (default: a card with skeleton lines).
 * @property {HomeCustomCard} [Custom] - A custom card (made by a user from a page): the server's card (it can be deleted).
 */

/**
 * A custom card of the home page (C# ServiceManager.HomeCustomCard, from `Api/GetHomeCustomCards`).
 * @typedef {{Id: string, Kind: string, Title: string, Global: boolean, Data: string[], Open: string, Config: ?string, Size: ?HomeSizeRange, CanDelete: boolean}} HomeCustomCard
 */

/**
 * A home card plugin of a running service (C# ServiceManager.PluginInfo).
 * @typedef {{Name: string, Title: string, Desc: ?string, Icon: ?string, Show: boolean, Size: HomeSizeRange, Order: number, Tip: string, Assembly: string, Services: string[], Script: string}} HomeCardPluginInfo
 */

/**
 * A card size in cells.
 * @typedef {{W: number, H: number, Key: string}} HomeCardSize
 */

/** @type {number[]} The widths and heights a card can have, in cells: powers of two. */
const homeCellSteps = [1, 2, 4, 8, 16];

/**
 * Parse a card size.
 * @param {string} s - "<columns>x<rows>", ex: "2x4" (each a power of two from 1 to 16).
 * @returns {?HomeCardSize} The size, null when it is not valid.
 */
function homeParseSize(s) {
    const m = /^(\d{1,2})x(\d{1,2})$/i.exec(String(s || "").trim());
    if (!m)
        return null;
    const w = +m[1];
    const h = +m[2];
    return homeCellSteps.includes(w) && homeCellSteps.includes(h) ? { W: w, H: h, Key: w + "x" + h } : null;
}

/**
 * The size range of a card (HomeCardDef.Size, a plugin's json, a custom card), checked: values that are no power of two from 1 to 16 take
 * the defaults (2x4: widths 1 - 4, heights 2 - 8), a minimum above its maximum is swapped, the default is moved into the range.
 * @param {?HomeSizeRange} r - The range.
 * @returns {HomeSizeRange} The range.
 */
function homeSizeRange(r) {
    const def = { W: 2, H: 4, MinW: 1, MaxW: 4, MinH: 2, MaxH: 8 };
    const res = {};
    for (const k of Object.keys(def))
        res[k] = r && homeCellSteps.includes(r[k]) ? r[k] : def[k];
    if (res.MinW > res.MaxW)
        [res.MinW, res.MaxW] = [res.MaxW, res.MinW];
    if (res.MinH > res.MaxH)
        [res.MinH, res.MaxH] = [res.MaxH, res.MinH];
    res.W = Math.min(res.MaxW, Math.max(res.MinW, res.W));
    res.H = Math.min(res.MaxH, Math.max(res.MinH, res.H));
    return res;
}

/**
 * The sizes a card supports: every width and height of its range (homeSizeRange).
 * @param {?HomeCardDef} def - The card.
 * @returns {HomeCardSize[]} The sizes, the default first.
 */
function homeCardSizes(def) {
    const r = homeSizeRange(def ? def.Size : null);
    const res = [homeParseSize(r.W + "x" + r.H)];
    for (const w of homeCellSteps)
        for (const h of homeCellSteps)
            if (w >= r.MinW && w <= r.MaxW && h >= r.MinH && h <= r.MaxH && !(w === r.W && h === r.H))
                res.push(homeParseSize(w + "x" + h));
    return res;
}

/**
 * A width for people: "2 columns".
 * @param {number} w - The width in columns.
 * @returns {string} The text.
 */
function homeColsText(w) {
    return w === 1
        ? _TF("1 column", "A width of a card of the home page: one column of the page")
        : _T("{0} columns", w, "A width of a card of the home page in columns of the page, ex: 4 columns. {0} is the number (2, 4, 8 or 16)");
}

/**
 * A height for people: "4 rows".
 * @param {number} h - The height in rows.
 * @returns {string} The text.
 */
function homeRowsText(h) {
    return h === 1
        ? _TF("1 row", "A height of a card of the home page: one row of the page")
        : _T("{0} rows", h, "A height of a card of the home page in rows of the page, ex: 4 rows. {0} is the number (2, 4, 8 or 16)");
}

/**
 * A small sparkline (svg area + line) of the last values, drawn over the full width and scaled to the range of the values (a steady
 * value is a line in the middle).
 * @param {object} [o] - Options.
 * @param {number} [o.Max] - The most values kept (default 60).
 * @param {string} [o.Label] - The accessible name.
 * @returns {{E: SVGElement, Push: function(number):void, Values: number[]}} The sparkline.
 */
function homeTrend(o) {
    o = o || {};
    const max = o.Max > 1 ? o.Max | 0 : 60;
    const ns = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(ns, "svg");
    svg.setAttribute("class", "HomeTrend");
    svg.setAttribute("viewBox", "0 0 100 24");
    svg.setAttribute("preserveAspectRatio", "none");
    svg.setAttribute("role", "img");
    if (o.Label)
        svg.setAttribute("aria-label", o.Label);
    const area = document.createElementNS(ns, "path");
    area.setAttribute("class", "HomeTrendArea");
    const line = document.createElementNS(ns, "path");
    line.setAttribute("class", "HomeTrendLine");
    line.setAttribute("vector-effect", "non-scaling-stroke");
    svg.append(area, line);
    const values = [];
    /** Draw the values (the newest right). */
    const draw = () => {
        const n = values.length;
        if (n < 2) {
            area.setAttribute("d", "");
            line.setAttribute("d", "");
            return;
        }
        const hi = Math.max(...values);
        const lo = Math.min(...values);
        const range = hi - lo;
        const step = 100 / (n - 1);
        const pts = values.map((v, i) => [i * step, range > 0 ? 23 - ((v - lo) / range) * 21 : 12]);
        const d = pts.map((p, i) => (i ? "L" : "M") + p[0].toFixed(2) + " " + p[1].toFixed(2)).join(" ");
        line.setAttribute("d", d);
        area.setAttribute("d", d + " L100 24 L0 24 Z");
    };
    return {
        E: svg,
        Values: values,
        /**
         * Add a value.
         * @param {number} v - The value.
         */
        Push(v) {
            values.push(+v || 0);
            while (values.length > max)
                values.shift();
            draw();
        },
    };
}

/**
 * A kind of custom card: how the home page draws the cards users make from pages (HomeCustomCard.Kind).
 * @typedef {object} HomeCustomKind
 * @property {string} Icon - The icon (Manage dialog).
 * @property {string} Desc - One line about the kind (Manage dialog).
 * @property {string} OpenText - The text of the link in the head of the card that opens the page the card was made from.
 * @property {HomeSizeRange} Size - The sizes of a card whose maker chose none.
 * @property {string[]} Scripts - The scripts it needs, relative to the site root, loaded in order before the first card is drawn.
 * @property {string[]} Styles - The style sheets it needs, relative to the site root.
 * @property {function(HomeCardContext, HomeCustomCard, object, HTMLElement): Promise<void>} Draw - Draw the content into the body of the
 *   card (the element has the height of the card body) from the configuration of the card; stop it with ctx.OnDispose. The data is
 *   read from card.Data[0] only (a url of this site the server checked, also for the user's right to read it), never from the
 *   configuration.
 */

/**
 * The kinds of custom cards (see HomeCustomKind); a card of another kind is left out (a console note).
 * @type {Object<string, HomeCustomKind>}
 */
const homeCustomKinds = {
    Table: {
        Icon: "table",
        OpenText: _TF("Open table", "Link in the head of a home page card that shows a table: opens the table page"),
        Desc: _TF("A table added from its page: the rows that fit, with its filters, order and columns", "Description of a home page card that shows a table a user added from its page"),
        Size: { W: 4, H: 4, MinW: 2, MaxW: 16, MinH: 2, MaxH: 16 },
        Scripts: ["explore/table.js"],
        Styles: ["explore/table.css"],
        async Draw(ctx, card, cfg, host) {
            const t = await Sw.Table.Create({
                Url: new URL(card.Data[0], Sw.Url.Root).href, Element: host, Static: true, Name: card.Title,
                Param: cfg.Param === null || cfg.Param === undefined ? undefined : cfg.Param,
                State: cfg.State ? JSON.stringify(cfg.State) : undefined,
                ColPrefs: cfg.Cols && typeof cfg.Cols === "object" ? cfg.Cols : {},
            });
            ctx.OnDispose(() => t.Destroy());
        },
    },
    Chart: {
        Icon: "chart",
        OpenText: _TF("Open chart", "Link in the head of a home page card that shows a chart: opens the chart page"),
        Desc: _TF("A chart added from its page: the live chart with its type, order and colors", "Description of a home page card that shows a chart a user added from its page"),
        Size: { W: 4, H: 4, MinW: 2, MaxW: 16, MinH: 4, MaxH: 16 },
        Scripts: ["chart/external/chart.js", "chart/external/chartjs_plugin_datalabels.js", "chart/chart.js"],
        Styles: ["chart/chart.css"],
        async Draw(ctx, card, cfg, host) {
            //  (the card shows the title: none inside the chart; the card is the background; no axis titles in the small card unless
            //  the view asks for them)
            const view = Object.assign({ axistitles: "false" }, cfg.View && typeof cfg.View === "object" ? cfg.View : {}, { title: "false", transparent: "true" });
            const e = await Sw.Chart.AddFromParams(new URL(card.Data[0], Sw.Url.Root).href, host, cfg.Params ?? null, view);
            const v = e.SwChart;
            ctx.OnDispose(() => v && v.Destroy());
            if (ctx.Disposed && v)
                v.Destroy();
        },
    },
};

/** @type {Map<string, Promise<void>>} The files of the custom card kinds that are loading or loaded (by kind). */
const homeCustomFiles = new Map();

/**
 * Load the scripts (in order) and style sheets of a custom card kind, once.
 * @param {string} name - The kind.
 * @param {HomeCustomKind} kind - The kind.
 * @returns {Promise<void>} Rejects when a script failed to load.
 */
function homeLoadKind(name, kind) {
    let p = homeCustomFiles.get(name);
    if (!p) {
        p = (async () => {
            for (const css of kind.Styles)
                Sw.Net.IncludeCss(null, new URL(css, Sw.Url.Root).href, true);
            for (const js of kind.Scripts) {
                const r = await Sw.Net.IncludeJs(null, new URL(js, Sw.Url.Root).href, true);
                if (!r || r.error)
                    throw new Error(r && r.error ? r.error : js);
            }
        })();
        homeCustomFiles.set(name, p);
        p.catch(() => homeCustomFiles.delete(name));
    }
    return p;
}

/**
 * The card definition of a custom card (null for a kind this page doesn't know).
 * @param {HomeCustomCard} card - The card.
 * @param {number} i - Its place in the server's list (the default order: after the built-in and plugin cards).
 * @returns {?HomeCardDef} The definition.
 */
function homeCustomDef(card, i) {
    const kind = card && Object.prototype.hasOwnProperty.call(homeCustomKinds, card.Kind) ? homeCustomKinds[card.Kind] : null;
    if (!kind) {
        console.info("Home: a custom card of an unknown kind is left out: " + (card && card.Kind));
        return null;
    }
    let cfg = {};
    try {
        cfg = card.Config ? JSON.parse(card.Config) || {} : {};
    }
    catch (e) {
        console.warn("Home: the custom card \"" + card.Id + "\" has a configuration that is not valid json: " + e);
        return null;
    }
    //  (only cards with a data url of this site; only pages of this site open from a card)
    if (!Array.isArray(card.Data) || !card.Data.length || !Sw.Url.SafeSameOrigin(new URL(String(card.Data[0]), Sw.Url.Root).href)) {
        console.warn("Home: the custom card \"" + card.Id + "\" has no data url of this site");
        return null;
    }
    const open = Sw.Url.SafeSameOrigin(new URL(String(card.Open || ""), Sw.Url.Root).href);
    return {
        Id: card.Id, Title: String(card.Title || card.Kind), Desc: kind.Desc, Icon: kind.Icon, Size: homeSizeRange(card.Size || kind.Size), Show: true,
        Order: 2000 + i, Custom: card,
        async Create(ctx) {
            await homeLoadKind(card.Kind, kind);
            const host = Sw.el("div.HomeCustomBody");
            //  (the link in the head opens the page the card was made from, with its view; the table / chart in the card is not interactive)
            const c = Sw.Card({
                Title: ctx.Title, Class: "HomeCard HomeCustom HomeCustom" + card.Kind, Flush: true, Body: host,
                Tools: open ? [{
                    Text: kind.OpenText, Kind: "link",
                    Title: _T("Open {0} with its filters and order", ctx.Title, "Tool tip of the link in the head of a home page card that a user made from a table or chart page: it opens that page. {0} is the name of the card"),
                    OnClick: () => ctx.Navigate(open),
                }] : [],
            });
            if (card.Global)
                c.SubE.textContent = _TF("For every user", "Line next to the title of a global home page card (an administrator added it for every user)");
            //  (drawn once the card is in its place: the table fits the rows to the height of the card body)
            requestAnimationFrame(() => {
                if (!ctx.Disposed)
                    kind.Draw(ctx, card, cfg, host).catch(e => {
                        console.warn("Home: the custom card \"" + card.Id + "\" failed: " + Sw.ErrorMessage(e));
                        host.replaceChildren(Sw.StateView({ Kind: "error", Small: true, Title: _TF("This card could not be shown", "Title of a home page card whose content failed to load"), Text: Sw.ErrorMessage(e) }).E);
                    });
            });
            return c;
        },
    };
}

/**
 * The context of one card: what a card's Available and Create get (plugins: see app/README.md "Home card plugins").
 */
class HomeCardContext {
    /**
     * @param {HomeDashboard} dash - The dashboard.
     * @param {HomeCardDef} def - The card.
     * @param {?HomeCardPluginInfo} plugin - The plugin that supplied the card (null: built in).
     */
    constructor(dash, def, plugin) {
        /** @type {string} The card id. */
        this.Id = def.Id;
        /** @type {HomeCardDef} The card. */
        this.Def = def;
        /** @type {string} The title of the card (for a plugin: the title of its json, translated by the server). */
        this.Title = String(def.Title || "");
        /** @type {HomeCardSize} The size of the card now (columns x rows); it changes when the user picks another size or the grid gets
         *  narrower or wider (OnSize). */
        this.Size = homeCardSizes(def)[0];
        /** @type {?HomeCardPluginInfo} The plugin (null for a built-in card). */
        this.Plugin = plugin || null;
        /** @type {string} The plugin name ("" for a built-in card). */
        this.Name = plugin ? plugin.Name : "";
        /** @type {string} The root url of the site ("../" from app/). */
        this.Root = Sw.Url.Root;
        /** @type {?object} The app shell (Sw.Shell.App of the top window), null stand alone. */
        this.Shell = dash.Shell;
        /** @type {HTMLElement} The page (main.Home). */
        this.Main = dash.Main;
        /** @type {HomeDashboard} The dashboard (Rebuild(id), Hide(id) ...). */
        this.Dash = dash;
        /** @type {boolean} True when the card was hidden or the page left: stop updating. */
        this.Disposed = false;
        /** @type {Array<function():void>} */
        this._disposers = [];
        /** @type {Array<function(HomeCardContext):void>} */
        this._sizeFns = [];
        /** @type {Array<function():void>} The lists that FitList keeps fitted. */
        this._fits = [];
    }

    /**
     * The url of a server api.
     * @param {string} path - The api, ex: "debug/StatsValues".
     * @returns {string} The url ("../Api/debug/StatsValues").
     */
    Api(path) {
        return Sw.Url.Root + "Api/" + path;
    }

    /**
     * May the user call an api (no request when the access is known: Sw.Access.CanCall)?
     * @param {string} url - The url (ex: ctx.Api("debug/StatsValues")).
     * @returns {Promise<boolean>} False when refused or unknown.
     */
    async CanCall(url) {
        try {
            return (await Sw.Access.CanCall(url)) !== false;
        }
        catch {
            return false;
        }
    }

    /**
     * Get the answer of an api (GET without data, else POST json); never navigates to the sign in page, never makes a button busy.
     * @param {string} url - The url.
     * @param {any} [data] - The request data.
     * @returns {Promise<any>} The answer.
     */
    Get(url, data) {
        const opts = { NoNavigate: true, Detached: true };
        return data === undefined ? Sw.Net.Get(url, opts) : Sw.Net.Send(url, data, opts);
    }

    /**
     * The statistics of every system (ServiceManager `Api/debug/StatsValues`, Ops), one request shared by all cards (at most every 1.5 s).
     * @returns {Promise<Array<{System: string, Name: string, Value: any, Description: string}>|null>} The values, null without access.
     */
    Stats() {
        const c = HomeCardContext.StatsCache;
        const now = Date.now();
        if (c.P && now - c.T < 1500)
            return c.P;
        c.T = now;
        c.P = (async () => {
            const url = this.Api("debug/StatsValues");
            if (!(await this.CanCall(url)))
                return null;
            try {
                const r = await this.Get(url);
                return Array.isArray(r) ? r : null;
            }
            catch (e) {
                console.info("Home: statistics not loaded: " + Sw.ErrorMessage(e));
                return null;
            }
        })();
        return c.P;
    }

    /**
     * A value of the statistics.
     * @param {Array<{System: string, Name: string, Value: any}>|null} stats - The statistics (Stats()).
     * @param {string} system - The system, ex: "HttpServer".
     * @param {string} name - The name, ex: "Requests per second".
     * @param {any} [missing] - The value when there is no such statistic.
     * @returns {any} The value.
     */
    Stat(stats, system, name, missing) {
        const s = stats ? stats.find(x => x.System === system && x.Name === name) : null;
        return s ? s.Value : missing;
    }

    /**
     * Run a function every ms milliseconds (not at once) while the card is shown and the page is visible; stops when the card is hidden.
     * @param {number} ms - The interval (at least 500).
     * @param {function(HomeCardContext): (void|Promise<void>)} fn - The update.
     * @returns {function():void} Stops it.
     */
    Every(ms, fn) {
        ms = Math.max(500, (+ms) || 5000);
        let timer = 0;
        let stopped = false;
        const tick = async () => {
            timer = 0;
            if (stopped || this.Disposed)
                return;
            if (!document.hidden) {
                try {
                    await fn(this);
                }
                catch (e) {
                    console.warn("Home card \"" + this.Id + "\": the update failed: " + Sw.ErrorMessage(e));
                }
            }
            if (!stopped && !this.Disposed)
                timer = setTimeout(tick, ms);
        };
        const stop = () => {
            stopped = true;
            clearTimeout(timer);
        };
        this.OnDispose(stop);
        timer = setTimeout(tick, ms);
        return stop;
    }

    /**
     * Run a function when the card is hidden or rebuilt.
     * @param {function():void} fn - The clean up.
     */
    OnDispose(fn) {
        if (this.Disposed)
            fn();
        else
            this._disposers.push(fn);
    }

    /** Stop the card (hidden, rebuilt): the OnDispose functions run once. */
    Dispose() {
        if (this.Disposed)
            return;
        this.Disposed = true;
        for (const f of this._disposers.splice(0))
            try {
                f();
            }
            catch (e) {
                console.warn("Home card \"" + this.Id + "\": dispose failed: " + Sw.ErrorMessage(e));
            }
    }

    /**
     * Run a function when the size of the card changes (another size picked, the grid got narrower or wider); `ctx.Size` is the new size.
     * Lists fitted with FitList follow by themselves.
     * @param {function(HomeCardContext): void} fn - The update.
     */
    OnSize(fn) {
        this._sizeFns.push(fn);
    }

    /**
     * Show only the items of a list that fit in the card (the others get `display: none`), now and whenever the card's size changes. The
     * items keep their order: after the first item that doesn't fit, none is shown.
     * @param {HTMLElement} list - The list (its children are the items) in the card.
     * @returns {function():void} Fits it again (ex: after items were added).
     */
    FitList(list) {
        const fit = () => {
            if (this.Disposed || !list.isConnected)
                return;
            const items = [...list.children];
            items.forEach(e => e.style.display = "");
            const slot = list.closest(".HomeSlot");
            const card = slot && slot.firstElementChild;
            if (!card || !card.contains(list))
                return;
            //  the lowest bottom: the content box of the card and of every clipping box between it and the list
            const win = list.ownerDocument.defaultView;
            let limit = Infinity;
            for (let e = list.parentElement; e; e = e.parentElement) {
                const cs = win.getComputedStyle(e);
                if (cs.overflowY !== "visible" || e === card)
                    limit = Math.min(limit, e.getBoundingClientRect().bottom - (parseFloat(cs.paddingBottom) || 0) - (parseFloat(cs.borderBottomWidth) || 0));
                if (e === card)
                    break;
            }
            let cut = false;
            for (const e of items) {
                if (!cut && e.getBoundingClientRect().bottom > limit + 0.5)
                    cut = true;
                if (cut)
                    e.style.display = "none";
            }
        };
        this._fits.push(fit);
        if (list.isConnected)
            fit();
        return fit;
    }

    /** (HomeDashboard) The card is in its place, or its place changed size: fit the lists again. */
    _Refit() {
        for (const f of this._fits)
            try {
                f();
            }
            catch (e) {
                console.warn("Home card \"" + this.Id + "\": fitting a list failed: " + Sw.ErrorMessage(e));
            }
    }

    /**
     * (HomeDashboard) The card got another size.
     * @param {HomeCardSize} z - The size.
     */
    _Resized(z) {
        if (this.Size && this.Size.Key === z.Key)
            return;
        this.Size = z;
        for (const f of this._sizeFns.slice())
            try {
                f(this);
            }
            catch (e) {
                console.warn("Home card \"" + this.Id + "\": OnSize failed: " + Sw.ErrorMessage(e));
            }
    }

    /**
     * Open a page (inside the shell: in its frame).
     * @param {string} url - The url (relative to app/).
     */
    Navigate(url) {
        Sw.Page.Navigate(url, "_self");
    }

    /**
     * A KPI tile with the look of the built-in tiles (home.js homeKpi).
     * @param {object} o - The homeKpi options (Icon, Label, Title, Url).
     * @returns {{E: HTMLElement, Value: HTMLElement, Unit: HTMLElement, Sub: HTMLElement}} The tile.
     */
    Kpi(o) {
        return homeKpi(o);
    }

    /**
     * A sparkline (homeTrend).
     * @param {object} [o] - {Max, Label}.
     * @returns {{E: SVGElement, Push: function(number):void, Values: number[]}} The sparkline.
     */
    Trend(o) {
        return homeTrend(o);
    }
}

/** @type {{T: number, P: ?Promise}} The shared statistics request of the cards. */
HomeCardContext.StatsCache = { T: 0, P: null };

/**
 * Make the items of a container reorderable by dragging, with the pointer (mouse, pen, touch) and in the container's own document
 * (the dialog of a framed page is in the top window). The dragged item follows the pointer, the others make room (an animated move);
 * near the edge of the scroll area it scrolls; Escape puts it back.
 *  - Mouse / pen: press and move past 6 px.
 *  - Touch: a long press (o.LongPress ms) lifts the item, then it follows the finger (the page does not scroll meanwhile); a long press
 *    released without moving calls o.OnMenu. With o.Handle a press on the handle drags at once (the handle has `touch-action: none`).
 * @param {HTMLElement} container - The parent of the items.
 * @param {object} o - Options.
 * @param {string} o.Item - The selector of the items (children of the container).
 * @param {string} [o.Handle] - Only a press on this part of an item drags it.
 * @param {function(PointerEvent, HTMLElement): boolean} [o.CanStart] - False: this press does not drag.
 * @param {function(HTMLElement, ?HTMLElement, ?HTMLElement): void} o.OnDrop - The item was moved: the item, the item before and after it.
 * @param {function(PointerEvent, HTMLElement): void} [o.OnMenu] - A touch long press without moving.
 * @param {number} [o.LongPress] - The touch long press time (ms, default 450).
 * @returns {{Active: function():boolean, Dispose: function():void}} The state and the clean up.
 */
function homeSortable(container, o) {
    /** @type {?object} The press / drag in progress. */
    let st = null;
    /** @type {number} When the last drag or long press ended (the click that follows is not a click). */
    let endedAt = 0;
    /** @returns {HTMLElement[]} The visible items. */
    const items = () => [...container.children].filter(e => e.matches(o.Item) && !e.hidden);
    /** @returns {boolean} Reduced motion. */
    const reduced = () => !!(Sw.Motion && Sw.Motion.Reduced && Sw.Motion.Reduced());

    /**
     * The nearest scroll area of the container (the document when none).
     * @param {Document} doc
     * @returns {Element} The scroller.
     */
    const scroller = doc => {
        const win = doc.defaultView;
        for (let e = container.parentElement; e && e !== doc.body && e !== doc.documentElement; e = e.parentElement) {
            const s = win.getComputedStyle(e);
            if (/(auto|scroll)/.test(s.overflowY) && e.scrollHeight > e.clientHeight)
                return e;
        }
        return doc.scrollingElement || doc.documentElement;
    };

    /** Listen on the window of the container's document while a pointer is down. */
    const listen = on => {
        const win = st.Win;
        const f = on ? win.addEventListener : win.removeEventListener;
        f.call(win, "pointermove", move, true);
        f.call(win, "pointerup", up, true);
        f.call(win, "pointercancel", cancel, true);
        f.call(win, "keydown", key, true);
        f.call(win, "blur", blur);
    };

    /** A touch move while lifted: no scrolling. */
    const blockTouch = ev => {
        if (st && (st.Lifted || st.Dragging) && ev.cancelable)
            ev.preventDefault();
    };

    /** Pointer down on an item: remember it (touch: start the long press timer). */
    const down = ev => {
        if (st || !ev.isPrimary || ev.button !== 0)
            return;
        const t = Sw.IsElement(ev.target) ? ev.target : null;
        const item = t && t.closest(o.Item);
        if (!item || item.parentElement !== container)
            return;
        const handle = o.Handle ? t.closest(o.Handle) : null;
        if (o.Handle && (!handle || !item.contains(handle)))
            return;
        //  an inner long press control (a menu button, a context menu) keeps its long press
        if (ev.pointerType === "touch" && ev.SwLongPress && !handle)
            return;
        if (o.CanStart && !o.CanStart(ev, item))
            return;
        const doc = container.ownerDocument;
        st = {
            Id: ev.pointerId, Touch: ev.pointerType === "touch", Item: item, Target: t, Doc: doc, Win: doc.defaultView,
            X0: ev.clientX, Y0: ev.clientY, X: ev.clientX, Y: ev.clientY,
            Lifted: false, Dragging: false, Timer: 0, Last: null, Scroll: 0, Origin: null,
        };
        listen(true);
        if (st.Touch && !handle)
            st.Timer = st.Win.setTimeout(lift, o.LongPress || 450);
        else if (st.Touch)
            st.Lifted = true;
        if (st.Touch)
            doc.addEventListener("touchmove", blockTouch, { passive: false });
    };

    /** The long press time passed without a move: the item is lifted. */
    const lift = () => {
        if (!st)
            return;
        st.Timer = 0;
        st.Lifted = true;
        //  The long press is the card's now: the long press helpers inside it (a tool tip hint, a context menu) stop waiting (a cancel
        //  of another pointer id, which this sortable ignores)
        for (let e = st.Target; e && e !== container; e = e.parentElement)
            e.dispatchEvent(new st.Win.PointerEvent("pointercancel", { pointerId: -1, bubbles: false }));
        st.Item.classList.add("HomeSortLift");
        st.Doc.documentElement.classList.add("HomeSortingDoc");
        try {
            if (navigator.vibrate)
                navigator.vibrate(10);
        }
        catch {
        }
    };

    /** Start dragging: the item follows the pointer. */
    const start = () => {
        st.Dragging = true;
        const r = st.Item.getBoundingClientRect();
        st.GrabX = st.X0 - r.left;
        st.GrabY = st.Y0 - r.top;
        st.Origin = { Prev: st.Item.previousElementSibling, Parent: container };
        st.Item.classList.add("HomeSortDrag");
        container.classList.add("HomeSorting");
        st.Doc.documentElement.classList.add("HomeSortingDoc");
        try {
            st.Item.setPointerCapture(st.Id);
        }
        catch {
        }
    };

    /** Place the dragged item under the pointer (a translate from its place in the layout). */
    const follow = () => {
        const e = st.Item;
        e.style.transform = "";
        const r = e.getBoundingClientRect();
        e.style.transform = "translate(" + (st.X - st.GrabX - r.left) + "px, " + (st.Y - st.GrabY - r.top) + "px)";
    };

    /**
     * The item under a point (not the dragged one).
     * @returns {?HTMLElement}
     */
    const targetAt = (x, y) => {
        for (const e of items()) {
            if (e === st.Item)
                continue;
            const r = e.getBoundingClientRect();
            if (x >= r.left && x <= r.right && y >= r.top && y <= r.bottom)
                return e;
        }
        return null;
    };

    /**
     * Move the dragged item before or after a target; the other items glide to their new places.
     * @param {HTMLElement} target - The item under the pointer.
     */
    const moveTo = target => {
        const list = items();
        const from = list.indexOf(st.Item);
        const to = list.indexOf(target);
        if (from < 0 || to < 0)
            return;
        const others = list.filter(e => e !== st.Item);
        const before = others.map(e => e.getBoundingClientRect());
        if (to > from)
            target.after(st.Item);
        else
            target.before(st.Item);
        if (reduced())
            return;
        others.forEach((e, i) => {
            const r = e.getBoundingClientRect();
            const dx = before[i].left - r.left;
            const dy = before[i].top - r.top;
            if (!dx && !dy)
                return;
            e.style.transition = "none";
            e.style.transform = "translate(" + dx + "px, " + dy + "px)";
            void e.offsetWidth;
            e.style.transition = "transform var(--sw-dur-2, 180ms) ease";
            e.style.transform = "";
            const done = () => {
                e.style.transition = "";
                e.removeEventListener("transitionend", done);
            };
            e.addEventListener("transitionend", done);
        });
    };

    /** Scroll while the pointer is near the top or bottom of the scroll area (an animation frame loop). */
    const autoScroll = () => {
        if (!st || !st.Dragging || st.Scroll)
            return;
        const step = () => {
            st && (st.Scroll = 0);
            if (!st || !st.Dragging)
                return;
            const sc = scroller(st.Doc);
            const isDoc = sc === st.Doc.scrollingElement || sc === st.Doc.documentElement;
            const top = isDoc ? 0 : sc.getBoundingClientRect().top;
            const bottom = isDoc ? st.Win.innerHeight : sc.getBoundingClientRect().bottom;
            const edge = 48;
            let d = 0;
            if (st.Y < top + edge)
                d = -Math.ceil((top + edge - st.Y) / 4);
            else if (st.Y > bottom - edge)
                d = Math.ceil((st.Y - (bottom - edge)) / 4);
            if (!d)
                return;
            const was = sc.scrollTop;
            sc.scrollTop = was + d;
            if (sc.scrollTop === was)
                return;
            follow();
            const t = targetAt(st.X, st.Y);
            if (t && t !== st.Last) {
                moveTo(t);
                follow();
            }
            st.Last = t;
            st.Scroll = st.Win.requestAnimationFrame(step);
        };
        st.Scroll = st.Win.requestAnimationFrame(step);
    };

    /** Pointer move: start the drag past the threshold, follow, reorder. */
    const move = ev => {
        if (!st || ev.pointerId !== st.Id)
            return;
        st.X = ev.clientX;
        st.Y = ev.clientY;
        const d = Math.hypot(st.X - st.X0, st.Y - st.Y0);
        if (!st.Dragging) {
            if (st.Touch && !st.Lifted) {
                //  moved before the long press: the page scrolls, no drag
                if (d > 10)
                    end(ev, true);
                return;
            }
            if (d < 6)
                return;
            start();
        }
        ev.preventDefault();
        follow();
        const t = targetAt(st.X, st.Y);
        //  (a target is used once until the pointer leaves it: after the move it may still be under the pointer)
        if (t && t !== st.Last) {
            moveTo(t);
            follow();
        }
        st.Last = t;
        autoScroll();
    };

    /**
     * End the press: drop the item (or put it back when cancelled), or report a long press without a move.
     * @param {Event} ev - The event.
     * @param {boolean} cancelled - Escape, pointer cancel, lost focus.
     */
    const end = (ev, cancelled) => {
        if (!st)
            return;
        const s = st;
        st = null;
        s.Win.clearTimeout(s.Timer);
        if (s.Scroll)
            s.Win.cancelAnimationFrame(s.Scroll);
        const win = s.Win;
        const f = win.removeEventListener;
        f.call(win, "pointermove", move, true);
        f.call(win, "pointerup", up, true);
        f.call(win, "pointercancel", cancel, true);
        f.call(win, "keydown", key, true);
        f.call(win, "blur", blur);
        s.Doc.removeEventListener("touchmove", blockTouch, { passive: false });
        s.Doc.documentElement.classList.remove("HomeSortingDoc");
        const e = s.Item;
        e.classList.remove("HomeSortLift");
        if (s.Dragging) {
            endedAt = Date.now();
            try {
                if (e.hasPointerCapture && e.hasPointerCapture(s.Id))
                    e.releasePointerCapture(s.Id);
            }
            catch {
            }
            const moved = !cancelled && (e.previousElementSibling !== s.Origin.Prev);
            if (cancelled) {
                //  back where it was
                if (s.Origin.Prev && s.Origin.Prev.parentElement === container)
                    s.Origin.Prev.after(e);
                else
                    container.prepend(e);
            }
            //  glide into its place
            if (!reduced()) {
                e.style.transition = "transform var(--sw-dur-2, 180ms) ease";
                const done = () => {
                    e.style.transition = "";
                    e.classList.remove("HomeSortDrop");
                    e.removeEventListener("transitionend", done);
                };
                e.addEventListener("transitionend", done);
                e.classList.add("HomeSortDrop");
                setTimeout(done, 400);
            }
            e.style.transform = "";
            e.classList.remove("HomeSortDrag");
            container.classList.remove("HomeSorting");
            if (moved) {
                const list = items();
                const i = list.indexOf(e);
                o.OnDrop(e, i > 0 ? list[i - 1] : null, i >= 0 && i < list.length - 1 ? list[i + 1] : null);
            }
        }
        else if (s.Lifted && !cancelled && s.Touch && !(o.Handle && ev.target && Sw.IsElement(ev.target) && ev.target.closest(o.Handle))) {
            endedAt = Date.now();
            if (o.OnMenu)
                o.OnMenu(ev, e);
        }
    };

    /** Pointer up. */
    const up = ev => {
        if (st && ev.pointerId === st.Id)
            end(ev, false);
    };
    /** Pointer cancel (the browser took the pointer: a scroll, a gesture). */
    const cancel = ev => {
        if (st && ev.pointerId === st.Id)
            end(ev, true);
    };
    /** Escape puts the item back. */
    const key = ev => {
        if (st && st.Dragging && ev.key === "Escape") {
            ev.preventDefault();
            ev.stopPropagation();
            end(ev, true);
        }
    };
    /** The window lost the focus: cancel. */
    const blur = () => {
        if (st)
            end({ target: null }, true);
    };
    /** The click after a drag or a long press is no click. */
    const click = ev => {
        if (Date.now() - endedAt < 400) {
            endedAt = 0;
            ev.preventDefault();
            ev.stopPropagation();
        }
    };
    /** No native drag (links, images) and no native touch menu while a press is handled. */
    const native = ev => {
        if (st || Date.now() - endedAt < 400)
            ev.preventDefault();
    };
    container.addEventListener("pointerdown", down);
    container.addEventListener("click", click, true);
    container.addEventListener("dragstart", native);
    container.addEventListener("contextmenu", native);
    return {
        /** @returns {boolean} True while a press or drag is handled (or just ended). */
        Active: () => !!st || Date.now() - endedAt < 400,
        Dispose() {
            if (st)
                end({ target: null }, true);
            container.removeEventListener("pointerdown", down);
            container.removeEventListener("click", click, true);
            container.removeEventListener("dragstart", native);
            container.removeEventListener("contextmenu", native);
        },
    };
}

/** The controls a press or click on a card leaves to the card (no drag from them, no card menu on a click). */
const homeInteractive = "a[href], button, input, select, textarea, label, summary, iframe, [role=button], [role=link], [role=switch], [role=checkbox], [role=radio], [role=tab], [role=slider], [role=menuitem], [contenteditable]:not([contenteditable=false]), [data-home-nodrag]";

/**
 * The card dashboard of the home page.
 */
class HomeDashboard {
    /**
     * @param {object} o - Options.
     * @param {HTMLElement} o.Main - The page (main.Home).
     * @param {HTMLElement} o.Grid - The card grid (section.sw-grid.HomeDash).
     * @param {?object} o.Shell - The app shell (homeShell), null stand alone.
     * @param {string} o.Nick - The user name (the localStorage keys).
     */
    constructor(o) {
        this.Main = o.Main;
        this.Grid = o.Grid;
        this.Shell = o.Shell || null;
        const nick = String(o.Nick || "").replace(/[^\w@.\-]/g, "_").substring(0, 64);
        /** @type {string} localStorage: the cached layout. */
        this.LayoutKey = "SysWeaver.Home.Layout." + nick;
        /** @type {string} localStorage: the cards with content on the last visit (id -> size). */
        this.ShownKey = "SysWeaver.Home.Shown." + nick;
        /** @type {Map<string, {Def: HomeCardDef, Plugin: ?HomeCardPluginInfo, Avail: ?Promise<boolean>, Seq: number}>} The known cards. */
        this.Cards = new Map();
        /** @type {string[]} The default order (by the Order of the cards, then in the order they came). */
        this.Defaults = [];
        /** @type {?{Order: string[], Hidden: string[], Sizes: Object<string, string>}} The user's layout (null: the default). */
        this.Layout = this.ReadLocal();
        /** @type {Map<string, {Id: string, E: HTMLElement, Ctx: ?HomeCardContext, State: string}>} The places in the grid. */
        this.Slots = new Map();
        /** @type {Object<string, string>} The cards with content on the last visit (id -> size). */
        this.LastShown = {};
        const last = Sw.Storage.Local.GetJson(this.ShownKey, {});
        if (last && typeof last === "object")
            for (const [id, z] of Object.entries(last))
                if (homeParseSize(z))
                    this.LastShown[id] = z;
        /** @type {Object<string, string>} The cards with content now (id -> size). */
        this.NowShown = {};
        /** @type {boolean} The plugins are loaded (pending reserved places of unknown cards can go). */
        this.PluginsDone = false;
        /** @type {boolean} The server knows the layout apis (false: localStorage only). */
        this.ServerLayout = true;
        /** @type {number} Counts the layout changes of the user (Save, Reset): a server layout that arrives after one is ignored. */
        this.SaveSeq = 0;
        this.Empty = Sw.el("div.HomeDashEmpty");
        this.Empty.hidden = true;
        /** @type {number} The columns of the grid now (MeasureCols). */
        this.Cols = 0;
        this.MeasureCols();
        /** @type {number} When the last resize drag ended (its click opens no menu). */
        this.ResizeEndedAt = 0;
        //  The grid width decides the columns; a place that changes size fits its lists again
        this.GridObserver = new ResizeObserver(() => {
            if (this.MeasureCols())
                this.ApplySizes();
        });
        this.GridObserver.observe(this.Grid);
        this.SlotObserver = new ResizeObserver(entries => {
            for (const en of entries) {
                const s = this.Slots.get(en.target.dataset.card);
                if (s && s.E === en.target && s.Ctx && s.State === "shown")
                    s.Ctx._Refit();
            }
        });
        this.Sortable = homeSortable(this.Grid, {
            Item: ".HomeSlot",
            CanStart: (ev, item) => this.CanDrag(ev, item),
            OnDrop: (item, prev, next) => this.Move(item.dataset.card, next ? next.dataset.card : null, prev ? prev.dataset.card : null),
            OnMenu: (ev, item) => this.ShowMenu(item.dataset.card, ev),
        });
        this.Grid.addEventListener("contextmenu", ev => this.OnContextMenu(ev));
        this.Grid.addEventListener("click", ev => this.OnClick(ev));
        this.Grid.addEventListener("keydown", ev => this.OnKey(ev));
        this.Grid.addEventListener("pointerdown", ev => {
            const h = Sw.IsElement(ev.target) ? ev.target.closest(".HomeResize") : null;
            if (h && h.parentElement && h.parentElement.parentElement === this.Grid)
                this.ResizeStart(ev, h);
        });
    }

    // ------------------------------------------------------------------ cards and layout

    /**
     * Add cards (built in, or of a plugin); cards with an id that is known are ignored.
     * @param {HomeCardDef[]} defs - The cards.
     * @param {?HomeCardPluginInfo} [plugin] - The plugin that supplied them.
     */
    Add(defs, plugin) {
        for (const def of defs) {
            if (!def || typeof def.Create !== "function" || !def.Id || this.Cards.has(def.Id))
                continue;
            this.Cards.set(def.Id, { Def: def, Plugin: plugin || null, Avail: null, Seq: this.Cards.size });
            this.Defaults.push(def.Id);
        }
        const rank = id => {
            const o = Number(this.Cards.get(id).Def.Order);
            return Number.isFinite(o) ? o : 1000;
        };
        this.Defaults.sort((a, b) => rank(a) - rank(b) || this.Cards.get(a).Seq - this.Cards.get(b).Seq);
    }

    /**
     * Read the cached layout of this browser.
     * @returns {?{Order: string[], Hidden: string[], Sizes: Object<string, string>}} The layout, null: the default.
     */
    ReadLocal() {
        return HomeDashboard.CleanLayout(Sw.Storage.Local.GetJson(this.LayoutKey, null));
    }

    /**
     * A layout with arrays of ids and a map of sizes only.
     * @param {any} l - A stored layout (Sizes: the server's "<id>=<size>" list, or a map id -> size).
     * @returns {?{Order: string[], Hidden: string[], Sizes: Object<string, string>}} The layout, null when it is none.
     */
    static CleanLayout(l) {
        if (!l || typeof l !== "object" || !Array.isArray(l.Order))
            return null;
        const ids = a => Array.isArray(a) ? a.filter(x => typeof x === "string" && x) : [];
        /** @type {Object<string, string>} */
        const sizes = {};
        const add = (id, z) => {
            const p = homeParseSize(z);
            if (id && p)
                sizes[id] = p.Key;
        };
        if (Array.isArray(l.Sizes))
            for (const x of l.Sizes) {
                const i = typeof x === "string" ? x.lastIndexOf("=") : -1;
                if (i > 0)
                    add(x.substring(0, i), x.substring(i + 1));
            }
        else if (l.Sizes && typeof l.Sizes === "object")
            for (const [id, z] of Object.entries(l.Sizes))
                add(id, z);
        return { Order: ids(l.Order), Hidden: ids(l.Hidden), Sizes: sizes };
    }

    /**
     * The server form of a layout (ServiceManager.HomeLayout: the sizes as "<id>=<size>").
     * @param {{Order: string[], Hidden: string[], Sizes: Object<string, string>}} l - The layout.
     * @returns {{Order: string[], Hidden: string[], Sizes: string[]}} The layout to send.
     */
    static ServerLayout(l) {
        return { Order: l.Order, Hidden: l.Hidden, Sizes: Object.entries(l.Sizes || {}).map(([id, z]) => id + "=" + z) };
    }

    /**
     * Load the user's layout from the server; when it differs from the cached one the dashboard follows it.
     * @returns {Promise<void>}
     */
    async LoadServer() {
        const seq = this.SaveSeq;
        let l;
        try {
            l = await Sw.Net.Get(Sw.Url.Root + "Api/GetHomeLayout", { NoNavigate: true, Detached: true });
        }
        catch (e) {
            //  no service manager, signed out: this browser keeps the layout
            this.ServerLayout = false;
            console.info("Home: the layout is kept in this browser: " + Sw.ErrorMessage(e));
            return;
        }
        //  the user changed the layout while the request was in flight: that change is newer
        if (seq !== this.SaveSeq)
            return;
        const s = HomeDashboard.CleanLayout(l);
        if (JSON.stringify(s) === JSON.stringify(this.Layout))
            return;
        this.Layout = s;
        try {
            if (s)
                Sw.Storage.Local.SetJson(this.LayoutKey, s);
            else
                Sw.Storage.Local.Remove(this.LayoutKey);
        }
        catch {
        }
        this.Sync();
    }

    /**
     * Load the custom cards of the user (ServiceManager `Api/GetHomeCustomCards`: the user's own and the global cards whose data the user
     * may read) and add them.
     * @returns {Promise<void>}
     */
    async LoadCustom() {
        let list;
        try {
            list = await Sw.Net.Get(Sw.Url.Root + "Api/GetHomeCustomCards", { NoNavigate: true, Detached: true });
        }
        catch (e) {
            console.info("Home: no custom cards: " + Sw.ErrorMessage(e));
            return;
        }
        if (!Array.isArray(list))
            return;
        this.Add(list.map((c, i) => homeCustomDef(c, i)).filter(d => d));
    }

    /**
     * Delete a custom card (its confirmation first; a global card goes for every user): the server forgets it, the dashboard and the
     * layout drop it.
     * @param {string} id - The card.
     * @param {object} [o] - Options.
     * @param {object|HTMLElement} [o.Button] - The button that started it (busy while it runs).
     * @returns {Promise<boolean>} True when it was deleted.
     */
    async DeleteCustom(id, o) {
        const c = this.Cards.get(id);
        const card = c && c.Def.Custom;
        if (!card || !card.CanDelete)
            return false;
        let gone = false;
        const ok = await Sw.Danger.Run({
            Action: _TF("Delete", "The verb of the button that deletes a home page card that a user made from a page"),
            Target: "\"" + card.Title + "\"",
            Consequence: card.Global
                ? _TF("This card is shown to every user: after this nobody sees it on their home page. The table or chart itself stays.", "Consequence in the confirmation of deleting a global home page card (an administrator added it for every user)")
                : _TF("The card is removed from your home page. The table or chart itself stays.", "Consequence in the confirmation of deleting a home page card that the user made"),
            Button: o && o.Button,
            Done: _T("\"{0}\" is deleted", card.Title, "Message after a home page card was deleted. {0} is the name of the card"),
            Run: async () => {
                gone = await Sw.Net.Send(Sw.Url.Root + "Api/DeleteHomeCustomCard", id);
            },
        });
        if (!ok || gone !== true)
            return false;
        this.Forget(id);
        return true;
    }

    /**
     * A card is gone for good (a deleted custom card): its place, its definition and its entries of the layout go.
     * @param {string} id - The card.
     */
    Forget(id) {
        const order = this.Order().filter(x => x !== id);
        const hidden = this.HiddenOf(order);
        const sizes = Object.assign({}, this.Layout ? this.Layout.Sizes : {});
        delete sizes[id];
        this.RemoveSlot(id, true);
        this.Cards.delete(id);
        this.Defaults = this.Defaults.filter(x => x !== id);
        delete this.LastShown[id];
        this.Save(order, hidden, sizes);
        this.UpdateEmpty();
        this.RememberShown();
    }

    /**
     * The order of every card: the user's order (also ids of cards that are not here now, ex: a stopped service, so their place is kept),
     * cards it doesn't list after the card before them in the default order.
     * @returns {string[]} The ids.
     */
    Order() {
        const res = this.Layout ? this.Layout.Order.slice() : [];
        const have = new Set(res);
        this.Defaults.forEach((id, i) => {
            if (have.has(id))
                return;
            let at = 0;
            for (let j = i - 1; j >= 0; --j) {
                const k = res.indexOf(this.Defaults[j]);
                if (k >= 0) {
                    at = k + 1;
                    break;
                }
            }
            res.splice(at, 0, id);
            have.add(id);
        });
        return res;
    }

    /**
     * Is a card hidden? A card the user's layout lists is hidden when the layout says so, a new card when its definition says so.
     * @param {string} id - The card.
     * @returns {boolean}
     */
    IsHidden(id) {
        if (this.Layout && this.Layout.Order.indexOf(id) >= 0)
            return this.Layout.Hidden.indexOf(id) >= 0;
        const c = this.Cards.get(id);
        return !!(c && c.Def.Show === false);
    }

    /**
     * Store a layout (this browser, and the server for the signed in user).
     * @param {string[]} order - Every card in order.
     * @param {string[]} hidden - The hidden cards.
     * @param {Object<string, string>} [sizes] - The chosen sizes that are not the default of the card (default: the current ones).
     * @returns {Promise<void>}
     */
    async Save(order, hidden, sizes) {
        ++this.SaveSeq;
        this.Layout = { Order: order.slice(), Hidden: hidden.slice(), Sizes: Object.assign({}, sizes || (this.Layout ? this.Layout.Sizes : {})) };
        try {
            Sw.Storage.Local.SetJson(this.LayoutKey, this.Layout);
        }
        catch {
        }
        if (!this.ServerLayout)
            return;
        try {
            await Sw.Net.Send(Sw.Url.Root + "Api/SetHomeLayout", HomeDashboard.ServerLayout(this.Layout), { NoNavigate: true, Detached: true });
        }
        catch (e) {
            console.info("Home: the layout was not stored on the server: " + Sw.ErrorMessage(e));
        }
    }

    /**
     * The ids of the hidden cards (every card the order lists).
     * @param {string[]} order - The order.
     * @returns {string[]} The hidden ones.
     */
    HiddenOf(order) {
        return order.filter(id => this.IsHidden(id));
    }

    // ------------------------------------------------------------------ sizes

    /**
     * Measure the columns of the grid: the largest power of two (1 to 16) of columns at least `--home-col` (css) wide that fit its width
     * (cards are powers of two wide: they tile it); sets `--home-cols`.
     * @returns {boolean} True when the number changed.
     */
    MeasureCols() {
        const win = this.Grid.ownerDocument.defaultView;
        const cs = win.getComputedStyle(this.Grid);
        const gap = parseFloat(cs.columnGap) || 0;
        const min = HomeDashboard.CssLength(cs.getPropertyValue("--home-col"), 160);
        const w = this.Grid.clientWidth;
        const fit = w > 0 ? Math.floor((w + gap) / (min + gap)) : (this.Cols || 4);
        const n = homeCellSteps.filter(x => x <= Math.max(1, fit)).pop();
        if (n === this.Cols)
            return false;
        this.Cols = n;
        this.Grid.style.setProperty("--home-cols", String(n));
        return true;
    }

    /**
     * A css length in px ("10rem", "160px").
     * @param {string} v - The value.
     * @param {number} def - The px when it is no length.
     * @returns {number} The px.
     */
    static CssLength(v, def) {
        const m = /^\s*([\d.]+)(px|rem)?\s*$/.exec(v || "");
        if (!m)
            return def;
        return m[2] === "rem" ? +m[1] * (parseFloat(getComputedStyle(document.documentElement).fontSize) || 16) : +m[1];
    }

    /**
     * The size the user chose for a card (else its default).
     * @param {string} id - The card.
     * @returns {HomeCardSize} The size.
     */
    ChosenSize(id) {
        const c = this.Cards.get(id);
        const sizes = homeCardSizes(c ? c.Def : null);
        const want = this.Layout && this.Layout.Sizes[id];
        return sizes.find(z => z.Key === want) || sizes[0];
    }

    /**
     * The size a card has now: the chosen size when the grid is wide enough, else the widest size of the card that fits (the height nearest
     * to the chosen one), else as wide as the grid.
     * @param {string} id - The card.
     * @returns {HomeCardSize} The size.
     */
    EffectiveSize(id) {
        const c = this.Cards.get(id);
        if (!c) {
            const z = homeParseSize(this.LastShown[id]) || homeParseSize("2x4");
            return HomeDashboard.FitSize([z], z, this.Cols);
        }
        return HomeDashboard.FitSize(homeCardSizes(c.Def), this.ChosenSize(id), this.Cols);
    }

    /**
     * Fit a size to the columns of the grid.
     * @param {HomeCardSize[]} sizes - The sizes of the card.
     * @param {HomeCardSize} chosen - The chosen size.
     * @param {number} cols - The columns.
     * @returns {HomeCardSize} The size.
     */
    static FitSize(sizes, chosen, cols) {
        if (chosen.W <= cols)
            return chosen;
        const fit = sizes.filter(z => z.W <= cols);
        if (fit.length) {
            fit.sort((a, b) => b.W - a.W || Math.abs(a.H - chosen.H) - Math.abs(b.H - chosen.H) || b.H - a.H);
            return fit[0];
        }
        return { W: cols, H: chosen.H, Key: cols + "x" + chosen.H };
    }

    /**
     * Give a place its size (the css variables --home-w / --home-h and data-size).
     * @param {HTMLElement} e - The place.
     * @param {HomeCardSize} z - The size.
     */
    static SetSlotSize(e, z) {
        e.style.setProperty("--home-w", String(z.W));
        e.style.setProperty("--home-h", String(z.H));
        e.dataset.size = z.Key;
    }

    /** Every place gets the size its card has now (after a size choice, a new layout, a narrower or wider grid). */
    ApplySizes() {
        for (const s of this.Slots.values()) {
            if (s.State === "gone")
                continue;
            const z = this.EffectiveSize(s.Id);
            if (s.E.dataset.size !== z.Key)
                HomeDashboard.SetSlotSize(s.E, z);
            if (s.Ctx && s.State === "shown") {
                s.Ctx._Resized(z);
                this.NowShown[s.Id] = z.Key;
            }
        }
        this.RememberShown();
    }

    /**
     * Choose the size of a card (stored with the layout).
     * @param {string} id - The card.
     * @param {string} key - The size, one of the card's sizes.
     */
    SetSize(id, key) {
        const c = this.Cards.get(id);
        if (!c)
            return;
        const sizes = homeCardSizes(c.Def);
        const z = sizes.find(x => x.Key === key);
        if (!z)
            return;
        const order = this.Order();
        const map = Object.assign({}, this.Layout ? this.Layout.Sizes : {});
        if (z.Key === sizes[0].Key)
            delete map[id];
        else
            map[id] = z.Key;
        this.Save(order, this.HiddenOf(order), map);
        this.ApplySizes();
    }

    /**
     * The size menu items of a card: the widths and the heights of its range (radio items under the headings "Width" and "Height"; widths
     * wider than the grid say so).
     * @param {string} id - The card.
     * @returns {object[]} The items (empty when the card has one size).
     */
    SizeItems(id) {
        const c = this.Cards.get(id);
        if (!c || homeCardSizes(c.Def).length < 2)
            return [];
        const r = homeSizeRange(c.Def.Size);
        const cur = this.ChosenSize(id);
        const wide = _TF("Wider screens", "Hint of a size in the size menu of a home page card that is wider than the page has room for now (it is used on wider screens)");
        const items = [];
        if (r.MaxW > r.MinW) {
            items.push({ Title: _TF("Width", "Heading of the widths in the size menu of a home page card (in columns of the page)") });
            for (const w of homeCellSteps.filter(x => x >= r.MinW && x <= r.MaxW))
                items.push({
                    Text: homeColsText(w), Radio: true, Checked: w === cur.W, Hint: w > this.Cols ? wide : "",
                    OnClick: () => this.SetSize(id, w + "x" + cur.H),
                });
        }
        if (r.MaxH > r.MinH) {
            if (items.length)
                items.push("-");
            items.push({ Title: _TF("Height", "Heading of the heights in the size menu of a home page card (in rows of the page)") });
            for (const h of homeCellSteps.filter(x => x >= r.MinH && x <= r.MaxH))
                items.push({
                    Text: homeRowsText(h), Radio: true, Checked: h === cur.H,
                    OnClick: () => this.SetSize(id, cur.W + "x" + h),
                });
        }
        return items;
    }

    /**
     * Resize a card by dragging its corner handle (mouse / pen): the size snaps to the nearest size of the card that fits the grid; a press
     * without a move is a click (the size menu). Escape, a lost pointer capture or a window that loses the focus puts the size back.
     * @param {PointerEvent} ev - The press on the handle.
     * @param {HTMLElement} handle - The handle (button.HomeResize).
     */
    ResizeStart(ev, handle) {
        if (ev.button !== 0 || !ev.isPrimary || ev.pointerType === "touch")
            return;
        const slot = handle.parentElement;
        const id = slot.dataset.card;
        const c = this.Cards.get(id);
        const sizes = homeCardSizes(c ? c.Def : null).filter(z => z.W <= this.Cols);
        if (!c || sizes.length < 2)
            return;
        const doc = slot.ownerDocument;
        const win = doc.defaultView;
        const cs = win.getComputedStyle(this.Grid);
        const gap = parseFloat(cs.columnGap) || 0;
        const rgap = parseFloat(cs.rowGap) || 0;
        const colW = (this.Grid.clientWidth - gap * (this.Cols - 1)) / this.Cols;
        const rowH = parseFloat(cs.gridAutoRows) || 56;
        const r0 = slot.getBoundingClientRect();
        const start = slot.dataset.size;
        let cur = start;
        let moved = false;
        /** @param {string} key - Show a size. */
        const show = key => {
            const z = homeParseSize(key);
            HomeDashboard.SetSlotSize(slot, z);
            const s = this.Slots.get(id);
            if (s && s.Ctx)
                s.Ctx._Resized(z);
            cur = key;
        };
        const move = e => {
            if (e.pointerId !== ev.pointerId)
                return;
            if (!moved) {
                if (Math.hypot(e.clientX - ev.clientX, e.clientY - ev.clientY) < 4)
                    return;
                moved = true;
                slot.classList.add("HomeResizing");
                doc.documentElement.classList.add("HomeResizingDoc");
            }
            e.preventDefault();
            //  the size in cells the pointer points at (from the top left corner where the drag started)
            const w = (e.clientX - r0.left + gap) / (colW + gap);
            const h = (e.clientY - r0.top + rgap) / (rowH + rgap);
            let best = null;
            let bestD = Infinity;
            for (const z of sizes) {
                const dist = (z.W - w) * (z.W - w) + (z.H - h) * (z.H - h);
                if (dist < bestD - 1e-6 || (Math.abs(dist - bestD) < 1e-6 && z.Key === cur)) {
                    best = z;
                    bestD = dist;
                }
            }
            if (best && best.Key !== cur)
                show(best.Key);
        };
        const done = cancel => {
            win.removeEventListener("pointermove", move, true);
            win.removeEventListener("pointerup", up, true);
            win.removeEventListener("pointercancel", lost, true);
            win.removeEventListener("keydown", key, true);
            win.removeEventListener("blur", blur);
            handle.removeEventListener("lostpointercapture", lost, true);
            try {
                handle.releasePointerCapture(ev.pointerId);
            }
            catch {
            }
            if (!moved)
                return;
            this.ResizeEndedAt = Date.now();
            slot.classList.remove("HomeResizing");
            doc.documentElement.classList.remove("HomeResizingDoc");
            if (cancel)
                show(start);
            else if (cur !== start)
                this.SetSize(id, cur);
        };
        const up = e => {
            if (e.pointerId === ev.pointerId)
                done(false);
        };
        const lost = e => {
            if (e.pointerId === ev.pointerId)
                done(true);
        };
        const key = e => {
            if (e.key === "Escape" && moved) {
                e.preventDefault();
                e.stopPropagation();
                done(true);
            }
        };
        //  the window lost the focus: the drag ends like Escape
        const blur = () => done(true);
        try {
            handle.setPointerCapture(ev.pointerId);
        }
        catch {
        }
        win.addEventListener("pointermove", move, true);
        win.addEventListener("pointerup", up, true);
        win.addEventListener("pointercancel", lost, true);
        win.addEventListener("keydown", key, true);
        win.addEventListener("blur", blur);
        handle.addEventListener("lostpointercapture", lost, true);
    }

    /**
     * The corner handle of a card with more than one size: drag to resize (mouse), click for the size menu.
     * @param {string} id - The card.
     * @returns {HTMLElement} The handle.
     */
    ResizeHandle(id) {
        const c = this.Cards.get(id);
        const title = c ? c.Def.Title : id;
        const name = _T("Size of {0}", title, "Accessible name of the size choice of a home page card (its corner handle, its size buttons in the Manage dialog). {0} is the card");
        const b = Sw.el("button.HomeResize", {
            type: "button",
            title: _TF("Drag to resize, or click to pick a size", "Tool tip of the corner handle of a home page card that changes its size"),
            attrs: { "aria-label": name, "aria-haspopup": "menu" },
        }, Sw.Icon("resize"));
        b.addEventListener("click", ev => {
            if (Sw.BadClick(ev) || Date.now() - this.ResizeEndedAt < 400)
                return;
            Sw.Menu.Show(b, this.SizeItems(id), { Label: name });
        });
        return b;
    }

    // ------------------------------------------------------------------ the grid

    /**
     * Make the grid follow the layout: a place for every shown card (reserved for cards that had content on the last visit, also of
     * plugins that are not loaded yet), in order; places of hidden cards go.
     */
    Sync() {
        const order = this.Order();
        const want = [];
        for (const id of order) {
            if (this.IsHidden(id))
                continue;
            if (this.Cards.has(id) || (!this.PluginsDone && this.LastShown[id]))
                want.push(id);
        }
        const keep = new Set(want);
        for (const [id, s] of [...this.Slots])
            if (!keep.has(id))
                this.RemoveSlot(id, false);
        let prev = null;
        for (const id of want) {
            let s = this.Slots.get(id);
            if (!s)
                s = this.CreateSlot(id);
            else if (s.State === "pending" && this.Cards.has(id))
                this.Start(s);
            if (!s || s.State === "gone")
                continue;
            if (prev ? prev.nextElementSibling !== s.E : this.Grid.firstElementChild !== s.E)
                prev ? prev.after(s.E) : this.Grid.prepend(s.E);
            prev = s.E;
        }
        this.Grid.append(this.Empty);
        this.ApplySizes();
        this.UpdateEmpty();
    }

    /**
     * Create the place of a card: reserved (a skeleton) when it had content on the last visit, else hidden until it has content.
     * @param {string} id - The card.
     * @returns {object} The place.
     */
    CreateSlot(id) {
        const c = this.Cards.get(id);
        const z = this.EffectiveSize(id);
        const e = Sw.el("div.HomeSlot", { dataset: { card: id } });
        HomeDashboard.SetSlotSize(e, z);
        const s = { Id: id, E: e, Ctx: null, State: "pending" };
        this.SlotObserver.observe(e);
        if (this.LastShown[id]) {
            e.append(c && c.Def.Skeleton ? c.Def.Skeleton() : HomeDashboard.Skeleton(z, c ? c.Def.Title : ""));
            e.classList.add("HomeSlotLoading");
        }
        else
            e.hidden = true;
        this.Slots.set(id, s);
        if (c)
            this.Start(s);
        return s;
    }

    /**
     * A reserved card: skeleton lines in the size of the card (a KPI tile for a one column card of up to two rows).
     * @param {HomeCardSize} z - The size.
     * @param {string} title - The title ("" unknown).
     * @returns {HTMLElement} The card.
     */
    static Skeleton(z, title) {
        if (z.W === 1 && z.H <= 2)
            return Sw.el("div.sw-card.sw-kpi.HomeLoading", { attrs: { "aria-busy": "true" } },
                Sw.el("div.sw-kpi-label", {}, Sw.el("span.HomeSkel")),
                Sw.el("div.sw-kpi-value", {}, Sw.el("span.HomeKpiValue")),
                Sw.el("div.sw-kpi-sub", {}, Sw.el("span.HomeSkel.HomeSkelValue")));
        const ul = Sw.el("ul.sw-rows.HomeSkelRows", { attrs: { "aria-hidden": "true" } });
        //  (about the rows a list of this height shows; the card clips the rest)
        const rows = Math.max(1, Math.min(8, Math.floor((72 * z.H - 64) / 44)));
        for (let i = 0; i < rows; ++i)
            ul.append(Sw.el("li", {}, Sw.el("span.HomeSkel.HomeSkelBadge"), Sw.el("span.sw-rows-text", {}, Sw.el("span.HomeSkel"))));
        return Sw.el("section.sw-card.HomeCard.HomeLoading", { attrs: { "aria-busy": "true" } },
            Sw.el("div.sw-card-head", {}, title ? Sw.el("h2", { text: title }) : Sw.el("span.HomeSkel")), ul);
    }

    /**
     * Build the card of a place (Available, then Create); no content: the place goes.
     * @param {object} s - The place.
     * @returns {Promise<void>}
     */
    async Start(s) {
        const c = this.Cards.get(s.Id);
        if (!c || s.State !== "pending")
            return;
        s.State = "loading";
        const z = this.EffectiveSize(s.Id);
        HomeDashboard.SetSlotSize(s.E, z);
        const ctx = new HomeCardContext(this, c.Def, c.Plugin);
        ctx.Size = z;
        s.Ctx = ctx;
        /** @type {?HTMLElement} The card element. */
        let cardEl = null;
        try {
            if (await this.IsAvailable(s.Id)) {
                const r = await c.Def.Create(ctx);
                cardEl = Sw.IsElement(r) ? r : (r && Sw.IsElement(r.E) ? r.E : null);
            }
        }
        catch (e) {
            console.warn("Home card \"" + s.Id + "\" failed: " + Sw.ErrorMessage(e));
            const failed = Sw.Card({
                Title: c.Def.Title, Class: "HomeCard",
                Body: Sw.StateView({ Kind: "error", Small: true, Title: _TF("This card could not be shown", "Title of a home page card whose content failed to load"), Text: Sw.ErrorMessage(e) }).E,
            });
            cardEl = failed.E;
        }
        //  (hidden or rebuilt meanwhile)
        if (this.Slots.get(s.Id) !== s || ctx.Disposed) {
            ctx.Dispose();
            return;
        }
        if (!cardEl) {
            this.RemoveSlot(s.Id, false);
            s.State = "gone";
            this.Slots.set(s.Id, s);
            this.UpdateEmpty();
            this.RememberShown();
            return;
        }
        s.State = "shown";
        s.E.classList.remove("HomeSlotLoading");
        s.E.replaceChildren(cardEl);
        if (homeCardSizes(c.Def).length > 1)
            s.E.append(this.ResizeHandle(s.Id));
        s.E.hidden = false;
        //  (the size may have changed while it loaded)
        const now = this.EffectiveSize(s.Id);
        if (now.Key !== s.E.dataset.size)
            HomeDashboard.SetSlotSize(s.E, now);
        ctx._Resized(now);
        this.NowShown[s.Id] = now.Key;
        ctx._Refit();
        this.UpdateEmpty();
        this.RememberShown();
    }

    /**
     * May the user have a card (its Available, asked once)?
     * @param {string} id - The card.
     * @returns {Promise<boolean>}
     */
    IsAvailable(id) {
        const c = this.Cards.get(id);
        if (!c)
            return Promise.resolve(false);
        if (!c.Avail)
            c.Avail = (async () => {
                if (typeof c.Def.Available !== "function")
                    return true;
                try {
                    return !!(await c.Def.Available(new HomeCardContext(this, c.Def, c.Plugin)));
                }
                catch (e) {
                    console.info("Home card \"" + id + "\" is not available: " + Sw.ErrorMessage(e));
                    return false;
                }
            })();
        return c.Avail;
    }

    /**
     * Remove the place of a card (its updates stop).
     * @param {string} id - The card.
     * @param {boolean} animate - Leave with the exit transition.
     */
    RemoveSlot(id, animate) {
        const s = this.Slots.get(id);
        if (!s)
            return;
        this.Slots.delete(id);
        delete this.NowShown[id];
        this.SlotObserver.unobserve(s.E);
        if (s.Ctx)
            s.Ctx.Dispose();
        s.State = "gone";
        if (animate && !s.E.hidden && Sw.Motion && Sw.Motion.Out)
            Sw.Motion.Out(s.E).then(() => s.E.remove());
        else
            s.E.remove();
    }

    /**
     * Rebuild a card (ex: its data changed in a way only a new card shows).
     * @param {string} id - The card.
     */
    Rebuild(id) {
        const s = this.Slots.get(id);
        if (!s || s.State === "pending" || s.State === "loading")
            return;
        if (s.Ctx)
            s.Ctx.Dispose();
        const n = { Id: id, E: s.E, Ctx: null, State: "pending" };
        this.Slots.set(id, n);
        if (s.State === "gone") {
            n.E.hidden = true;
            //  (RemoveSlot stopped the observation of the element)
            this.SlotObserver.observe(n.E);
            this.Sync();
        }
        else
            this.Start(n);
    }

    /** Remember the cards with content (the reserved places of the next visit), when every place has settled. */
    RememberShown() {
        if (!this.PluginsDone)
            return;
        for (const s of this.Slots.values())
            if (s.State === "pending" || s.State === "loading")
                return;
        try {
            Sw.Storage.Local.SetJson(this.ShownKey, this.NowShown);
        }
        catch {
        }
    }

    /** All plugins are loaded: reserved places of cards that no longer exist go. */
    SetPluginsDone() {
        this.PluginsDone = true;
        for (const [id] of [...this.Slots])
            if (!this.Cards.has(id))
                this.RemoveSlot(id, false);
        this.Sync();
        this.RememberShown();
    }

    /** Show the empty state when no card is shown (all hidden, or nothing to show) and nothing loads. */
    UpdateEmpty() {
        const slots = [...this.Slots.values()];
        const shown = slots.some(s => s.State === "shown");
        const loading = slots.some(s => s.State === "pending" || s.State === "loading") || !this.PluginsDone;
        const empty = !shown && !loading;
        if (empty && !this.Empty.firstChild) {
            const manage = new Sw.Button({ Text: _TF("Manage cards", "Button in the empty home page that opens the dialog to choose the cards"), Icon: "sliders", OnClick: () => this.Manage() });
            this.Empty.append(Sw.StateView({
                Icon: "grid",
                Title: _TF("No cards shown", "Title of the empty home page when every card is hidden"),
                Text: _TF("Choose the cards of your home page.", "Text of the empty home page when every card is hidden"),
                Actions: [manage],
            }).E);
        }
        this.Empty.hidden = !empty;
    }

    // ------------------------------------------------------------------ user actions

    /**
     * The visible cards in grid order.
     * @returns {string[]} The ids.
     */
    VisibleIds() {
        return [...this.Grid.children].filter(e => e.classList.contains("HomeSlot") && !e.hidden).map(e => e.dataset.card);
    }

    /**
     * Hide a card (a toast offers Undo).
     * @param {string} id - The card.
     */
    Hide(id) {
        const order = this.Order();
        const hidden = this.HiddenOf(order);
        if (hidden.indexOf(id) < 0)
            hidden.push(id);
        this.RemoveSlot(id, true);
        this.Save(order, hidden);
        this.UpdateEmpty();
        const c = this.Cards.get(id);
        Sw.Toast(_T("\"{0}\" is hidden", c ? c.Def.Title : id, "Message after a card of the home page was hidden. {0} is the title of the card"), {
            Kind: "info",
            Action: { Text: _TF("Undo", "Button of the message after a home page card was hidden: show it again"), OnClick: () => this.Show(id) },
        });
    }

    /**
     * Show a hidden card.
     * @param {string} id - The card.
     */
    Show(id) {
        const order = this.Order();
        const hidden = this.HiddenOf(order).filter(x => x !== id);
        this.Save(order, hidden);
        this.Sync();
    }

    /**
     * Move a card before another one (or after one, at the end).
     * @param {string} id - The card.
     * @param {?string} beforeId - The card it goes before (null: after afterId).
     * @param {?string} [afterId] - The card it goes after when beforeId is null.
     */
    Move(id, beforeId, afterId) {
        const order = this.Order();
        const hidden = this.HiddenOf(order);
        const from = order.indexOf(id);
        if (from < 0)
            return;
        order.splice(from, 1);
        let at = beforeId ? order.indexOf(beforeId) : -1;
        if (at < 0)
            at = afterId && order.indexOf(afterId) >= 0 ? order.indexOf(afterId) + 1 : order.length;
        order.splice(at, 0, id);
        this.Save(order, hidden);
        this.Sync();
    }

    /**
     * Move a card among the visible cards.
     * @param {string} id - The card.
     * @param {"first"|"prev"|"next"|"last"} where - Where to.
     */
    MoveBy(id, where) {
        const vis = this.VisibleIds();
        const i = vis.indexOf(id);
        if (i < 0)
            return;
        if (where === "first" && i > 0)
            this.Move(id, vis[0]);
        else if (where === "prev" && i > 0)
            this.Move(id, vis[i - 1]);
        else if (where === "next" && i < vis.length - 1)
            this.Move(id, vis[i + 2] || null, vis[i + 1]);
        else if (where === "last" && i < vis.length - 1)
            this.Move(id, null, vis[vis.length - 1]);
        const s = this.Slots.get(id);
        if (s && s.E.scrollIntoView)
            s.E.scrollIntoView({ block: "nearest", behavior: Sw.Motion && Sw.Motion.Reduced && Sw.Motion.Reduced() ? "auto" : "smooth" });
    }

    /**
     * The menu items of a card.
     * @param {string} id - The card.
     * @returns {Array<object|string>} The items.
     */
    MenuItems(id) {
        const c = this.Cards.get(id);
        const vis = this.VisibleIds();
        const i = vis.indexOf(id);
        const first = i <= 0;
        const last = i < 0 || i >= vis.length - 1;
        const sizes = this.SizeItems(id);
        return [
            { Title: c ? c.Def.Title : id },
            { Text: _TF("Hide card", "Menu item of a home page card that hides it"), Icon: "eyeOff", OnClick: () => this.Hide(id) },
            ...(sizes.length ? [{ Text: _TF("Size", "Menu item of a home page card: the submenu with the widths and heights of the card"), Icon: "resize", Items: sizes }] : []),
            ...(c && c.Def.Custom ? [{
                Text: _TF("Delete card…", "Menu item of a home page card that a user made from a page: deletes the card (asks first)"), Icon: "trash", Danger: true,
                Disabled: !c.Def.Custom.CanDelete,
                Title: c.Def.Custom.CanDelete ? undefined : _TF("Only an administrator can delete a card that is shown to every user", "Reason why the Delete item of a global home page card is disabled"),
                OnClick: () => this.DeleteCustom(id),
            }] : []),
            "-",
            { Text: _TF("Move to the start", "Menu item of a home page card that moves it first"), Icon: "first", Disabled: first, OnClick: () => this.MoveBy(id, "first") },
            { Text: _TF("Move earlier", "Menu item of a home page card that moves it one place towards the start"), Icon: "up", Disabled: first, OnClick: () => this.MoveBy(id, "prev") },
            { Text: _TF("Move later", "Menu item of a home page card that moves it one place towards the end"), Icon: "down", Disabled: last, OnClick: () => this.MoveBy(id, "next") },
            { Text: _TF("Move to the end", "Menu item of a home page card that moves it last"), Icon: "last", Disabled: last, OnClick: () => this.MoveBy(id, "last") },
            "-",
            { Text: _TF("Manage cards…", "Menu item of a home page card that opens the dialog with every card"), Icon: "sliders", OnClick: () => this.Manage() },
        ];
    }

    /**
     * Show the menu of a card.
     * @param {string} id - The card.
     * @param {?Event} ev - The event (its point), null: at the card.
     */
    ShowMenu(id, ev) {
        const s = this.Slots.get(id);
        if (!s)
            return;
        const at = ev && (ev.clientX || ev.clientY) ? { X: ev.clientX, Y: ev.clientY, View: ev.view || window } : s.E;
        Sw.Menu.Show(at, this.MenuItems(id), { Label: _TF("Card", "Accessible name of the menu of a home page card") });
    }

    /**
     * May a press on a card drag it? Not from text that can be selected, form fields and controls that use the pointer themselves.
     * @param {PointerEvent} ev - The press.
     * @param {HTMLElement} item - The place.
     * @returns {boolean}
     */
    CanDrag(ev, item) {
        const t = Sw.IsElement(ev.target) ? ev.target : null;
        if (!t || item.classList.contains("HomeSlotLoading"))
            return false;
        if (t.closest("input, select, textarea, iframe, [contenteditable]:not([contenteditable=false]), [role=slider], [data-home-nodrag], .sw-selectable, .HomeResize"))
            return false;
        return !HomeDashboard.IsSelectable(t);
    }

    /**
     * Is an element text the user can select (dynamic text: the press selects text, no drag, no card menu)?
     * @param {Element} t - The element.
     * @returns {boolean}
     */
    static IsSelectable(t) {
        try {
            const s = t.ownerDocument.defaultView.getComputedStyle(t);
            const u = s.userSelect || s.webkitUserSelect;
            return u === "text" || u === "all";
        }
        catch {
            return false;
        }
    }

    /**
     * Right click (and the Menu key in some browsers): the card menu, unless a control in the card has its own menu or the text is selected.
     * @param {MouseEvent} ev - The event.
     */
    OnContextMenu(ev) {
        if (ev.defaultPrevented)
            return;
        const t = Sw.IsElement(ev.target) ? ev.target : null;
        const slot = t && t.closest(".HomeSlot");
        if (!slot || slot.parentElement !== this.Grid || slot.classList.contains("HomeSlotLoading"))
            return;
        //  (links keep the browser's menu: open in a new tab, copy the link)
        if (t.closest("a[href], input, textarea, [contenteditable]:not([contenteditable=false])"))
            return;
        const sel = window.getSelection && window.getSelection();
        if (sel && !sel.isCollapsed && slot.contains(sel.anchorNode))
            return;
        ev.preventDefault();
        //  (a touch long press: the sortable shows the menu when the finger lifts)
        if (this.Sortable.Active() || ev.pointerType === "touch")
            return;
        this.ShowMenu(slot.dataset.card, ev.clientX || ev.clientY ? ev : null);
    }

    /**
     * A click on the free area of a card (not a control, not selected text): the card menu.
     * @param {MouseEvent} ev - The event.
     */
    OnClick(ev) {
        if (ev.defaultPrevented || ev.button !== 0 || Sw.BadClick(ev))
            return;
        const t = Sw.IsElement(ev.target) ? ev.target : null;
        const slot = t && t.closest(".HomeSlot");
        if (!slot || slot.parentElement !== this.Grid || slot.classList.contains("HomeSlotLoading"))
            return;
        if (t.closest(homeInteractive) || t.closest(".sw-card-click") || HomeDashboard.IsSelectable(t))
            return;
        const sel = window.getSelection && window.getSelection();
        if (sel && !sel.isCollapsed)
            return;
        this.ShowMenu(slot.dataset.card, ev);
    }

    /**
     * The Menu key / Shift+F10 in a card: the card menu (unless the focused control has its own).
     * @param {KeyboardEvent} ev - The event.
     */
    OnKey(ev) {
        if (ev.defaultPrevented || !(ev.key === "ContextMenu" || (ev.shiftKey && ev.key === "F10")))
            return;
        const t = Sw.IsElement(ev.target) ? ev.target : null;
        const slot = t && t.closest(".HomeSlot");
        if (!slot || slot.parentElement !== this.Grid)
            return;
        if (t.getAttribute("aria-haspopup") || t.closest("input, textarea, select, [contenteditable]:not([contenteditable=false])"))
            return;
        ev.preventDefault();
        this.ShowMenu(slot.dataset.card, null);
    }

    // ------------------------------------------------------------------ the Manage dialog

    /**
     * The Manage dialog: every card the user may have, searchable and sortable, a check box to show it, its size and a handle to reorder.
     * Save applies the choice; Reset goes back to the default layout.
     * @returns {Promise<void>}
     */
    async Manage() {
        //  the cards the user may have (in the current order)
        const all = this.Order().filter(id => this.Cards.has(id));
        const ok = await Promise.all(all.map(id => this.IsAvailable(id)));
        const ids = all.filter((id, i) => ok[i]);
        const builtIn = _TF("Home page", "Source of a built-in card in the dialog that manages the cards of the home page");
        const ownCard = _TF("Your card", "Source of a card the user made from a table or chart page, in the dialog that manages the cards of the home page");
        const globalCard = _TF("For every user", "Source of a global card (an administrator made it for every user), in the dialog that manages the cards of the home page");
        /** @type {Map<string, {Id: string, Title: string, Desc: string, Icon: string, Source: string, SourceTitle: string, Custom: ?HomeCustomCard, Empty: boolean, Sizes: HomeCardSize[], Range: HomeSizeRange, Row: ?HTMLElement, Check: ?HTMLInputElement, WidthCtl: ?object, HeightCtl: ?object}>} */
        const info = new Map(ids.map(id => {
            const c = this.Cards.get(id);
            const d = c.Def;
            const slot = this.Slots.get(id);
            return [id, {
                Empty: !!slot && slot.State === "gone",
                Id: id, Title: String(d.Title || id), Desc: String(d.Desc || ""), Icon: d.Icon || "grid",
                Source: d.Custom ? (d.Custom.Global ? globalCard : ownCard) : c.Plugin ? (c.Plugin.Services || []).join(", ") || c.Plugin.Name : builtIn,
                Custom: d.Custom || null,
                SourceTitle: c.Plugin ? c.Plugin.Tip || "" : "",
                Sizes: homeCardSizes(d),
                Range: homeSizeRange(d.Size),
                Row: null, Check: null, WidthCtl: null, HeightCtl: null,
            }];
        }));
        /** The working copy: the order and the shown cards. */
        let order = ids.slice();
        let shown = new Set(ids.filter(id => !this.IsHidden(id)));
        /** @type {Object<string, string>} The chosen size of every card (id -> size). */
        let sizes = {};
        for (const id of ids)
            sizes[id] = this.ChosenSize(id).Key;
        let sort = "order";
        let filter = "";

        const list = Sw.el("ul.HomeManageList", { attrs: { "aria-label": _TF("Cards", "Accessible name of the list of cards in the dialog that manages the cards of the home page") } });
        const count = Sw.el("p.HomeManageCount", { attrs: { role: "status", "aria-live": "polite" } });
        const moveHint = _TF("Drag to move, or press Up / Down", "Tool tip of the drag handle of a card in the dialog that manages the cards of the home page");
        const noMoveHint = _TF("Sort by dashboard order without a search to move cards", "Reason why the drag handles of the dialog that manages the cards of the home page are disabled");

        /** Leaving the page with the dialog open asks first (the choice is not saved yet). */
        const dirty = () => Sw.Page.SetDirty("homeManage", _TF("Your changes to the cards of the home page are lost.", "Question part when the home page is left while the dialog that manages its cards has unsaved changes"));

        /** @returns {boolean} The rows can be moved now. */
        const canMove = () => sort === "order" && !filter;

        /**
         * Create a row.
         * @param {object} x - The card.
         * @returns {HTMLElement} The row.
         */
        const makeRow = x => {
            const grip = Sw.el("button.HomeManageGrip", { type: "button", attrs: { "aria-label": _T("Move {0}", x.Title, "Accessible name of the drag handle of a card in the dialog that manages the cards of the home page. {0} is the card") } }, Sw.Icon("grip"));
            grip.addEventListener("keydown", ev => {
                if (ev.key !== "ArrowUp" && ev.key !== "ArrowDown")
                    return;
                ev.preventDefault();
                if (!canMove())
                    return;
                const i = order.indexOf(x.Id);
                const j = ev.key === "ArrowUp" ? i - 1 : i + 1;
                if (i < 0 || j < 0 || j >= order.length)
                    return;
                order.splice(i, 1);
                order.splice(j, 0, x.Id);
                dirty();
                render();
                x.Row.querySelector(".HomeManageGrip").focus();
                count.textContent = _T("{0}: place {1} of {2}", x.Title, j + 1, order.length, "Announced after a card was moved with the keyboard in the dialog that manages the cards of the home page. {0} is the card, {1} its place, {2} the number of cards");
            });
            const check = Sw.el("input.HomeManageCheck", { type: "checkbox" });
            check.checked = shown.has(x.Id);
            check.addEventListener("change", () => {
                if (check.checked)
                    shown.add(x.Id);
                else
                    shown.delete(x.Id);
                dirty();
                updateCount();
            });
            const sourceText = x.Empty ? _T("{0} · nothing to show now", x.Source, "Source line of a card that is shown but has no content now (ex: no visited pages), in the dialog that manages the cards of the home page. {0} is the source") : x.Source;
            const label = Sw.el("label.HomeManageLabel", {},
                check,
                Sw.el("span.HomeManageIcon", { attrs: { "aria-hidden": "true" } }, Sw.Icon(x.Icon)),
                Sw.el("span.HomeManageText", {},
                    Sw.el("b", { text: x.Title }),
                    x.Desc ? Sw.el("span", { text: x.Desc }) : null,
                    Sw.el("small", {
                        text: sourceText,
                        title: x.SourceTitle || sourceText,
                    })));
            x.Check = check;
            //  The width and the height (one choice each of every step, the steps outside the card's range disabled, so the steps of all
            //  rows line up; a range of one step has no choice)
            const cur = homeParseSize(sizes[x.Id]) || x.Sizes[0];
            const r = x.Range;
            const outside = _TF("This card doesn't support this size", "Reason why a width or height of a card in the Manage dialog of the home page is disabled");
            const sizeChoice = (min, max, value, label, text, set) => min < max ? new Sw.Segmented({
                //  (the dialog tracks its unsaved changes: "homeManage")
                Small: true, Value: value, Dirty: false, AriaLabel: label, Class: "HomeManageSteps",
                Items: homeCellSteps.map(n => ({ Value: n, Text: String(n), Title: text(n), Disabled: n < min || n > max ? outside : undefined })),
                OnChange: set,
            }) : null;
            const wideTip = n => n > this.Cols
                ? _T("{0} (wider screens: the page has room for {1} now)", homeColsText(n), this.Cols, "Tool tip of a width in the Manage dialog of the home page that is wider than the page has room for now. {0} is the width, ex: 8 columns, {1} the columns of the page now")
                : homeColsText(n);
            x.WidthCtl = sizeChoice(r.MinW, r.MaxW, cur.W,
                _T("Width of {0} in columns", x.Title, "Accessible name of the width choice of a home page card in the Manage dialog. {0} is the card"), wideTip,
                v => {
                    sizes[x.Id] = v + "x" + (homeParseSize(sizes[x.Id]) || x.Sizes[0]).H;
                    dirty();
                });
            x.HeightCtl = sizeChoice(r.MinH, r.MaxH, cur.H,
                _T("Height of {0} in rows", x.Title, "Accessible name of the height choice of a home page card in the Manage dialog. {0} is the card"), homeRowsText,
                v => {
                    sizes[x.Id] = (homeParseSize(sizes[x.Id]) || x.Sizes[0]).W + "x" + v;
                    dirty();
                });
            const sizeBox = x.WidthCtl || x.HeightCtl ? Sw.el("div.HomeManageSize", {},
                x.WidthCtl ? Sw.el("div.HomeManageDim", {}, Sw.el("span.HomeManageDimLabel", { text: _TF("Width", "Label of the width choice of a home page card in the Manage dialog (in columns)"), attrs: { "aria-hidden": "true" } }), x.WidthCtl.E) : null,
                x.HeightCtl ? Sw.el("div.HomeManageDim", {}, Sw.el("span.HomeManageDimLabel", { text: _TF("Height", "Label of the height choice of a home page card in the Manage dialog (in rows)"), attrs: { "aria-hidden": "true" } }), x.HeightCtl.E) : null) : null;
            //  A custom card can be deleted (asks first; at once, not with Save: the card goes for good)
            const del = x.Custom ? new Sw.Button({
                Icon: "trash", Kind: "ghost", Small: true, Class: "HomeManageDelete",
                Title: _T("Delete {0}", x.Title, "Tool tip of the delete button of a custom card in the dialog that manages the cards of the home page. {0} is the card"),
                Disabled: x.Custom.CanDelete ? false : _TF("Only an administrator can delete a card that is shown to every user", "Reason why the Delete item of a global home page card is disabled"),
                OnClick: async b => {
                    if (!(await this.DeleteCustom(x.Id, { Button: b })))
                        return;
                    order = order.filter(id => id !== x.Id);
                    shown.delete(x.Id);
                    delete sizes[x.Id];
                    info.delete(x.Id);
                    render();
                },
            }) : null;
            x.Row = Sw.el("li.HomeManageRow", { dataset: { card: x.Id } }, grip, label, sizeBox, del ? del.E : null);
            return x.Row;
        };

        /** Show the rows (sorted, filtered) and the handle state. */
        const render = () => {
            let rows = order.map(id => info.get(id));
            if (filter) {
                const f = filter.toLowerCase();
                rows = rows.filter(x => (x.Title + "\n" + x.Desc + "\n" + x.Source).toLowerCase().indexOf(f) >= 0);
            }
            if (sort === "name")
                rows.sort((a, b) => a.Title.localeCompare(b.Title));
            else if (sort === "source")
                rows.sort((a, b) => a.Source.localeCompare(b.Source) || a.Title.localeCompare(b.Title));
            const move = canMove();
            list.replaceChildren(...rows.map(x => {
                const r = x.Row || makeRow(x);
                const g = r.querySelector(".HomeManageGrip");
                g.title = move ? moveHint : noMoveHint;
                g.setAttribute("aria-disabled", move ? "false" : "true");
                return r;
            }));
            list.classList.toggle("HomeManageFixed", !move);
            if (!rows.length)
                list.append(Sw.el("li.HomeManageNone", { text: _TF("No card matches the search", "Text of the dialog that manages the cards of the home page when the search finds nothing") }));
            updateCount();
        };

        /** The number of shown cards. */
        const updateCount = () => {
            count.textContent = _T("{0} of {1} cards shown", order.filter(id => shown.has(id)).length, order.length, "Status line of the dialog that manages the cards of the home page. {0} is the number of cards shown, {1} the number of cards");
        };

        const search = new Sw.TextBox({
            Icon: "search", Clear: true,
            Placeholder: _TF("Search cards", "Placeholder of the search box of the dialog that manages the cards of the home page"),
            AriaLabel: _TF("Search cards", "Placeholder of the search box of the dialog that manages the cards of the home page"),
            OnInput: v => {
                filter = String(v || "").trim();
                render();
            },
        });
        const sorter = new Sw.Segmented({
            AriaLabel: _TF("Sort", "Accessible name of the sort choice of the dialog that manages the cards of the home page"),
            Small: true, Value: "order",
            Items: [
                { Value: "order", Text: _TF("Order", "Sort choice of the dialog that manages the cards of the home page: the order on the dashboard"), Title: _TF("The order on the home page (drag to change it)", "Tool tip of the order sort choice of the dialog that manages the cards of the home page") },
                { Value: "name", Text: _TF("Name", "Sort choice of the dialog that manages the cards of the home page: by card name") },
                { Value: "source", Text: _TF("Source", "Sort choice of the dialog that manages the cards of the home page: by the service that supplies the card") },
            ],
            OnChange: v => {
                sort = v;
                render();
            },
        });
        const sortable = homeSortable(list, {
            Item: ".HomeManageRow",
            Handle: ".HomeManageGrip",
            CanStart: () => canMove(),
            OnDrop: (item, prev) => {
                const id = item.dataset.card;
                order.splice(order.indexOf(id), 1);
                order.splice(prev ? order.indexOf(prev.dataset.card) + 1 : 0, 0, id);
                dirty();
            },
        });
        render();
        const body = Sw.el("div.HomeManage", {},
            Sw.el("div.HomeManageBar", {}, search.E, sorter.E),
            list, count);

        const r = await Sw.Dialog.Show({
            Title: _TF("Manage cards", "Title of the dialog that chooses, hides and orders the cards of the home page"),
            Icon: "sliders", Id: "home.manage", Class: "HomeManageDialog", Wide: true,
            Content: body,
            Buttons: [
                {
                    Text: _TF("Reset", "Button of the dialog that manages the cards of the home page: back to the default cards and order"),
                    Title: _TF("The default cards, order and sizes", "Tool tip of the reset button of the dialog that manages the cards of the home page"),
                    Kind: "ghost", Icon: "reset",
                    OnClick: () => {
                        const def = this.Defaults.filter(id => info.has(id));
                        order = def.concat(order.filter(id => def.indexOf(id) < 0));
                        shown = new Set(order.filter(id => this.Cards.get(id).Def.Show !== false));
                        sizes = {};
                        for (const x of info.values()) {
                            sizes[x.Id] = x.Sizes[0].Key;
                            if (x.Check)
                                x.Check.checked = shown.has(x.Id);
                            if (x.WidthCtl)
                                x.WidthCtl.Set(x.Sizes[0].W);
                            if (x.HeightCtl)
                                x.HeightCtl.Set(x.Sizes[0].H);
                        }
                        sort = "order";
                        sorter.Set("order");
                        search.Set("");
                        filter = "";
                        dirty();
                        render();
                        return false;
                    },
                },
                { Text: _TF("Cancel", "Button of the dialog that manages the cards of the home page: close without changes"), Dismiss: true },
                { Text: _TF("Save", "Button of the dialog that manages the cards of the home page: apply the choice"), Kind: "primary", Value: true },
            ],
        }).finally(() => {
            sortable.Dispose();
            Sw.Page.SetDirty("homeManage", false);
        });
        if (r !== true)
            return;
        //  the full order: the dialog's cards in its order, the other cards (not available now, not here now) where they were
        const full = this.Order();
        const others = full.filter(id => !info.has(id));
        const merged = order.slice();
        for (const id of others) {
            const i = full.indexOf(id);
            //  after the card that was before it
            let at = 0;
            for (let j = i - 1; j >= 0; --j) {
                const k = merged.indexOf(full[j]);
                if (k >= 0) {
                    at = k + 1;
                    break;
                }
            }
            merged.splice(at, 0, id);
        }
        const hidden = merged.filter(id => info.has(id) ? !shown.has(id) : this.IsHidden(id));
        //  the sizes: the dialog's choice (only those that differ from the default), the other cards keep theirs
        const map = Object.assign({}, this.Layout ? this.Layout.Sizes : {});
        for (const x of info.values()) {
            if (sizes[x.Id] && sizes[x.Id] !== x.Sizes[0].Key)
                map[x.Id] = sizes[x.Id];
            else
                delete map[x.Id];
        }
        //  (Save sets the layout before it waits for the server, so the grid follows at once)
        const saved = this.Save(merged, hidden, map);
        this.Sync();
        await saved;
    }
}
