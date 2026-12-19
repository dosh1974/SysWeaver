/**
 * @file stats.js - the statistics page of the service manager (stats.html, entry `statsMain`).
 * Classic script loaded with `<script defer>` after ../sw/core.js, ../sw/ui.js and ../explore/table.js.
 *
 * Page anatomy: a fill page (Sw.PageLayout Type "fill") with a Sw.Tabs that takes the rest of the height:
 *  - "All": the live table of every statistics value (Sw.Table of ../Api/debug/StatsTable, as the old menu item showed it),
 *  - one tab per plugin: a srcData/Plugins/Services/<Name>.js file embedded in the assembly of a registered service (or of one of
 *    its base classes). The tab text is <Name>, the tool tip names the services and the assembly (../Api/debug/StatsPlugins).
 *
 * Plugin contract (srcWeb/services/README.md "Statistics plugins"): the script (../Api/debug/StatsPlugin.js?"<Name>") is loaded when
 * its tab is first shown and defines the global function `swStatsPlugin_<Name>(ctx)`. It builds its view in `ctx.Element` and returns
 * `{ Update(ctx), Interval, Dispose() }` (or just the update function). While the tab is shown and the window is visible, the page gets
 * ../Api/debug/StatsValues every `Interval` ms (default 2000) and calls `Update(ctx)` with the new values in `ctx.Stats`.
 *
 * Globals defined: `statsMain`, class `StatsPluginContext`.
 */

/** The prefix of the global function of a plugin (ServiceManager.StatsPluginFunctionPrefix). */
const StatsPluginPrefix = "swStatsPlugin_";

/** The local storage key of the last shown tab. */
const StatsTabKey = "SysWeaver.Stats.Tab";

/** The default time between two updates of a plugin view (ms). */
const StatsDefaultInterval = 2000;

/**
 * One statistics value (C# SysWeaver.Stats).
 * @typedef {{System: string, Name: string, Value: *, TF: string, Description: string}} StatsValue
 */

/**
 * A plugin of the statistics page (C# ServiceManager.PluginInfo).
 * @typedef {{Name: string, Title: string, Desc: ?string, Icon: ?string, Tip: string, Assembly: string, Services: string[], Script: string}} StatsPluginInfo
 */

/**
 * What a plugin function gets: the tab element, the current values and helpers to find and format them.
 */
class StatsPluginContext {
    /**
     * @param {StatsPluginInfo} info - The plugin.
     * @param {HTMLElement} element - The element to build the view in (the tab content).
     * @param {function(string):void} select - Shows another tab by its name ("All" or a plugin name).
     */
    constructor(info, element, select) {
        /** @type {string} The name of the plugin (the tab text). */
        this.Name = info.Name;
        /** @type {StatsPluginInfo} The plugin as the server describes it. */
        this.Info = info;
        /** @type {HTMLElement} The element to build the view in. */
        this.Element = element;
        /** @type {StatsValue[]} The current values of every system (updated before each Update call). */
        this.Stats = [];
        /** @type {number} The time (Date.now()) of the current values. */
        this.Time = 0;
        /** @type {Map<string, StatsValue>} The values by "System\nName". */
        this.Map = new Map();
        this.SelectFn = select;
    }

    /**
     * Set new values (called by the page before Update).
     * @param {StatsValue[]} stats - The values.
     */
    SetStats(stats) {
        this.Stats = Array.isArray(stats) ? stats : [];
        this.Time = Date.now();
        const m = new Map();
        for (const s of this.Stats)
            m.set(s.System + "\n" + s.Name, s);
        this.Map = m;
    }

    /**
     * Find a value.
     * @param {string} system - The system, ex: "HttpServer".
     * @param {string} name - The name, ex: "Session.Current".
     * @returns {?StatsValue} The value, null if there is none.
     */
    Get(system, name) {
        return this.Map.get(system + "\n" + name) || null;
    }

    /**
     * The raw value of a statistic.
     * @param {string} system - The system.
     * @param {string} name - The name.
     * @param {*} [fallback] - Returned when there is no such value (default null).
     * @returns {*} The value.
     */
    Value(system, name, fallback) {
        const s = this.Get(system, name);
        return s ? s.Value : (fallback === undefined ? null : fallback);
    }

    /**
     * The values of a system, in the order the server sent them.
     * @param {string} system - The system.
     * @param {string} [prefix] - Only names that start with this text.
     * @returns {StatsValue[]} The values.
     */
    List(system, prefix) {
        return this.Stats.filter(s => s.System === system && (!prefix || String(s.Name).startsWith(prefix)));
    }

    /**
     * The names of the systems that have values, in the order the server sent them.
     * @returns {string[]} The systems.
     */
    Systems() {
        return [...new Set(this.Stats.map(s => s.System))];
    }

    /**
     * The failures of a system: the exception trackers ("<Prefix>Count", "<Prefix>Time" and "<Prefix>Exception", C# ExceptionTracker.GetStats)
     * that counted at least one failure, the latest first.
     * @param {string} system - The system.
     * @returns {Array<{Prefix: string, Count: number, Time: ?string, Exception: ?string}>} The failures.
     */
    Errors(system) {
        const list = this.List(system);
        const res = [];
        for (const s of list) {
            const n = String(s.Name);
            if (!n.endsWith("Count"))
                continue;
            const prefix = n.substring(0, n.length - 5);
            const time = this.Get(system, prefix + "Time");
            if (!time || !String(time.TF).startsWith("DateTime"))
                continue;
            const count = Number(s.Value) || 0;
            if (count <= 0)
                continue;
            const ex = this.Get(system, prefix + "Exception");
            res.push({ Prefix: prefix.replace(/\.$/, ""), Count: count, Time: time.Value, Exception: ex ? ex.Value : null });
        }
        res.sort((a, b) => String(b.Time).localeCompare(String(a.Time)));
        return res;
    }

    /**
     * A readable label for a statistics name: the prefix removed, the dots and camel case turned into words, in sentence case
     * (ex: "LockContentionCount" -> "Lock contention count", "Session.Total" with the prefix "Session." -> "Total"). Words in capitals
     * stay as they are.
     * @param {string} name - The name.
     * @param {string} [prefix] - A prefix to remove.
     * @returns {string} The label.
     */
    Label(name, prefix) {
        let n = String(name || "");
        if (prefix && n.startsWith(prefix) && n.length > prefix.length)
            n = n.substring(prefix.length);
        if (/\s/.test(n))
            return n;
        const words = n.split(".").filter(x => x).map(x => Sw.Format.RemoveCamelCase(x)).join(" ").split(/\s+/).filter(x => x);
        return words.map((w, i) => /^[A-Z][a-z]+$/.test(w) && i > 0 ? w.toLowerCase() : w).join(" ");
    }

    /**
     * The type and format of a value (its TF: "TypeName|Format").
     * @param {StatsValue} s - The value.
     * @returns {{Type: string, Format: string}} The type and the format ("" if none).
     */
    static TypeOf(s) {
        const tf = String((s && s.TF) || "String");
        const i = tf.indexOf("|");
        return i < 0 ? { Type: tf, Format: "" } : { Type: tf.substring(0, i), Format: tf.substring(i + 1) };
    }

    /**
     * The value as a short text, formatted like the table formats it (its type and format, Sw.Format.Value).
     * @param {?StatsValue} s - The value (null gives "").
     * @returns {string} The text.
     */
    Text(s) {
        if (!s)
            return "";
        const t = StatsPluginContext.TypeOf(s);
        const r = Sw.Format.Value(t.Type, s.Value, t.Format);
        return r && r.Text !== undefined ? String(r.Text) : String(s.Value ?? "");
    }

    /**
     * Render a value into an element like a table cell (Sw.Cells.Update: links, durations, sizes, live times ...).
     * @param {HTMLElement} el - The element.
     * @param {?StatsValue} s - The value (null empties the element).
     * @param {boolean} [flash] - Highlight a change.
     */
    Cell(el, s, flash) {
        if (!s) {
            el.textContent = "";
            return;
        }
        const t = StatsPluginContext.TypeOf(s);
        Sw.Cells.Update(el, t.Type, s.Value, flash ? "sw-flash" : null, t.Format || null);
    }

    /**
     * A number with thousands grouping and fixed decimals (Sw.Format.Number).
     * @param {*} v - The value.
     * @param {number} [decimals] - The decimals (default 0).
     * @returns {string} The text.
     */
    Number(v, decimals) {
        return Sw.Format.Number(Number(v) || 0, decimals || 0);
    }

    /**
     * A small line chart of the latest values of a number (a sparkline, svg.st-trend), for a KPI tile or a card.
     * @param {object} [o] - Options: Max (the number of values kept, default 60), Label (the accessible name).
     * @returns {{E: SVGElement, Push: function(number):void, Values: number[]}} The chart; Push adds a value and draws it.
     */
    Trend(o) {
        o = o || {};
        const max = o.Max > 1 ? o.Max : 60;
        const ns = "http://www.w3.org/2000/svg";
        const svg = document.createElementNS(ns, "svg");
        svg.setAttribute("class", "st-trend");
        svg.setAttribute("viewBox", "0 0 100 24");
        svg.setAttribute("preserveAspectRatio", "none");
        svg.setAttribute("role", "img");
        if (o.Label)
            svg.setAttribute("aria-label", o.Label);
        const area = document.createElementNS(ns, "polygon");
        area.setAttribute("class", "st-trend-area");
        const line = document.createElementNS(ns, "polyline");
        line.setAttribute("class", "st-trend-line");
        line.setAttribute("vector-effect", "non-scaling-stroke");
        svg.append(area, line);
        /** @type {number[]} */
        const values = [];
        const push = v => {
            values.push(Number(v) || 0);
            while (values.length > max)
                values.shift();
            const hi = Math.max(...values, 0);
            const lo = Math.min(...values, 0);
            const range = hi - lo || 1;
            //  The values present fill the width (the line gets denser until Max values are kept)
            const step = 100 / Math.max(1, values.length - 1);
            const x0 = values.length > 1 ? 0 : 100;
            const pts = values.map((y, i) => (x0 + i * step).toFixed(2) + "," + (23 - (y - lo) / range * 22).toFixed(2));
            line.setAttribute("points", pts.join(" "));
            area.setAttribute("points", pts.length > 1 ? x0.toFixed(2) + ",24 " + pts.join(" ") + " 100,24" : "");
        };
        return { E: svg, Push: push, Values: values };
    }

    /**
     * Show another tab of the page.
     * @param {string} name - "All" or the name of a plugin.
     */
    Select(name) {
        this.SelectFn(name);
    }

    /**
     * A card that lists values as rows (name, value, description as the tool tip), the shared part of most plugins.
     * Callable once per card; call the returned Update(ctx) with each update.
     * @param {object} o - Options: Title, Sub, Span (grid columns, default 6), Rows (function(ctx) -> StatsValue[], or an array of
     *  [system, name, label?]), Strip (a name prefix that the labels leave out, ex: "Session."), Empty (text when there are no rows).
     *  The label of a row is its name as a readable text (Label), the description of the value is its tool tip.
     * @returns {{Card: object, Update: function(StatsPluginContext):void}} The card and its update function.
     */
    ValueList(o) {
        const list = Sw.el("dl.st-values");
        const empty = Sw.el("p.st-empty", { text: o.Empty || _TF("No values.", "Text of a card of the statistics page that has no values to show") });
        const card = Sw.Card({ Title: o.Title, Sub: o.Sub, Span: o.Span || 6, Body: [list, empty] });
        /** @type {Map<string, {Row: HTMLElement, Value: HTMLElement, Last: *}>} */
        const rows = new Map();
        const update = ctx => {
            const items = typeof o.Rows === "function"
                ? o.Rows(ctx).map(s => ({ S: s, Label: ctx.Label(s.Name, o.Strip) }))
                : (o.Rows || []).map(r => ({ S: ctx.Get(r[0], r[1]), Label: r[2] || r[1] })).filter(x => x.S);
            const seen = new Set();
            let prev = null;
            for (const it of items) {
                const key = it.S.System + "\n" + it.S.Name;
                seen.add(key);
                let r = rows.get(key);
                if (!r) {
                    const v = Sw.el("dd.st-value");
                    const row = Sw.el("div.st-row", null, Sw.el("dt.st-name", { text: it.Label }), v);
                    r = { Row: row, Value: v, Last: undefined };
                    rows.set(key, r);
                }
                if (it.S.Description)
                    r.Row.title = it.S.Description;
                const json = JSON.stringify(it.S.Value);
                if (json !== r.Last) {
                    ctx.Cell(r.Value, it.S, r.Last !== undefined);
                    r.Last = json;
                }
                //  Keep the order of the items
                const want = prev ? prev.nextSibling : list.firstChild;
                if (want !== r.Row)
                    list.insertBefore(r.Row, want);
                prev = r.Row;
            }
            for (const [k, r] of rows) {
                if (!seen.has(k)) {
                    r.Row.remove();
                    rows.delete(k);
                }
            }
            empty.hidden = rows.size > 0;
        };
        return { Card: card, Update: update };
    }
}

/**
 * Entry point of stats.html.
 * @returns {Promise<void>}
 */
function statsMain() {
    return Sw.Page.Main(async () => {
        const allName = _TF("All", "Name of the tab of the statistics page that shows every value in a table");
        const page = Sw.PageLayout({
            Type: "fill",
            Title: _TF("Statistics", "Title of the page with the statistics of the systems and services of the server"),
            Description: _TF("Counters and values of the systems and services. The other tabs show the values of a service in its own way.", "Description of the statistics page"),
        });

        //  The first tab: the url hash ("stats.html#HttpServer"), else the last shown one, else "All" (read before a tab is shown)
        let wanted = "";
        try {
            wanted = decodeURIComponent((location.hash || "").substring(1));
        }
        catch {
            //  A broken hash: the last shown tab
        }
        if (!wanted) {
            try {
                wanted = localStorage.getItem(StatsTabKey) || "";
            }
            catch {
                wanted = "";
            }
        }

        /** @type {Map<string, {Info: ?StatsPluginInfo, Tab: object, Started: boolean, Ctx: ?StatsPluginContext, View: ?object}>} The tabs by name. */
        const tabs = new Map();
        let timer = 0;
        let activeName = "";

        const tabsCtl = new Sw.Tabs({
            Label: _TF("Statistics views", "Accessible name of the tabs of the statistics page"),
            Class: "sw-fill st-tabs",
            OnSelect: tab => onSelect(tab.Id),
        });
        page.Add(tabsCtl.E);

        /** Show a tab by name. @param {string} name The tab name. */
        const select = name => {
            const t = tabs.get(name);
            if (t)
                tabsCtl.Select(t.Tab);
        };

        //  The "All" tab: the live table (the table updates itself)
        const allHost = Sw.el("div.st-all.sw-table-fill");
        const allTab = tabsCtl.Add({
            Id: "All", Title: allName, Select: false,
            Tip: _TF("Every statistics value of every system and service, as a table", "Tool tip of the tab of the statistics page that shows every value"),
            Content: allHost,
        });
        tabs.set("All", { Info: null, Tab: allTab, Started: false, Ctx: null, View: null });

        /**
         * Stop the updates of the plugin view.
         */
        const stopUpdates = () => {
            if (timer)
                clearTimeout(timer);
            timer = 0;
        };

        /**
         * Get the values and update the view of a plugin tab, then again after its interval (while it is the shown tab).
         * @param {string} name The tab name.
         */
        const update = async name => {
            stopUpdates();
            const t = tabs.get(name);
            if (!t || !t.View || activeName !== name)
                return;
            if (!document.hidden) {
                try {
                    const stats = await Sw.Net.Get("../Api/debug/StatsValues", { NoNavigate: true });
                    if (activeName !== name)
                        return;
                    t.Ctx.SetStats(stats);
                    t.View.Update(t.Ctx);
                }
                catch (e) {
                    //  A live view: it keeps its last values, the next update retries (a lost connection is the shell's connection line)
                    console.warn("Statistics plugin \"" + name + "\" failed to update", e);
                }
            }
            if (activeName === name)
                timer = setTimeout(() => update(name), Math.max(500, Number(t.View.Interval) || StatsDefaultInterval));
        };

        /**
         * Load the script of a plugin.
         * @param {StatsPluginInfo} info The plugin.
         * @returns {Promise<function>} The plugin function.
         */
        const loadPlugin = info => new Promise((resolve, reject) => {
            const fnName = StatsPluginPrefix + info.Name;
            if (typeof window[fnName] === "function") {
                resolve(window[fnName]);
                return;
            }
            const s = document.createElement("script");
            s.src = "../Api/" + info.Script;
            s.onload = () => typeof window[fnName] === "function"
                ? resolve(window[fnName])
                : reject(new Error(_T("The script of \"{0}\" does not define the function {1}.", info.Name, fnName, "Error of the statistics page when a plugin script is broken, {0} is the plugin name, {1} a function name")));
            s.onerror = () => reject(new Error(_T("The script of \"{0}\" could not be loaded.", info.Name, "Error of the statistics page when a plugin script fails to load, {0} is the plugin name")));
            document.head.append(s);
        });

        /**
         * Start a plugin tab (the first time it is shown): load its script and let it build its view.
         * @param {object} t The tab entry.
         */
        const startPlugin = async t => {
            t.Started = true;
            const host = t.Tab.Content;
            const loading = Sw.StateView({ Kind: "loading", Title: _TF("Loading...", "Shown in a tab of the statistics page while its view loads") });
            host.replaceChildren(loading.E);
            try {
                const fn = await loadPlugin(t.Info);
                const view = Sw.el("div.st-view");
                const ctx = new StatsPluginContext(t.Info, view, select);
                ctx.SetStats(await Sw.Net.Get("../Api/debug/StatsValues", { NoNavigate: true }));
                host.replaceChildren(view);
                let v = await fn(ctx);
                if (typeof v === "function")
                    v = { Update: v };
                if (!v || typeof v.Update !== "function")
                    v = { Update: () => { } };
                t.Ctx = ctx;
                t.View = v;
                v.Update(ctx);
                if (activeName === t.Info.Name)
                    timer = setTimeout(() => update(t.Info.Name), Math.max(500, Number(v.Interval) || StatsDefaultInterval));
            }
            catch (e) {
                console.error("Statistics plugin \"" + t.Info.Name + "\" failed", e);
                host.replaceChildren(Sw.StateView({
                    Kind: "error",
                    Title: _T("\"{0}\" could not be shown", t.Info.Title || t.Info.Name, "Title of the error in a tab of the statistics page, {0} is the tab name"),
                    Text: String((e && e.message) || e),
                }).E);
            }
        };

        /**
         * A tab was selected.
         * @param {string} name The tab name.
         */
        const onSelect = name => {
            stopUpdates();
            activeName = name;
            try {
                localStorage.setItem(StatsTabKey, name);
            }
            catch {
                //  No storage (private mode): the page starts on the "All" tab next time
            }
            const t = tabs.get(name);
            if (!t || !t.Info)
                return;
            if (!t.Started)
                startPlugin(t);
            else if (t.View)
                update(name);
        };

        //  Update at once when the window is shown again
        document.addEventListener("visibilitychange", () => {
            if (!document.hidden && activeName)
                update(activeName);
        });

        //  The plugin tabs
        /** @type {StatsPluginInfo[]} */
        let plugins = [];
        try {
            plugins = (await Sw.Net.Get("../Api/debug/StatsPlugins", { NoNavigate: true })) || [];
        }
        catch (e) {
            console.warn("The statistics plugins could not be listed", e);
        }
        for (const p of plugins) {
            if (!p || !p.Name || tabs.has(p.Name))
                continue;
            const content = Sw.el("div.st-plugin");
            //  (the tab id is the name: the url hash "#<Name>" opens the tab; the title and description come from the plugin's json)
            const tab = tabsCtl.Add({ Id: p.Name, Title: p.Title || p.Name, Tip: [p.Desc, p.Tip].filter(Boolean).join("\n\n"), Content: content, Select: false });
            tabs.set(p.Name, { Info: p, Tab: tab, Started: false, Ctx: null, View: null });
        }

        select(tabs.has(wanted) ? wanted : "All");

        await Sw.Table.Create({
            Url: "../Api/debug/StatsTable",
            Element: allHost,
            Fill: true,
            Name: _TF("Statistics", "Title of the page with the statistics of the systems and services of the server"),
        });
    });
}
