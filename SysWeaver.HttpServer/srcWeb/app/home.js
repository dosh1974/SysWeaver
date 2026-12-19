/**
 * @file Script of the Home page (app/Home.html), the first main-menu item for signed in users: a card dashboard the user arranges
 * (Design v2, PORTING.md B11). Loaded with a static `<script defer>` tag after ../sw/core.js, ../sw/ui.js and homecards.js (the dashboard:
 * HomeDashboard, HomeCardContext); started by `<body data-sw-main="homeMain()">`. Home.html is a server template (application name and
 * description, session nick name, start time, version) and holds the page header: the user image (an upload target when the custom user
 * image service exists), the application name as the title and the greeting + description as the subtitle (decision 43 / 9.3), the status
 * and the "Manage" button. home.js adds:
 *  - the passkey card on top ("Sign in easier and more secure", accent colored; homePassKey): when the passkey service runs, the browser can use
 *    passkeys and the user has none on this device (Api/auth/passkey/SuggestPassKey); "Add passkey" adds one from the card, "Not now" hides it
 *    for 30 days (localStorage "SysWeaver.Home.PassKeyLater"; "SysWeaver.Home.PassKey" draws it from the first paint when the last visit showed it),
 *  - the overall status badge in the header (connected / not connected, the server time; problems when known),
 *  - the built-in cards (homeBuiltInCards) of the dashboard: the KPI tiles (managed services, uptime, version, problems in 24 h), the server
 *    facts strip (CPUs, memory, processes, drives; each opens its page), the shortcut tiles (top level menu pages), the "Recent pages" and
 *    "Most used" cards (Sw.Shell.App.GetQuickLinks and localStorage "SysWeaver.RecentPages") and the "Problems" card (the latest failures of
 *    the exception trackers, Api/debug/ProblemsTable; the log on older servers); a card the user may not have is left out,
 *  - the cards of the home card plugins of the running services (homeLoadPlugins: Api/HomeCardPlugins, swHomeCard_<Name>),
 *  - the custom cards users made from tables and charts ("Add to home page"; HomeDashboard.LoadCustom: Api/GetHomeCustomCards),
 *  - the getting started hint.
 *
 * Globals defined: `homeMain`, `homeUploaded` and the page helpers home* (ex: `homeBuiltInCards`, `homeLoadPlugins`, `homeProblemRows`).
 * Dependencies: Sw core / ui (`Sw.Page`, `Sw.Net`, `Sw.Url`, `Sw.InterOp`, `Sw.Info`, `Sw.Fail`, `Sw.SetImageSource`, `Sw.PageHeader` markup,
 * `Sw.StateView`, `Sw.Badge`, `Sw.Button`), homecards.js; loaded on demand: common/fileUploader.js (`Sw.Upload`, SysWeaver.MicroService.FileUploader).
 * Convention: the user image only becomes an upload target when the server hosts
 * `SysWeaver.MicroService.CustomUserImageService`; a changed image is broadcast as the InterOp message
 * `UserImageChanged` (the shell refreshes its user button).
 */
"use strict";

/**
 * Report the result of a user image upload (only the first file is reported): toasts, switch the image to the large
 * variant (or reload it) and broadcast `UserImageChanged`.
 * @param {HTMLImageElement} img - The user image element.
 * @param {{Status:number[], Error:Error}} res - Result of Sw.Upload.Files.
 * @param {File[]|FileList} files - The uploaded files.
 * @returns {void}
 */
function homeUploaded(img, res, files) {
    if (res.Error) {
        Sw.Fail(res.Error.message || String(res.Error));
        return;
    }
    const name = files[0].name;
    const status = res.Status[0];
    const S = Sw.Upload.Status;
    switch (status) {
        case S.AlreadyUploaded:
            Sw.Info(_T("User image \"{0}\" was already uploaded", name, "Text displayed when the user image that was uploaded to a server is the same as the current user image.{0} is replaced with the name of the user image file"));
            Sw.InterOp.Post("UserImageChanged");
            break;
        case S.None:
            Sw.Info(_T("Uploaded user image \"{0}\"", name, "Text displayed when a user image file was successfully uploaded to a server.{0} is replaced with the name of the user image file"));
            {
                const src = img.src;
                if (src.endsWith("/small"))
                    img.src = src.substring(0, src.length - 5) + "large";
                else
                    Sw.SetImageSource(img, src, { FlushCache: true });
            }
            Sw.InterOp.Post("UserImageChanged");
            break;
        default:
            Sw.Fail(_T("{0}, when uploading user image \"{1}\"", Sw.Upload.StatusText(status), name, "Text displayed when uploading of a user image file to a server failed.{0} is replaced with a message as to why the file failed.{1} is replaced with the name of the user image file"));
            break;
    }
}

/**
 * The application shell that shows this page (same origin top window with Sw.Shell.App.GetQuickLinks), else null
 * (stand alone, or an old shell).
 * @returns {object|null} The shell (Sw.Shell.App of the top window).
 */
function homeShell() {
    try {
        const app = window.top !== window.self ? window.top.SysWeaverApp : null;
        return (app && typeof app.GetQuickLinks === "function") ? app : null;
    }
    catch {
        return null;
    }
}

/**
 * Test if keyboard short cut hints are worth showing (the shell's Sw.Shell.HasKeyboard: not on phones / touch only devices).
 * @returns {boolean} True on devices with a keyboard.
 */
function homeHasKeyboard() {
    try {
        const f = window.top.Sw && window.top.Sw.Shell && window.top.Sw.Shell.HasKeyboard;
        if (typeof f === "function")
            return f();
    }
    catch {
    }
    if (Sw.Layout.Mobile)
        return false;
    return !Sw.Platform.IsTouch || window.matchMedia("(any-pointer: fine)").matches;
}

/**
 * The getting started hint (inside the shell): keyboard devices also get the menu search hot key (Alt+M), phones are told where
 * the menu is.
 * @param {boolean} haveLinks True when quick links are shown above the hint.
 * @returns {string} The hint text.
 */
function homeHint(haveLinks) {
    if (Sw.Layout.Mobile)
        return haveLinks
            ? _TF("Choose a page above, or open the menu with the button at the top left.", "Hint on the home page of the application on phones and tablets, below a list of quick links")
            : _TF("Choose a page in the menu to get started.", "Hint on the home page of the application on phones and tablets");
    if (homeHasKeyboard())
        return haveLinks
            ? _TF("Choose a page above or in the menu. To find a page, type its name in the box above the menu (or press Alt+M).", "Hint on the home page of the application below a list of quick links, Alt+M is a keyboard short cut that moves the focus to the menu search box")
            : _TF("Choose a page in the menu to get started. To find a page, type its name in the box above the menu (or press Alt+M).", "Hint on the home page of the application, Alt+M is a keyboard short cut that moves the focus to the menu search box");
    return haveLinks
        ? _TF("Choose a page above or in the menu. To find a page, type its name in the box above the menu.", "Hint on the home page of the application on touch devices, below a list of quick links")
        : _TF("Choose a page in the menu to get started. To find a page, type its name in the box above the menu.", "Hint on the home page of the application on touch devices");
}

/**
 * The current server time (synced by Sw.Session), else the local time.
 * @returns {Date} Now.
 */
function homeNow() {
    return (Sw.Session && Sw.Session.TimeOffset !== undefined) ? Sw.Session.ServerTime() : new Date();
}

/**
 * A short relative time ("2 minutes ago", "yesterday") in the user's language (Intl.RelativeTimeFormat).
 * @param {number} ms - The time (ms since 1970).
 * @returns {string} The text ("" for an unknown time).
 */
function homeAgo(ms) {
    if (!(ms > 0))
        return "";
    const s = Math.round((ms - Date.now()) / 1000);
    let rtf;
    try {
        rtf = new Intl.RelativeTimeFormat(Sw.I18n && typeof Sw.I18n.Language === "function" ? Sw.I18n.Language() : undefined, { numeric: "auto" });
    }
    catch {
        rtf = new Intl.RelativeTimeFormat(undefined, { numeric: "auto" });
    }
    const a = Math.abs(s);
    if (a < 45)
        return rtf.format(0, "second");
    if (a < 60)
        return rtf.format(s, "second");
    if (a < 3600)
        return rtf.format(Math.round(s / 60), "minute");
    if (a < 86400)
        return rtf.format(Math.round(s / 3600), "hour");
    return rtf.format(Math.round(s / 86400), "day");
}

/**
 * Parse a template time stamp (UTC "yyyy-MM-dd HH:mm:ss", ex: main.Home[data-appstart] = EnvInfo.AppStart).
 * @param {string} s - The text.
 * @returns {Date|null} The time, null when unknown (not templated, ex: ?raw).
 */
function homeParseUtc(s) {
    s = String(s || "");
    if (!/^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d$/.test(s))
        return null;
    const d = new Date(s.replace(" ", "T") + "Z");
    return isNaN(d.getTime()) ? null : d;
}

/**
 * Server start time from the template attribute main.Home[data-appstart] (EnvInfo.AppStart: UTC "yyyy-MM-dd HH:mm:ss").
 * @param {HTMLElement} main The page (main.Home).
 * @returns {Date|null} The start time, null when unknown (not templated, ex: ?raw).
 */
function homeAppStart(main) {
    return homeParseUtc(main.dataset.appstart);
}

/**
 * The greeting of the subtitle by the time of the day ("Good morning, debug"); the server text of the template (the welcome sentence) stays
 * when the nick name is unknown.
 * @param {HTMLElement} main The page (main.Home, data-nick = Session.NickName).
 */
function homeGreeting(main) {
    const g = main.querySelector(".HomeGreeting");
    if (!g)
        return;
    const nick = String(main.dataset.nick || "").trim();
    //  (signed out: the server leaves the name of an unknown variable, ex: "@Session.NickName")
    if (!nick || nick.indexOf("${") >= 0 || /^[@#]?Session\./.test(nick)) {
        if (/Session\./.test(g.textContent))
            g.textContent = _T("Welcome.", "Greeting on the home page when nobody is signed in");
        return;
    }
    const h = new Date().getHours();
    g.textContent = h < 5 || h >= 18
        ? _T("Good evening, {0}.", nick, "Greeting on the home page in the evening (18:00 - 05:00).{0} is replaced with the name of the signed in user")
        : (h < 12
            ? _T("Good morning, {0}.", nick, "Greeting on the home page in the morning (05:00 - 12:00).{0} is replaced with the name of the signed in user")
            : _T("Good afternoon, {0}.", nick, "Greeting on the home page in the afternoon (12:00 - 18:00).{0} is replaced with the name of the signed in user"));
}

/**
 * Create a KPI tile (div.sw-card.sw-kpi, or a button when it opens a page): an icon and a label, the value (Saira) with an optional unit and a sub line.
 * @param {object} o - Options.
 * @param {string} o.Icon - Sw.Icon name (inline line icon).
 * @param {string} o.Label - What the value is.
 * @param {string} [o.Title] - Tool tip (details).
 * @param {string|function():string} [o.Url] - Page to open on a click (inside the shell); a function when it is known later (a reserved tile).
 * @param {boolean} [o.Loading] - A reserved tile: the value is a skeleton until the data arrives (class HomeLoading).
 * @returns {{E: HTMLElement, Value: HTMLElement, Unit: HTMLElement, Sub: HTMLElement}} The tile and its parts (for updates).
 */
function homeKpi(o) {
    const value = Sw.el("span.HomeKpiValue");
    const unit = Sw.el("small");
    const sub = Sw.el("div.sw-kpi-sub");
    const parts = [
        Sw.el("div.sw-kpi-label", {}, Sw.Icon(o.Icon), Sw.el("span", { text: o.Label })),
        Sw.el("div.sw-kpi-value", {}, value, unit),
        sub,
    ];
    let e;
    if (o.Url) {
        e = Sw.el("button.sw-card.sw-kpi", { type: "button", title: o.Title || o.Label }, ...parts);
        e.addEventListener("click", ev => {
            if (Sw.BadClick(ev))
                return;
            Sw.Page.Navigate(typeof o.Url === "function" ? o.Url() : o.Url, "_self");
        });
    }
    else
        e = Sw.el("div.sw-card.sw-kpi", { title: o.Title || o.Label }, ...parts);
    if (o.Loading) {
        e.classList.add("HomeLoading");
        e.setAttribute("aria-busy", "true");
    }
    if (Sw.Hint)
        Sw.Hint.Attach(e);
    return {
        E: e, Value: value, Unit: unit, Sub: sub,
        /** The data arrived: the skeleton goes. */
        Loaded() {
            e.classList.remove("HomeLoading");
            e.removeAttribute("aria-busy");
        },
    };
}

/**
 * A reserved server facts strip (the place of the "Server" card while it loads): the labels with skeleton values.
 * @param {number} n The number of facts.
 * @returns {HTMLElement} The strip (dl.sw-facts.HomeFacts.HomeLoading).
 */
function homeFactsSkeleton(n) {
    const dl = Sw.el("dl.sw-card.sw-facts.HomeFacts.HomeLoading", { attrs: { "aria-label": _TF("Server", "Accessible name of the server facts on the home page"), "aria-busy": "true" } });
    for (let i = 0; i < n; ++i)
        dl.append(Sw.el("div.sw-fact", {}, Sw.el("dt", {}, Sw.el("span.HomeSkel")), Sw.el("dd", {}, Sw.el("span.HomeSkel.HomeSkelValue"))));
    return dl;
}

/**
 * A reserved problems card (the place of the "Problems" card while it loads): the title and three skeleton rows.
 * @returns {HTMLElement} The card.
 */
function homeProblemsSkeleton() {
    const ul = Sw.el("ul.sw-rows.HomeSkelRows", { attrs: { "aria-hidden": "true" } });
    for (let i = 0; i < 3; ++i)
        ul.append(Sw.el("li", {}, Sw.el("span.HomeSkel.HomeSkelBadge"), Sw.el("span.sw-rows-text", {}, Sw.el("span.HomeSkel"))));
    return Sw.el("section.sw-card.HomeCard.HomeProblems.HomeLoading", { attrs: { "aria-busy": "true" } },
        Sw.el("div.sw-card-head", {}, Sw.el("h2", { text: _TF("Problems", "Title of the card with the latest logged warnings and errors on the home page") })), ul);
}

/**
 * The uptime tile from the template start time (whole minutes, the two largest units: "4 h 59 min", "2 d 3 h"; updated twice a minute).
 * @param {Date} start The server start time.
 * @param {HomeCardContext} ctx The card (the updates stop when it is hidden).
 * @returns {HTMLElement} The tile.
 */
function homeUptime(start, ctx) {
    const since = Sw.Format.TimeStamp(start)[1];
    const k = homeKpi({
        Icon: "clock",
        Label: _TF("Service uptime", "Label of the tile with the time the service has been running, on the home page"),
        Title: _T("The service started {0}", since, "Tool tip of the service uptime on the home page.{0} is replaced with the date and time the service started"),
    });
    const sameDay = start.toDateString() === new Date().toDateString();
    k.Sub.textContent = sameDay
        ? _T("Since {0} today", Sw.Format.Time(start, false), "Sub line of the server uptime tile on the home page.{0} is replaced with the time the server started (hours and minutes)")
        : _T("Since {0}", since, "Sub line of the server uptime tile on the home page.{0} is replaced with the date and time the server started");
    const update = () => {
        const min = Math.floor(Math.max(0, homeNow().getTime() - start.getTime()) / 60000);
        const d = Math.floor(min / 1440);
        const h = Math.floor(min / 60) % 24;
        const m = min % 60;
        k.Value.textContent = d > 0
            ? _T("{0} d {1} h", d, h, "Server uptime on the home page in days and hours.{0} is replaced with the number of days, {1} with the hours")
            : (h > 0
                ? _T("{0} h {1} min", h, m, "Server uptime on the home page in hours and minutes.{0} is replaced with the number of hours, {1} with the minutes")
                : _T("{0} min", m, "Server uptime on the home page in minutes.{0} is replaced with the number of minutes"));
    };
    update();
    ctx.Every(30000, update);
    return k.E;
}

/**
 * The application version (template attribute main.Home[data-appversion]: EnvInfo.AppVersion, AppInfoParams.AppVersion from the
 * *.Services.json, else the version of the executable), without a "+<source revision>" suffix; "" when the page was not templated (ex: ?raw).
 * @param {HTMLElement} main The page (main.Home).
 * @returns {string} The full version text.
 */
function homeVersionText(main) {
    const v = String(main.dataset.appversion || "").trim();
    return !v || v.indexOf("${") >= 0 ? "" : v;
}

/**
 * The application version tile (homeVersionText) and the build date below (main.Home[data-appbuild]: EnvInfo.AppBuildTime, UTC
 * "yyyy-MM-dd HH:mm:ss"); the tool tip has the full version and the build time. The build line is left out when the build time is unknown
 * (single file apps).
 * @param {HTMLElement} main The page (main.Home).
 * @returns {?HTMLElement} The tile, null when the version is unknown.
 */
function homeVersion(main) {
    const v = homeVersionText(main);
    if (!v)
        return null;
    const short = v.split("+")[0] || v;
    let tip = _T("Application version {0}", v, "Tool tip of the application version on the home page.{0} is replaced with the full version text");
    const k = homeKpi({ Icon: "layers", Label: _TF("Version", "Label of the application version tile on the home page") });
    k.Value.textContent = short;
    const built = homeParseUtc(main.dataset.appbuild);
    if (built) {
        k.Sub.textContent = _T("Built {0}", Sw.Format.DateText(built), "Sub line of the application version tile on the home page.{0} is replaced with the date the application was built (the last write time of its main file)");
        tip += "\n" + _T("Built {0}", Sw.Format.TimeStamp(built)[1], "Tool tip line of the application version tile on the home page.{0} is replaced with the date and time the application was built (the last write time of its main file)");
    }
    k.E.title = tip;
    return k.E;
}

/**
 * May the signed in user see the service facts of the home page (uptime, version and build date)? Ops, Admin, Dev and Debug only.
 * @returns {Promise<boolean>}
 */
async function homeMaySeeFacts() {
    try {
        return await Sw.Access.Can("Ops,Admin,Dev,Debug");
    }
    catch {
        return false;
    }
}

/**
 * The header status badge: connected to the server (and the server time) or not, refreshed every 10 s and on online / offline changes;
 * a warning when problems were logged in the last 24 hours (homeProblems calls SetProblems).
 * Inside the app shell the sidebar footer already says "Connected, server time ..." on every page, so there the badge only shows when it
 * has news (not connected, problems); stand alone (no shell) it always shows.
 * @param {HTMLElement} main The page (main.Home).
 * @returns {{SetProblems: function(number):void}} Updater.
 */
function homeStatus(main) {
    const host = main.querySelector(".sw-ph-status");
    const badge = Sw.el("span.sw-badge.HomeStatus", { attrs: { role: "status" } }, Sw.el("span.HomeDot", { attrs: { "aria-hidden": "true" } }), Sw.el("span.HomeStatusText"));
    let inShell = false;
    try {
        inShell = window.top !== window && !!window.top.SysWeaverApp;
    }
    catch {
    }
    if (host) {
        host.append(badge);
        host.hidden = false;
    }
    let problems = 0;
    /** Refresh the badge. */
    const update = () => {
        let online = navigator.onLine !== false;
        try {
            const s = window.top.Sw && window.top.Sw.Session;
            if (s && s.Blocked)
                online = false;
        }
        catch {
        }
        const time = Sw.Format.Time(homeNow(), false);
        badge.className = "sw-badge sw-noicon HomeStatus " + (!online ? "sw-error" : (problems > 0 ? "sw-warning" : "sw-ok"));
        badge.lastChild.textContent = !online
            ? _TF("Not connected to the service", "Status line on the home page of the application when the service cannot be reached")
            : (problems > 0
                ? (problems === 1
                    ? _TF("Connected, 1 problem in 24 h", "Status badge on the home page when exactly one part of the system failed (or one warning or error was logged) in the last 24 hours")
                    : _T("Connected, {0} problems in 24 h", problems, "Status badge on the home page when warnings or errors were logged in the last 24 hours.{0} is replaced with their number"))
                : _T("Connected to the service, server time {0}", time, "Status line on the home page of the application.{0} is replaced with the current time of the server (hours and minutes)"));
        badge.title = online
            ? _T("Connected to the service, server time {0}", time, "Status line on the home page of the application.{0} is replaced with the current time of the server (hours and minutes)")
            : badge.lastChild.textContent;
        if (host)
            host.hidden = inShell && online && problems <= 0;
    };
    update();
    setInterval(update, 10000);
    window.addEventListener("online", update);
    window.addEventListener("offline", update);
    return {
        SetProblems(n) {
            problems = n | 0;
            update();
        },
    };
}

/**
 * Add one fact to the server facts strip (dl.sw-facts): a label and a value; a button when it opens a page.
 * @param {HTMLElement} dl The strip.
 * @param {string} label The label.
 * @param {string} value The value.
 * @param {string} title The tool tip.
 * @param {string} [url] Page to open (inside the shell).
 */
function homeFact(dl, label, value, title, url) {
    let v;
    if (url) {
        v = Sw.el("button.sw-fact-value", { type: "button", text: value, title });
        v.addEventListener("click", ev => {
            if (!Sw.BadClick(ev))
                Sw.Page.Navigate(url, "_self");
        });
    }
    else
        v = Sw.el("span", { text: value, title });
    dl.append(Sw.el("div.sw-fact", {}, Sw.el("dt", { text: label }), Sw.el("dd", {}, v)));
}

/**
 * The server manager's metric detail page of a "current value" chart api, as the Server page opens it (ServerManager/smShared.js
 * MetricsUrl): the current value chart and its short and long history.
 * @param {string} sm The server manager folder ("../ServerManager/").
 * @param {string} api The current value chart api (ex: "GetCpuChart"; the history apis are derived by name).
 * @param {string} title The page title.
 * @returns {string} The url ("../ServerManager/server_metrics.html?q1=GetCpuChart&q2=GetCpuHistoryShortChart&q3=GetCpuHistoryChart&title=CPU%20use").
 */
function homeMetricsUrl(sm, api, title) {
    const h = api.replace("Chart", "HistoryChart");
    const s = h.replace("Chart", "ShortChart");
    return sm + "server_metrics.html?q1=" + encodeURIComponent(api) + "&q2=" + encodeURIComponent(s) + "&q3=" + encodeURIComponent(h) + "&title=" + encodeURIComponent(title);
}

/** @type {?Promise<?{Info: object, Services: ?{Run: number, Stop: number}}>} The server data (homeServerData), asked once. */
let homeServerP = null;

/**
 * The server data on a server with the server manager, for every user who may call its APIs (only when the shell's menu has the server
 * manager's pages; then Sw.Access.CanCall, so Debug, Admin, Ops and custom tokens all work): ServerManager/GetServerInfo and
 * GetServicesChart (data [running, stopped]), the same calls as the Server page. Asked once, shared by the cards.
 * @returns {Promise<?{Info: object, Services: ?{Run: number, Stop: number}}>} The data, null without access.
 */
function homeServerData() {
    if (homeServerP)
        return homeServerP;
    homeServerP = (async () => {
        if (!homeShellHas(/(^|[\/=])ServerManager\//i))
            return null;
        const root = Sw.Url.Root;
        if (await Sw.Access.CanCall(root + "ServerManager/GetServerInfo") === false)
            return null;
        const info = await Sw.Net.Get(root + "ServerManager/GetServerInfo", { NoNavigate: true });
        if (!info)
            return null;
        let services = null;
        try {
            const c = await Sw.Access.CanCall(root + "ServerManager/GetServicesChart") === false
                ? null
                : await Sw.Net.Get(root + "ServerManager/GetServicesChart", { NoNavigate: true });
            const d = c && c.data && c.data.datasets && c.data.datasets[0] && c.data.datasets[0].data;
            if (Array.isArray(d))
                services = { Run: Math.round(+d[0] || 0), Stop: Math.round(+d[1] || 0) };
        }
        catch (x) {
            console.info("Home: services not shown: " + (x && x.message));
        }
        return { Info: info, Services: services };
    })().catch(x => {
        //  Only extra information (no access, no server manager): the page keeps what it has
        console.info("Home: server status not shown: " + (x && x.message));
        return null;
    });
    return homeServerP;
}

/**
 * The managed services tile: running of total, a warning badge for stopped ones; opens the services page.
 * @param {{Run: number, Stop: number}} s The services.
 * @returns {HTMLElement} The tile.
 */
function homeServicesKpi(s) {
    const k = homeServicesTile();
    k.Value.textContent = String(s.Run);
    k.Unit.textContent = _T("of {0} running", s.Run + s.Stop, "Unit after the number of running managed services on the home page.{0} is replaced with the number of managed services");
    if (s.Stop > 0)
        k.Sub.append(Sw.Badge(_T("{0} stopped", s.Stop, "Badge on the managed services tile of the home page.{0} is replaced with the number of stopped services"), "warning"));
    else if (s.Run + s.Stop === 0)
        k.Sub.textContent = _TF("No managed services", "Sub line of the managed services tile on the home page when the server manages no services");
    else
        k.Sub.append(Sw.Badge(_TF("All running", "Badge on the managed services tile of the home page when every service runs"), "ok"));
    return k.E;
}

/**
 * The server facts strip: host, CPUs, memory, processes, drives; each opens its detail page.
 * @param {object} info ServerManager/GetServerInfo.
 * @returns {HTMLElement} The strip (dl.sw-card.sw-facts.HomeFacts).
 */
function homeServerFacts(info) {
    const sm = "../ServerManager/";
    const details = _TF("Show details.", "Tool tip line of a clickable value in the server status row on the home page");
    const dl = Sw.el("dl.sw-card.sw-facts.HomeFacts", { attrs: { "aria-label": _TF("Server", "Accessible name of the server facts on the home page") } });
    homeFact(dl, _TF("Server", "Label of the server (machine) name on the home page"), info.Machine || "", _TF("Name of the server.", "Tool tip of the server name on the home page") + "\n" + details, sm + "server.html");
    homeFact(dl, info.ProcessorCount === 1
        ? _TF("CPU", "Label below the number of logical cpu cores of the server on the home page (exactly one)")
        : _TF("CPUs", "Label below the number of logical cpu cores of the server on the home page"),
    String(info.ProcessorCount), _TF("Number of logical CPU cores.", "Tool tip of the server cpu count on the home page") + "\n" + details,
        homeMetricsUrl(sm, "GetCpuChart", _TF("CPU use", "Title of a page showing the cpu use of a server")));
    homeFact(dl, _TF("Memory", "Label of the amount of physical memory of the server on the home page"), Sw.Format.Bytes(info.Memory, 2),
        _TF("Amount of physical RAM memory.", "Tool tip of the server memory size on the home page") + "\n" + details,
        homeMetricsUrl(sm, "GetMemChart", _TF("Memory use", "Title of a page showing the memory use of a server")));
    homeFact(dl, _TF("Processes", "Label of the number of running processes of the server on the home page"), String(info.ProcessCount),
        _TF("Number of processes that are running.", "Tool tip of the server process count on the home page") + "\n" + details, "../explore/table.html?q=../ServerManager/ProcessInfoTable");
    if (info.DriveCount > 0)
        homeFact(dl, info.DriveCount === 1
            ? _TF("Drive", "Label of the number of drives of the server on the home page (exactly one)")
            : _TF("Drives", "Label of the number of drives of the server on the home page"),
        String(info.DriveCount), _TF("Number of drives of the server.", "Tool tip of the server drive count on the home page") + "\n" + details, "../explore/table.html?q=../ServerManager/DriveInfoTable");
    return dl;
}

/**
 * The managed services tile (filled by homeServicesKpi).
 * @returns {object} The tile (homeKpi).
 */
function homeServicesTile() {
    return homeKpi({
        Icon: "grid", Url: "../ServerManager/services.html",
        Label: _TF("Managed services", "Label of the tile with the number of managed services on the home page"),
        Title: _TF("Show the managed services", "Tool tip of the managed services tile on the home page"),
    });
}

/**
 * Read the rows of a server table (TableData: Cols + Rows[].Values) as objects by column name.
 * @param {{Cols: {Name:string}[], Rows: {Values: any[]}[]}} r The table data.
 * @returns {object[]} The rows.
 */
function homeTableRows(r) {
    const cols = ((r && r.Cols) || []).map(c => c.Name);
    return ((r && r.Rows) || []).map(x => {
        const o = {};
        cols.forEach((n, i) => {
            if (!(n in o))
                o[n] = x.Values[i];
        });
        return o;
    });
}

/**
 * The problems of a ProblemsTable answer (homeProblemRows), newest first.
 * @param {object} r The TableData.
 * @returns {{Tracker: boolean, Url: string, Rows: {Time:number, Error:boolean, Text:string, Title:string, Count:number}[]}} The problems.
 */
function homeProblemData(r) {
    const rows = homeTableRows(r).map(v => {
        const ex = String(v.LastException ?? "");
        const first = ex.split(/\r?\n/)[0].trim();
        const name = [v.System, v.Source].filter(x => x && x !== "-").join(" ");
        return {
            Time: Date.parse(v.LastTime) || 0,
            Error: true,
            Count: +v.Count || 0,
            Text: name + (first ? ": " + first : ""),
            Title: name + "\n" + _T("{0} failures since the service started", +v.Count || 0, "Tool tip line of a problem on the home page.{0} is replaced with the number of failures") + (ex ? "\n\n" + ex : ""),
        };
    }).filter(x => x.Time > 0).sort((a, b) => b.Time - a.Time);
    return { Tracker: true, Url: "../explore/table.html?q=../Api/debug/ProblemsTable", Rows: rows };
}

/**
 * Does the main menu of the shell this page is shown in have an entry whose url matches (no request)?
 * @param {RegExp} rx The url test.
 * @returns {boolean} False stand-alone or without such an entry.
 */
function homeShellHas(rx) {
    try {
        const app = window.top !== window ? window.top.SysWeaverApp : null;
        const m = app && app.Menu;
        return !!(m && m.Entries && m.Entries.some(e => rx.test(String(e.Url || (e.Item && e.Item.Data) || ""))));
    }
    catch {
        return false;
    }
}

/**
 * The problems of the exception trackers (not every failure is logged, the exception trackers count
 * every tracked failure): `Api/debug/ProblemsTable` (ServiceManager), one row per failing part (System, Source, Count, LastTime, LastException).
 * Servers without the problems table (older ServiceManager) fall back to the warnings and errors of the in-memory log (Api/debug/LogTable).
 * Users who may call neither get null (asked with Sw.Access.CanCall first, so they don't get a refused request on every visit).
 * @returns {Promise<{Tracker: boolean, Url: string, Rows: {Time:number, Error:boolean, Text:string, Title:string, Count:number}[]}|null>}
 * The problems, newest first.
 */
async function homeProblemRows() {
    const root = Sw.Url.Root;
    //  The shell already asked (its Problems badge): its answer, no second request
    let shared;
    try {
        const app = window.top !== window ? window.top.SysWeaverApp : null;
        if (app && app.ProblemsP)
            shared = await app.ProblemsP;
    }
    catch {
        shared = undefined;
    }
    if (shared === null)
        return null;
    if (shared && Array.isArray(shared.Rows))
        return homeProblemData(shared);
    if (await Sw.Access.CanCall(root + "Api/debug/ProblemsTable") !== false)
        try {
            const r = await Sw.Net.Send(root + "Api/debug/ProblemsTable", { MaxRowCount: 200, Order: ["-LastTime"] }, { NoNavigate: true });
            if (r && Array.isArray(r.Rows))
                return homeProblemData(r);
        }
        catch (x) {
            if (Sw.Access.IsDenied(x))
                return null;
            console.info("Home: no problems table, using the log: " + (x && x.message));
        }
    //  Older servers: the warnings and errors of the in-memory log
    if (await Sw.Access.CanCall(root + "Api/debug/LogTable") === false)
        return null;
    const r = await Sw.Net.Send(root + "Api/debug/LogTable",
        { MaxRowCount: 200, Order: ["-Id"], Filters: [{ ColName: "Level", Op: "GreaterEqual", Value: "Warning" }] }, { NoNavigate: true });
    if (!r || !Array.isArray(r.Rows))
        return null;
    const cols = (r.Cols || []).map(c => c.Name);
    const iTime = cols.indexOf("Time");
    const iLevel = cols.indexOf("Level");
    const iText = cols.indexOf("Text");
    const iPrefix = cols.lastIndexOf("Prefix");
    return {
        Tracker: false,
        Url: "../explore/table.html?q=../Api/debug/LogTable",
        Rows: r.Rows.map(x => x.Values).map(v => {
            const prefix = iPrefix >= 0 ? String(v[iPrefix] || "").replace(/[[\]. ]/g, "") : "";
            const text = (prefix ? prefix + ": " : "") + String(v[iText] ?? "");
            return { Time: Date.parse(v[iTime]) || 0, Error: (+v[iLevel] || 0) >= 4, Count: 1, Text: text, Title: text };
        }),
    };
}

/** @type {?Promise} The problems (homeProblemsData), asked once. */
let homeProblemsP = null;

/**
 * The problems (homeProblemRows), asked once and shared by the header status and the cards.
 * @returns {Promise<?{Tracker: boolean, Url: string, Rows: {Time:number, Error:boolean, Text:string, Title:string, Count:number}[]}>} The
 * problems, null without access.
 */
function homeProblemsData() {
    if (!homeProblemsP)
        homeProblemsP = homeProblemRows().catch(x => {
            console.info("Home: problems not shown: " + (x && x.message));
            return null;
        });
    return homeProblemsP;
}

/**
 * The problems of the last 24 hours.
 * @param {{Rows: {Time: number}[]}} p The problems.
 * @returns {object[]} The rows of the last 24 hours, newest first.
 */
function homeProblemsDay(p) {
    return p.Rows.filter(x => x.Time > Date.now() - 86400000);
}

/**
 * The problems tile: the number of parts that failed in the last 24 h (the log: warnings and errors), opens the Problems page.
 * @param {object} p The problems (homeProblemsData).
 * @returns {HTMLElement} The tile.
 */
function homeProblemsKpi(p) {
    const rows = p.Rows;
    const day = homeProblemsDay(p);
    const k = homeProblemsTile();
    k.Url = p.Url;
    k.E.title = p.Tracker
        ? _TF("Show the problems: how often each part of the system failed, when and why", "Tool tip of the problems tile on the home page (opens the problems table)")
        : _TF("Show the log", "Tool tip of the problems tile on the home page");
    k.Value.textContent = String(day.length) + (rows.length >= 200 && day.length >= 200 ? "+" : "");
    if (p.Tracker && day.length)
        k.Unit.textContent = day.length === 1
            ? _TF("part failing", "Unit after the number of failing parts of the system (exactly one) on the home page")
            : _TF("parts failing", "Unit after the number of failing parts of the system on the home page");
    k.Sub.textContent = day.length
        ? _T("Latest {0}", homeAgo(day[0].Time), "Sub line of the problems tile on the home page.{0} is replaced with how long ago the latest problem was logged (ex: 12 minutes ago)")
        : (p.Tracker
            ? _TF("No failures", "Sub line of the problems tile on the home page when no part of the system failed in the last 24 hours")
            : _TF("No warnings or errors", "Sub line of the problems tile on the home page when nothing was logged"));
    return k.E;
}

/**
 * The "Problems" card: the latest problems that fit its size (badge, part + last exception, time), a count badge for the last 24 h and
 * "Open Problems".
 * @param {object} p The problems (homeProblemsData).
 * @param {HomeCardContext} ctx The card (the rows that fit its size are shown).
 * @returns {HTMLElement} The card.
 */
function homeProblemsCard(p, ctx) {
    const rows = p.Rows;
    const url = p.Url;
    const day = homeProblemsDay(p);
    const open = Sw.el("button.sw-linkbtn.sw-push", {
        type: "button",
        text: p.Tracker
            ? _TF("Open Problems", "Link in the problems card of the home page that opens the problems table")
            : _TF("Open the log", "Link in the problems card of the home page that opens the log table"),
    });
    open.addEventListener("click", ev => {
        if (!Sw.BadClick(ev))
            Sw.Page.Navigate(url, "_self");
    });
    const head = Sw.el("div.sw-card-head", {}, Sw.el("h2", { text: _TF("Problems", "Title of the card with the latest logged warnings and errors on the home page") }));
    if (day.length) {
        //  a count badge: no status glyph (sw-count), the card title says what is counted
        const cb = Sw.Badge(String(day.length), "error");
        cb.classList.add("sw-count");
        head.append(cb);
    }
    head.append(open);
    const card = Sw.el("section.sw-card.HomeCard.HomeProblems", {}, head);
    if (!rows.length)
        card.append(Sw.StateView({
            Small: true, Icon: "check",
            Title: _TF("No problems", "Title of the empty problems card on the home page"),
            Text: p.Tracker
                ? _TF("No part of the system has failed since the service started.", "Text of the empty problems card on the home page (exception trackers)")
                : _TF("No warnings or errors were logged.", "Text of the empty problems card on the home page"),
        }).E);
    else {
        const ul = Sw.el("ul.sw-rows");
        for (const x of rows.slice(0, 12)) {
            const recent = x.Time > Date.now() - 86400000;
            const badge = p.Tracker
                ? (recent
                    ? Sw.Badge(_TF("Failing", "Badge of a part of the system that failed in the last 24 hours, on the home page"), "error")
                    : Sw.Badge(_TF("Failed", "Badge of a part of the system that failed more than 24 hours ago, on the home page"), "warning"))
                : Sw.Badge(x.Error ? _TF("Error", "Level badge of a logged error on the home page") : _TF("Warning", "Level badge of a logged warning on the home page"), x.Error ? "error" : "warning");
            ul.append(Sw.el("li", { title: x.Title },
                badge,
                Sw.el("span.sw-rows-text.sw-selectable", { text: x.Text }),
                Sw.el("span.sw-rows-meta", { text: homeAgo(x.Time) })));
        }
        card.append(ul);
        ctx.FitList(ul);
    }
    return card;
}

/**
 * The problems tile (filled by homeProblemsKpi). Its page is set by homeProblemsKpi (Url: the problems table, or the log on older servers).
 * @returns {object} The tile (homeKpi) with a writable Url.
 */
function homeProblemsTile() {
    const ref = { Url: "../explore/table.html?q=../Api/debug/ProblemsTable" };
    const k = homeKpi({
        Icon: "warning", Url: () => ref.Url,
        Label: _TF("Problems, last 24 h", "Label of the tile with the number of logged warnings and errors of the last 24 hours on the home page"),
        Title: _TF("Show the problems: how often each part of the system failed, when and why", "Tool tip of the problems tile on the home page (opens the problems table)"),
    });
    Object.defineProperty(k, "Url", { get: () => ref.Url, set: v => ref.Url = v });
    return k;
}

/**
 * Normalize a page url like the shell's recent pages keys (shell/menu.js NormalizeUrl: no hash, no usetheme, re-serialized query).
 * @param {string} url The url.
 * @returns {string} The key.
 */
function homeUrlKey(url) {
    try {
        const u = new URL(url, Sw.Url.Root);
        u.hash = "";
        [...u.searchParams.keys()].filter(k => k.toLowerCase() === "usetheme").forEach(k => u.searchParams.delete(k));
        u.search = u.searchParams.toString();
        return u.href;
    }
    catch {
        return "";
    }
}

/**
 * Make a link row (li > button.sw-rows-link: menu icon, name, meta text); a click (Enter / Space) opens the page like its menu item.
 * @param {object} l The link (Sw.Shell.App.GetQuickLinks).
 * @param {string} meta The meta text (right).
 * @returns {HTMLElement} The row.
 */
function homeLinkRow(l, meta) {
    const b = Sw.el("button.sw-rows-link", { type: "button", title: l.Title ? l.Name + "\n\n" + l.Title : l.Name },
        l.Icon ? (Sw.LineIcon ? Sw.LineIcon(l.Icon, "QuickIcon") : Sw.IconClass(l.Icon, { Class: "QuickIcon" })) : Sw.el("span.QuickIcon.QuickNoIcon", { attrs: { "aria-hidden": "true" } }),
        Sw.el("span.sw-rows-text", { text: l.Name }),
        meta ? Sw.el("span.sw-rows-meta", { text: meta }) : null);
    b.addEventListener("click", ev => {
        if (!Sw.BadClick(ev))
            l.Open(ev);
    });
    return Sw.el("li", {}, b);
}

/**
 * The quick links of the shell (Sw.Shell.App.GetQuickLinks) and the visit times of its recent pages (localStorage "SysWeaver.RecentPages",
 * by normalized url).
 * @param {object} shell The shell (Sw.Shell.App of the top window).
 * @returns {?{Q: object, Times: Map<string, {T: number, C: number}>}} The links, null when the shell failed.
 */
function homeQuick(shell) {
    let q;
    try {
        q = shell.GetQuickLinks({ MaxRecent: 12, MaxLast: 12, MaxTop: 24, MinCount: 2 });
    }
    catch (x) {
        console.warn("Home: quick links failed: " + (x && x.message));
        return null;
    }
    const times = new Map();
    try {
        const list = Sw.Storage.GetJson("SysWeaver.RecentPages", []);
        if (Array.isArray(list))
            for (const x of list)
                if (x && typeof x.U === "string")
                    times.set(x.U, { T: x.T || 0, C: x.C | 0 });
    }
    catch {
    }
    return { Q: q, Times: times };
}

/**
 * The "Shortcuts" card: the top level main menu pages as tiles (tonal icon square, name, one line description; the full text in the tool
 * tip), as many as fit its size. A click (Enter / Space) opens the page like its menu item.
 * @param {object} shell The shell.
 * @param {HomeCardContext} ctx The card.
 * @returns {?HTMLElement} The card, null when the menu has no pages.
 */
function homeShortcuts(shell, ctx) {
    const d = homeQuick(shell);
    const top = d && d.Q.Top;
    if (!top || !top.length)
        return null;
    const ul = Sw.el("ul.sw-tiles.QuickList", { attrs: { "aria-labelledby": "home-ql-Top" } });
    for (const l of top) {
        const b = Sw.el("button.sw-tile.QuickLink", { type: "button", title: l.Title ? l.Name + "\n\n" + l.Title : l.Name },
            Sw.el("span.sw-tile-ico", { attrs: { "aria-hidden": "true" } }, l.Icon ? (Sw.LineIcon ? Sw.LineIcon(l.Icon, "QuickIcon") : Sw.IconClass(l.Icon, { Class: "QuickIcon" })) : Sw.Icon("file")),
            Sw.el("span.sw-tile-text", {}, Sw.el("b", { text: l.Name }), l.Title ? Sw.el("span", { text: l.Title }) : null));
        b.addEventListener("click", ev => {
            if (!Sw.BadClick(ev))
                l.Open(ev);
        });
        ul.append(Sw.el("li", {}, b));
    }
    const card = Sw.el("section.sw-card.HomeCard.QuickLinks", { attrs: { "aria-labelledby": "home-ql-Top" } },
        Sw.el("div.sw-card-head", {}, Sw.el("h2", { id: "home-ql-Top", text: _TF("Shortcuts", "Heading of a list of quick links on the home page: the main pages of the application menu") }),
            Sw.el("span.sw-card-sub", { text: _TF("The main pages of the menu", "Sub title of the shortcuts on the home page") })),
        Sw.el("div.sw-card-body", {}, ul));
    ctx.FitList(ul);
    return card;
}

/**
 * The "Recent pages" card: the last visited pages with how long ago (a "Clear" button forgets the history), an empty state before the
 * first visit.
 * @param {object} shell The shell.
 * @param {HomeCardContext} ctx The card ("Clear" rebuilds this card and "Most used").
 * @returns {?HTMLElement} The card.
 */
function homeRecentCard(shell, ctx) {
    const d = homeQuick(shell);
    if (!d)
        return null;
    const head = Sw.el("div.sw-card-head", {}, Sw.el("h2", { id: "home-ql-Last", text: _TF("Recent pages", "Heading of a list of quick links on the home page: the pages the user opened last") }));
    const card = Sw.el("section.sw-card.HomeCard.QuickGroup.Last", { attrs: { "aria-labelledby": "home-ql-Last" } }, head);
    const last = d.Q.Last || [];
    if (last.length) {
        const clear = Sw.el("button.sw-linkbtn.sw-push", { type: "button", text: _TF("Clear", "Button in the recent pages card of the home page that forgets the visited pages"),
            title: _TF("Forget the pages this browser visited", "Tool tip of the clear button in the recent pages card of the home page") });
        clear.addEventListener("click", ev => {
            if (Sw.BadClick(ev))
                return;
            Sw.Storage.Remove("SysWeaver.RecentPages");
            ctx.Dash.Rebuild("Home.Recent");
            ctx.Dash.Rebuild("Home.MostUsed");
        });
        head.append(clear);
        const ul = Sw.el("ul.sw-rows.QuickList");
        for (const l of last) {
            const t = d.Times.get(homeUrlKey(l.Url));
            ul.append(homeLinkRow(l, t ? homeAgo(t.T) : ""));
        }
        card.append(ul);
        ctx.FitList(ul);
    }
    else
        card.append(homeNoRecent());
    return card;
}

/**
 * The "Most used" card: the pages this browser opened most often (at least twice) with the visit count, as many as fit its size.
 * @param {object} shell The shell.
 * @param {HomeCardContext} ctx The card.
 * @returns {?HTMLElement} The card, null before a page was opened twice.
 */
function homeMostUsedCard(shell, ctx) {
    const d = homeQuick(shell);
    const recent = d ? d.Q.Recent || [] : [];
    if (!recent.length)
        return null;
    const ul = Sw.el("ul.sw-rows.QuickList");
    for (const l of recent) {
        const t = d.Times.get(homeUrlKey(l.Url));
        ul.append(homeLinkRow(l, t ? _T("{0} visits", t.C, "Meta text of a most used page on the home page.{0} is replaced with the number of visits") : ""));
    }
    const card = Sw.el("section.sw-card.HomeCard.HomeMost.QuickGroup.Recent", { attrs: { "aria-labelledby": "home-ql-Recent" } },
        Sw.el("div.sw-card-head", {}, Sw.el("h2", { id: "home-ql-Recent", text: _TF("Most used", "Heading of a list of quick links on the home page: the pages the user opened most often") })),
        ul);
    ctx.FitList(ul);
    return card;
}

/**
 * The built-in cards of the home page (homecards.js HomeCardDef: the default order 100 - 900, the sizes in cells, the default first). A card
 * the user may not have is not available (left out, also in the Manage dialog).
 * @param {HTMLElement} main The page (main.Home).
 * @param {?object} shell The shell (homeShell), null stand alone.
 * @returns {HomeCardDef[]} The cards.
 */
function homeBuiltInCards(main, shell) {
    const server = async () => !!(await homeServerData());
    const problems = async () => !!(await homeProblemsData());
    return [
        {
            Id: "Home.Services", Order: 100, Size: { W: 1, H: 2, MinW: 1, MaxW: 2, MinH: 2, MaxH: 2 }, Icon: "grid",
            Title: _TF("Managed services", "Label of the tile with the number of managed services on the home page"),
            Desc: _TF("The services of the server manager that run", "Description of the managed services card in the dialog that manages the cards of the home page"),
            Available: async () => !!((await homeServerData()) || {}).Services,
            Create: async () => {
                const d = await homeServerData();
                return d && d.Services ? homeServicesKpi(d.Services) : null;
            },
        },
        {
            Id: "Home.Uptime", Order: 200, Size: { W: 1, H: 2, MinW: 1, MaxW: 2, MinH: 2, MaxH: 2 }, Icon: "clock",
            Title: _TF("Service uptime", "Label of the tile with the time the service has been running, on the home page"),
            Desc: _TF("How long the service has been running", "Description of the uptime card in the dialog that manages the cards of the home page"),
            Available: async () => !!homeAppStart(main) && await homeMaySeeFacts(),
            Create: ctx => homeUptime(homeAppStart(main), ctx),
        },
        {
            Id: "Home.Version", Order: 300, Size: { W: 1, H: 2, MinW: 1, MaxW: 2, MinH: 2, MaxH: 2 }, Icon: "layers",
            Title: _TF("Version", "Label of the application version tile on the home page"),
            Desc: _TF("The application version and when it was built", "Description of the version card in the dialog that manages the cards of the home page"),
            Available: async () => !!homeVersionText(main) && await homeMaySeeFacts(),
            Create: () => homeVersion(main),
        },
        {
            Id: "Home.ProblemCount", Order: 400, Size: { W: 1, H: 2, MinW: 1, MaxW: 2, MinH: 2, MaxH: 2 }, Icon: "warning",
            Title: _TF("Problems, last 24 h", "Label of the tile with the number of logged warnings and errors of the last 24 hours on the home page"),
            Desc: _TF("How many parts of the system failed in the last 24 hours", "Description of the problems tile in the dialog that manages the cards of the home page"),
            Available: problems,
            Create: async () => {
                const p = await homeProblemsData();
                return p ? homeProblemsKpi(p) : null;
            },
        },
        {
            Id: "Home.Server", Order: 500, Size: { W: 4, H: 2, MinW: 1, MaxW: 8, MinH: 2, MaxH: 8 }, Icon: "server",
            Title: _TF("Server", "Label of the server (machine) name on the home page"),
            Desc: _TF("The server name, CPUs, memory, processes and drives", "Description of the server facts card in the dialog that manages the cards of the home page"),
            Available: server,
            Skeleton: () => homeFactsSkeleton(5),
            Create: async () => {
                const d = await homeServerData();
                return d ? homeServerFacts(d.Info) : null;
            },
        },
        {
            Id: "Home.Shortcuts", Order: 600, Size: { W: 4, H: 4, MinW: 2, MaxW: 16, MinH: 4, MaxH: 16 }, Icon: "grid",
            Title: _TF("Shortcuts", "Heading of a list of quick links on the home page: the main pages of the application menu"),
            Desc: _TF("The main pages of the menu", "Sub title of the shortcuts on the home page"),
            Available: () => !!shell,
            Create: ctx => homeShortcuts(shell, ctx),
        },
        {
            Id: "Home.Recent", Order: 700, Size: { W: 2, H: 4, MinW: 2, MaxW: 4, MinH: 4, MaxH: 16 }, Icon: "history",
            Title: _TF("Recent pages", "Heading of a list of quick links on the home page: the pages the user opened last"),
            Desc: _TF("The pages you opened last", "Description of the recent pages card in the dialog that manages the cards of the home page"),
            Available: () => !!shell,
            Create: ctx => homeRecentCard(shell, ctx),
        },
        {
            Id: "Home.MostUsed", Order: 800, Size: { W: 2, H: 4, MinW: 2, MaxW: 4, MinH: 4, MaxH: 16 }, Icon: "star",
            Title: _TF("Most used", "Heading of a list of quick links on the home page: the pages the user opened most often"),
            Desc: _TF("The pages you opened most often", "Description of the most used pages card in the dialog that manages the cards of the home page"),
            Available: () => !!shell,
            Create: ctx => homeMostUsedCard(shell, ctx),
        },
        {
            Id: "Home.Problems", Order: 900, Size: { W: 4, H: 4, MinW: 2, MaxW: 16, MinH: 4, MaxH: 16 }, Icon: "warning",
            Title: _TF("Problems", "Title of the card with the latest logged warnings and errors on the home page"),
            Desc: _TF("The latest failures and why", "Description of the problems card in the dialog that manages the cards of the home page"),
            Available: problems,
            Skeleton: homeProblemsSkeleton,
            Create: async ctx => {
                const p = await homeProblemsData();
                return p ? homeProblemsCard(p, ctx) : null;
            },
        },
    ];
}

/**
 * Load the cards of the home card plugins of the running services (`Api/HomeCardPlugins`: only those the user may get, then each script
 * `Api/HomeCard.js?"<Name>"`). A plugin is one card, id "P.<Name>": its json gives the Title, Desc, Icon, Size, Show and Order (in the
 * list), its script defines `swHomeCard_<Name>(ctx)`, called once with a context of the card, that returns the rest of the card definition
 * ({ Create, Available, Skeleton }, or only the Create function). A plugin that fails is left out (a console warning).
 * @param {HomeDashboard} dash The dashboard.
 * @returns {Promise<void>}
 */
async function homeLoadPlugins(dash) {
    let list;
    try {
        list = await Sw.Net.Get(Sw.Url.Root + "Api/HomeCardPlugins", { NoNavigate: true, Detached: true });
    }
    catch (e) {
        console.info("Home: no home card plugins: " + Sw.ErrorMessage(e));
        return;
    }
    if (!Array.isArray(list))
        return;
    const defs = await Promise.all(list.map(async p => {
        if (!p || !/^\w{1,64}$/.test(String(p.Name)) || typeof p.Script !== "string")
            return null;
        const fnName = "swHomeCard_" + p.Name;
        const r = await Sw.Net.IncludeJs(null, Sw.Url.Root + "Api/" + p.Script, true);
        const fn = r && r.loaded ? window[fnName] : null;
        if (typeof fn !== "function") {
            console.warn("Home: the home card plugin \"" + p.Name + "\" defines no function " + fnName);
            return null;
        }
        //  the json of the plugin (the server translates the title and the description)
        const meta = {
            Id: "P." + p.Name, Title: String(p.Title || p.Name), Desc: p.Desc || "", Icon: p.Icon || "grid",
            Size: homeSizeRange(p.Size), Show: p.Show !== false, Order: Number.isFinite(p.Order) ? p.Order : 1000,
        };
        let res;
        try {
            res = await fn(new HomeCardContext(dash, Object.assign({ Create: () => null }, meta), p));
        }
        catch (e) {
            console.warn("Home: the home card plugin \"" + p.Name + "\" failed: " + Sw.ErrorMessage(e));
            return null;
        }
        if (typeof res === "function")
            res = { Create: res };
        if (!res || typeof res !== "object" || typeof res.Create !== "function") {
            console.warn("Home: the home card plugin \"" + p.Name + "\" returned no card (an object with Create)");
            return null;
        }
        return Object.assign({}, res, meta);
    }));
    list.forEach((p, i) => {
        if (defs[i])
            dash.Add([defs[i]], p);
    });
}

/**
 * The "Manage" button of the page header: the dialog that chooses, hides and orders the cards.
 * @param {HTMLElement} main The page (main.Home).
 * @param {HomeDashboard} dash The dashboard.
 */
function homeManageButton(main, dash) {
    const head = main.querySelector(".HomeHead");
    if (!head)
        return;
    let actions = head.querySelector(".sw-ph-actions");
    if (!actions) {
        actions = Sw.el("div.sw-ph-actions");
        head.append(actions);
    }
    const b = new Sw.Button({
        Text: _TF("Manage", "Button in the header of the home page that opens the dialog to choose, hide and order the cards"),
        Title: _TF("Choose, hide and order the cards of the home page", "Tool tip of the manage button of the home page"),
        Icon: "sliders",
        OnClick: () => dash.Manage(),
    });
    actions.append(b.E);
}

/**
 * The empty state of the recent pages card.
 * @returns {HTMLElement} The state view.
 */
function homeNoRecent() {
    return Sw.StateView({
        Small: true, Icon: "history",
        Title: _TF("No pages visited yet", "Title of the empty recent pages card on the home page"),
        Text: _TF("Pages you open from the menu appear here.", "Text of the empty recent pages card on the home page"),
    }).E;
}

/** localStorage: "1" when the last visit showed the passkey card (it is drawn from the first paint, LAY-1), "0" when it didn't. */
const homePassKeyShownKey = "SysWeaver.Home.PassKey";

/** localStorage: when the user chose "Not now" on the passkey card (ms since 1970); the card stays away for homePassKeyLaterDays. */
const homePassKeyLaterKey = "SysWeaver.Home.PassKeyLater";

/** The number of days "Not now" hides the passkey card. */
const homePassKeyLaterDays = 30;

/**
 * Load the passkey client (auth/Auth.js, auth/Passkey.js and its css) when the passkey service runs and the browser can use passkeys.
 * @returns {Promise<object|null>} Sw.PassKey, or null.
 */
async function homeLoadPassKey() {
    if (!window.PublicKeyCredential)
        return null;
    let have = false;
    try {
        have = await Sw.Net.Send(Sw.Url.Root + "Api/HaveService", "SysWeaver.MicroService.PassKeyService", { NoNavigate: true });
    }
    catch {
        //  (no answer: no passkey card)
    }
    if (!have)
        return null;
    const base = Sw.Url.Root + "auth/";
    const auth = await Sw.Net.IncludeJs(null, base + "Auth.js", true);
    if (!auth || !auth.loaded)
        return null;
    const [, js] = await Promise.all([
        Sw.Net.IncludeCss(null, base + "Passkey.css", true),
        Sw.Net.IncludeJs(null, base + "Passkey.js", true),
    ]);
    const P = js && js.loaded ? Sw.PassKey : null;
    if (!P || (P.IsSupported && !P.IsSupported()) || (P.IsAvailable && !(await P.IsAvailable())))
        return null;
    return P;
}

/**
 * The passkey card at the top of the home page ("Sign in easier and more secure", in the accent color): shown when the passkey service runs,
 * the browser can use passkeys, the user may have passkeys and has none on this device (Api/auth/passkey/SuggestPassKey; the browser's own
 * note of a passkey it holds for the user counts too), and the user didn't choose "Not now" in the last 30 days. "Add passkey" runs the
 * browser prompt from the card (the challenge is fetched before the click, as Safari requires); "Not now" hides it.
 * The card is drawn from the first paint when the last visit showed it (LAY-1), and removed when it no longer applies.
 * @param {HTMLElement} main The page.
 * @returns {Promise<void>}
 */
async function homePassKey(main) {
    const later = +(Sw.Storage.Local.Get(homePassKeyLaterKey) || 0);
    if (later && (Date.now() - later) < homePassKeyLaterDays * 86400000)
        return;
    const remember = shown => {
        try {
            Sw.Storage.Local.Set(homePassKeyShownKey, shown ? "1" : "0");
        }
        catch {
            //  (no storage: the card appears when the check is done)
        }
    };
    const status = Sw.el("p.HomePassKeyStatus", { attrs: { role: "status", "aria-live": "polite" } });
    status.hidden = true;
    /** @type {object} The prefetched challenge (set when the check is done). */
    let challenge = null;
    let P = null;
    const add = new Sw.Button({
        Text: _TF("Add passkey", "Text of the button of the passkey card on the home page that adds a passkey on this device"),
        Title: _TF("Add a passkey on this device: sign in with your fingerprint, face or device PIN", "Tool tip of the button of the passkey card on the home page"),
        Icon: "IconAddPasskey", Kind: "primary",
        Disabled: _TF("Checking if passkeys can be used..", "Reason of the disabled button of the passkey card on the home page while it is checked"),
        OnClick: async () => {
            status.hidden = true;
            let r;
            try {
                //  Adding a passkey can take over the account: the user confirms who it is first (password or passkey) unless it just signed in
                r = await Sw.Auth.WithConfirm(() => challenge.Run(), {
                    Action: _TF("Add passkey", "Text of the button of the passkey card on the home page that adds a passkey on this device"),
                });
            }
            catch (e) {
                r = { Error: P.Errors.VerificationFailed, Message: Sw.ErrorMessage(e) };
            }
            //  (cancelled the confirmation: nothing happened)
            if (r === undefined)
                return;
            if (r && r.Error == 0) {
                remember(false);
                card.SetTools([]);
                card.SetBody(Sw.el("p.HomePassKeyText", { text: _TF("Your passkey was added: next time sign in with it, no password needed.", "Text of the passkey card on the home page after a passkey was added") }));
                setTimeout(() => card.E.remove(), 6000);
                return;
            }
            //  a challenge is used once
            challenge = P.Attach();
            /* SwWeb:allow ux-fbk-5 (a best effort pre-fetch: the click fetches again and shows its failure) */
            challenge.Fetch().catch(() => { });
            if (r && (r.Error == P.Errors.AlreadyOnDevice || r.Error == P.Errors.AlreadyRegistered)) {
                //  the browser already holds a passkey of the user
                remember(false);
                card.E.remove();
                Sw.Info(P.ErrorText(r));
                return;
            }
            if (r && r.Error == P.Errors.Cancelled)
                return;
            status.textContent = P.ErrorText(r) || _TF("Failed to add the passkey.", "Error message shown when a passkey couldn't be added");
            status.hidden = false;
        },
    });
    const notNow = new Sw.Button({
        Text: _TF("Not now", "Text of the button of the passkey card on the home page that hides it for a while"),
        Title: _T("Hide this for {0} days", homePassKeyLaterDays, "Tool tip of the Not now button of the passkey card on the home page, {0} is a number of days"),
        Kind: "ghost",
        OnClick: () => {
            try {
                Sw.Storage.Local.Set(homePassKeyLaterKey, String(Date.now()));
            }
            catch {
                //  (no storage: it is hidden on this visit only)
            }
            remember(false);
            card.E.remove();
        },
    });
    const card = Sw.Card({
        Title: _TF("Sign in easier and more secure", "Title of the card on the home page that suggests adding a passkey"),
        Class: "HomePassKey", Span: 12, Tools: [notNow, add],
        Body: [
            Sw.el("p.HomePassKeyText.sw-selectable", {
                text: _TF("Add a passkey on this device and sign in with your fingerprint, face or device PIN: no password to type or remember, and it can't be phished.", "Text of the card on the home page that suggests adding a passkey"),
            }),
            status,
        ],
    });
    //  Drawn at once when the last visit showed it, else when the check says so
    const head = main.querySelector(".HomeHead");
    const place = () => {
        if (!card.E.isConnected)
            head ? head.after(card.E) : main.prepend(card.E);
    };
    if (Sw.Storage.Local.Get(homePassKeyShownKey) === "1")
        place();
    P = await homeLoadPassKey();
    let suggest = false;
    if (P) {
        try {
            suggest = await Sw.Net.Send(Sw.Url.Root + "Api/auth/passkey/SuggestPassKey", null, { NoNavigate: true });
            if (suggest) {
                //  The browser's own note: it holds a passkey of the user, or made / used one of the user's passkeys here
                const user = await P.GetLoggedInUser();
                if (user && P.IsUserOnDevice(user.Guid))
                    suggest = false;
                else if (((await P.GetPassKeys()) || []).some(k => P.IsOnDevice(k.Id)))
                    suggest = false;
            }
        }
        catch {
            suggest = false;
        }
    }
    if (suggest) {
        challenge = P.Attach();
        const first = await challenge.Fetch().catch(() => null);
        //  (ConfirmRequired: the sign in is older than a few minutes, the click asks the user to confirm who it is first)
        if (!first || (first.error && first.error != P.Errors.ConfirmRequired))
            suggest = false;
    }
    remember(suggest);
    if (!suggest) {
        card.E.remove();
        return;
    }
    place();
    add.SetDisabled(false);
}

/**
 * Page entry point (body data-sw-main): shows the loader, titles the user image, sets the greeting, adds the status badge, starts the card
 * dashboard (the built-in cards; the user's layout from the server and the plugin cards in the background) and the "Manage" button, the
 * getting started hint (inside the shell), asks the server whether the custom user image service exists (`Api/HaveService`) and if so loads
 * common/fileUploader.js and makes the user image an upload target (click, Enter / Space or drop an image; repo "UserImage", images only in the picker).
 * @returns {Promise<void>}
 */
async function homeMain() {
    const done = Sw.Page.Loading();
    //  The user image is the user's own picture (not a brand mark): say so
    const userImg = document.querySelector("img.UserImage");
    if (userImg) {
        userImg.title = _TF("Your user picture", "Tool tip of the picture of the signed in user on the home page");
    }
    const main = document.querySelector("main.Home");
    if (main) {
        homeGreeting(main);
        //  (the passkey card loads in the background, its place is kept from the last visit)
        homePassKey(main).catch(e => console.warn("Passkey card: " + Sw.ErrorMessage(e)));
        const status = homeStatus(main);
        //  the problems of the header status (the same request as the problems cards)
        homeProblemsData().then(p => {
            if (p)
                status.SetProblems(homeProblemsDay(p).length);
        }).catch(e => console.warn("Home: the problems status failed: " + Sw.ErrorMessage(e)));
        const shell = homeShell();
        const grid = main.querySelector(".HomeDash");
        grid.setAttribute("aria-label", _TF("Cards", "Accessible name of the cards of the home page"));
        const dash = new HomeDashboard({ Main: main, Grid: grid, Shell: shell, Nick: main.dataset.nick });
        dash.Add(homeBuiltInCards(main, shell));
        homeManageButton(main, dash);
        //  The final layout from the first paint (UX guide LAY-1, LAY-2): the cards that had content on the last visit get their place now
        //  and are filled in place, so nothing moves when slow data arrives
        dash.Sync();
        const hint = main.querySelector(".HomeHint");
        if (hint && Sw.Page.IsEmbedded)
            hint.textContent = homeHint(!!shell);
        //  The user's layout (server), the plugin cards and the custom cards load in the background
        dash.LoadServer();
        Promise.all([
            homeLoadPlugins(dash).catch(e => console.warn("Home: plugin cards: " + Sw.ErrorMessage(e))),
            dash.LoadCustom().catch(e => console.warn("Home: custom cards: " + Sw.ErrorMessage(e))),
        ]).finally(() => dash.SetPluginsDone());
        //  The application name of the shell when the template had none
        const h = main.querySelector("h1.AppName");
        if (h && !h.textContent.trim())
            h.textContent = await Sw.Page.AppName() || "";
    }
    try {
        if (await Sw.Net.Send(Sw.Url.Root + "Api/HaveService", "SysWeaver.MicroService.CustomUserImageService")) {
            await Sw.Net.IncludeJs(null, "fileUploader.js");
            const img = document.querySelector("img.UserImage");
            const title = _TF("Select a new user image or drag an image here", "A tool tip description of a html element that will let the user modify their user image");
            img.classList.add("CanUpload");
            img.setAttribute("aria-label", title);
            Sw.Upload.Target(img, {
                Repo: "UserImage",
                Accept: "image/*",
                Title: title,
                OnStart: (el, files) => Sw.Info(_T("Uploading user image \"{0}\"", files[0].name, "Text displayed when a user image file is about to be uploaded to a server.{0} is replaced with the name of the user image file")),
                OnResults: (el, res, files) => homeUploaded(img, res, files),
            });
            await Sw.Upload.Ensure();
        }
    }
    catch (e) {
        Sw.Fail(e.message || String(e));
    }
    finally {
        done();
    }
}
