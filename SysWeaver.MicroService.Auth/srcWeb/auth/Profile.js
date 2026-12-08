/**
 * @file auth/Profile.js - the profile page of the signed in user (auth/Profile.html, user menu "Profile"), for every authorizer and any
 * combination of them: what the server knows of the account, every account action the user menu offers, the sessions and the devices.
 *
 * Parts (Design v2 dash page):
 *  - The account card: the user picture (a button that opens Sw.UserPicture when the server has a user image handler, ex:
 *    CustomUserImageService), the nick name (with "Change nick name" when the authorizer allows it, ex: UserManager), the kind of account
 *    and the facts (user name, e-mail, phone, roles, member since, how this session signed in). Api/auth/GetProfile, ChangeNickName.
 *  - The account actions: the items of the server's user menu (Api/application/GetMenu("User"), already filtered for this session by the
 *    server: an action that doesn't apply is not there), grouped as "Sign in" (password, passkeys), "Contact details" (e-mail, phone) and
 *    "More" (everything else, ex: delete account, the management pages, actions of other services). Sign in / sign up / sign out and this
 *    page are left out. A row opens its page in the app shell (or in this window outside the shell).
 *  - Sessions: where the user is signed in now (Api/auth/GetMySessions), "Sign out" per session (EndMySession) and "Sign out other
 *    sessions" (EndMyOtherSessions).
 *  - Recent devices: the browsers the user signed in from (Api/auth/GetMyDevices), "Forget" (ForgetMyDevice: also signs it out).
 *  - Storage (when ProfileInfo.HasUserStorage: a user storage service runs): the used space of the quota (meter and text), the file and
 *    link counts, the limits, and "Show data" (the file browser userStorage/index.html). Api/UserStorage/GetMyStorageStats.
 *  - Sessions, devices and storage refresh every 45 s while the page is visible (paused while hidden, at once when shown again after
 *    longer); a list is only rebuilt when its data changed, the focus stays (Sw.Focus.Keep), a failed refresh keeps what is shown.
 *
 * Globals: `profileMain`. Dependencies: Sw core / ui, Auth.js (Sw.Auth.Logout), UserPicture.js (Sw.UserPicture).
 */
"use strict";

(function () {
    const el = (spec, o, ...kids) => Sw.el(spec, o, ...kids);
    const api = name => Sw.Url.Root + "Api/auth/" + name;
    const call = (name, arg) => Sw.Net.Send(api(name), arg ?? null);
    //  (quiet = a periodic refresh: Detached, never part of the work of a button that is clicked at the same time)
    const get = (name, quiet) => Sw.Net.Get(api(name), { Reload: true, NoNavigate: true, Detached: !!quiet });

    /** Menu items that are not account actions of a signed in user (or are this page). */
    const Skip = /(^|\/)(Profile|Logout|Login|UsePassKey|SignUp|LostPassword|Storage)$/i;

    /** The sessions, devices and storage cards are refreshed this often while the page is visible (ms). */
    const RefreshMs = 45000;

    /**
     * Replace the rows of a list without a visible change when nothing changed: the rows are only rebuilt when the signature of the
     * data differs, and the keyboard focus (and the scroll position of the page) stays where it was (Sw.Focus.Keep).
     * @param {HTMLElement} ul The list.
     * @param {object} state { Sig } of the list (kept between loads).
     * @param {*} sigData The data the rows are built from (compared as json).
     * @param {function():Node[]} build Builds the rows.
     */
    function setRows(ul, state, sigData, build) {
        const sig = JSON.stringify(sigData);
        if (sig === state.Sig)
            return;
        state.Sig = sig;
        const keep = Sw.Focus && Sw.Focus.Keep ? Sw.Focus.Keep(ul) : null;
        ul.replaceChildren(...build());
        if (keep)
            keep.Restore();
    }

    /**
     * The shell of the top window (Sw.Shell.App), or null outside the shell.
     * @returns {object|null}
     */
    function shell() {
        try {
            const app = window.top !== window.self ? window.top.SysWeaverApp : null;
            return (app && typeof app.Navigate === "function") ? app : null;
        }
        catch {
            return null;
        }
    }

    /**
     * Open a page of the site: in the shell's content frame when embedded, else in this window.
     * @param {string} url The url, relative to the site root (as the menu items have them).
     */
    function open(url) {
        const abs = new URL(url, Sw.Url.Root).href;
        const s = shell();
        if (s)
            s.Navigate(abs);
        else
            Sw.Page.Navigate(abs, "_self");
    }

    /**
     * A live relative time ("5 minutes ago") in a span.
     * @param {string|Date} value The time.
     * @returns {HTMLSpanElement}
     */
    function liveAgo(value) {
        const t = new Date(value);
        const s = el("span.prof-ago", { title: Sw.Format.DateTime(t) });
        s.dataset.time = String(t.getTime());
        s.textContent = agoText(t.getTime());
        return s;
    }

    /**
     * How long ago a time was, in words of the page language ("just now", "5 minutes ago", "yesterday").
     * @param {number} ms The time (ms since 1970).
     * @returns {string}
     */
    function agoText(ms) {
        const sec = Math.max(0, (Date.now() - ms) / 1000);
        if (sec < 60)
            return _TF("just now", "How long ago something happened, less than a minute ago, on the profile page");
        let rtf;
        try {
            rtf = new Intl.RelativeTimeFormat(document.documentElement.lang || undefined, { numeric: "auto" });
        }
        catch {
            rtf = new Intl.RelativeTimeFormat(undefined, { numeric: "auto" });
        }
        const units = [["minute", 60], ["hour", 3600], ["day", 86400], ["month", 30 * 86400], ["year", 365 * 86400]];
        let u = units[0];
        for (const x of units)
            if (sec >= x[1])
                u = x;
        return rtf.format(-Math.floor(sec / u[1]), u[0]);
    }

    //  The relative times stay current (once every 30 s)
    setInterval(() => document.querySelectorAll(".prof-ago[data-time]").forEach(s => s.textContent = agoText(+s.dataset.time)), 30000);

    /**
     * The url of a menu icon: an icon class as it is, a relative image url resolved against the site root (menu urls are relative to it).
     * @param {string} icon The IconClass of a menu item.
     * @returns {string}
     */
    const iconUrl = icon => /[\/.]/.test(icon) && !/^([a-z]+:)?\/\//i.test(icon) ? Sw.Url.Root + icon : icon;

    /**
     * The icon name of a user agent: a phone or a computer.
     * @param {string} ua The user agent.
     * @returns {string}
     */
    const deviceIcon = ua => /Mobile|Android|iPhone|iPad/.test(ua || "") ? "phone" : "monitor";

    /**
     * A list row: icon, a title line with badges, a detail line, and actions at the end.
     * @param {object} o { Icon, Text, Badges: [elements], Sub: [nodes], Actions: [Sw.Button] }.
     * @returns {HTMLLIElement}
     */
    function row(o) {
        const text = el("div.prof-row-text", {},
            el("div.prof-row-title", {}, el("span.prof-row-name.sw-selectable", { text: o.Text }), ...(o.Badges || [])),
            o.Sub && o.Sub.length ? el("div.prof-row-sub.sw-selectable", {}, ...o.Sub) : null);
        const acts = (o.Actions || []).filter(Boolean);
        return el("li.prof-row", {},
            el("span.prof-row-ico", { attrs: { "aria-hidden": "true" } }, Sw.Icon(o.Icon)),
            text,
            acts.length ? el("div.prof-row-actions", {}, ...acts.map(a => a.E || a)) : null);
    }

    /**
     * The middle dot between parts of a detail line.
     * @returns {HTMLSpanElement}
     */
    const dot = () => el("span.prof-dot", { attrs: { "aria-hidden": "true" }, text: " · " });

    // ------------------------------------------------------------------ account card

    /**
     * The account card: picture, names, kind and facts.
     * @param {object} p ProfileInfo.
     * @returns {object} The card.
     */
    function accountCard(p) {
        const img = Sw.CreateImg ? Sw.CreateImg({ ShowError: false }) : document.createElement("img");
        img.className = "prof-pic-img";
        img.alt = "";
        Sw.SetImageSource(img, Sw.Url.Root + "auth/UserImages/Current/large", { ReloadOn: "UserImageChanged" });
        let pic;
        if (p.CanUploadPicture && Sw.UserPicture) {
            const t = _TF("Change your picture", "Tool tip of the picture of the signed in user on the profile page: a click opens the picture dialog");
            pic = el("button.prof-pic.prof-pic-button", { type: "button", title: t, attrs: { "aria-label": t } }, img,
                el("span.prof-pic-edit", { attrs: { "aria-hidden": "true" } }, Sw.Icon("edit")));
            pic.addEventListener("click", async ev => {
                if (Sw.BadClick(ev))
                    return;
                if (await Sw.UserPicture.Choose({ CanUpload: true }))
                    Sw.SetImageSource(img, img.src, { FlushCache: true });
            });
        }
        else
            pic = el("span.prof-pic", { title: _TF("Your picture", "Tool tip of the picture of the signed in user on the profile page") }, img);

        const nameE = el("h2.prof-nick.sw-selectable", { text: p.NickName || p.UserName });
        const nameRow = el("div.prof-nick-row", {}, nameE);
        if (p.CanChangeNickName) {
            const b = new Sw.Button({
                Icon: "edit", Kind: "ghost", Small: true,
                Title: _TF("Change your nick name: the name other users see", "Tool tip of the button next to the nick name on the profile page"),
                AriaLabel: _TF("Change nick name", "Accessible name of the button that changes the nick name on the profile page"),
                OnClick: async () => {
                    const v = await Sw.Dialog.Prompt(
                        _TF("Change nick name", "Title of the dialog that changes the nick name of the signed in user"),
                        nameE.textContent,
                        _TF("Nick name", "Label of the field with the new nick name"),
                        {
                            Text: _TF("The name other users see. Your user name stays the same.", "Text of the dialog that changes the nick name"),
                            Validate: s => (s || "").trim() ? null : _TF("Enter a nick name", "Error of the change nick name dialog when the name is empty"),
                        });
                    if (v === null || v === undefined || v.trim() === nameE.textContent)
                        return;
                    const n = await call("ChangeNickName", v.trim());
                    nameE.textContent = n || v.trim();
                    Sw.InterOp.Post("UserImageChanged");
                },
            });
            nameRow.append(b.E);
        }
        const kind = p.Kind ? Sw.Badge(p.Kind === "Built-in user"
            ? _TF("Built-in user", "Badge on the profile page: the account is a user of the server configuration")
            : p.Kind === "User account" ? _TF("User account", "Badge on the profile page: the account is a registered user account") : p.Kind) : null;
        const head = el("div.prof-id", {}, pic,
            el("div.prof-id-text", {}, nameRow,
                el("div.prof-id-sub", {}, el("span.sw-selectable", { text: p.UserName }), kind)));

        const items = [
            { Label: _TF("User name", "Label of the user name of the signed in user on the profile page"), Value: p.UserName, Copy: true },
        ];
        //  (an authorizer may fill the e-mail with the user name, ex: built-in users: only a real address is shown)
        if (p.Email && p.Email.includes("@"))
            items.push({ Label: _TF("Email", "Label of the e-mail address of the signed in user on the profile page"), Value: p.Email, Copy: true });
        if (p.Phone)
            items.push({ Label: _TF("Phone", "Label of the phone number of the signed in user on the profile page"), Value: p.Phone, Copy: true });
        items.push({
            Label: _TF("Roles", "Label of the security roles (tokens) of the signed in user on the profile page"),
            Value: p.Tokens && p.Tokens.length ? p.Tokens.join(", ") : _TF("None", "Value of the roles on the profile page when the user has no roles"),
            Title: _TF("What you may do on this site", "Tool tip of the roles on the profile page"),
        });
        if (p.Created)
            items.push({ Label: _TF("Member since", "Label of the date the account was created on the profile page"), Value: Sw.Format.DateText(p.Created) });
        items.push({
            Label: _TF("Signed in with", "Label of how this session signed in, on the profile page"),
            Value: p.PassKeySignIn ? _TF("Passkey", "How this session signed in: with a passkey") : _TF("Password or link", "How this session signed in: with a password, or a link or code sent by e-mail"),
        });
        const facts = Sw.Facts({ Items: items, Card: false, Label: _TF("Account facts", "Accessible name of the facts of the account on the profile page") });
        return Sw.Card({ Class: "prof-account", Span: 12, Body: [head, facts.E] });
    }

    // ------------------------------------------------------------------ account actions (the user menu)

    /**
     * The account actions of the user menu, flat (folders unwrapped, separators dropped).
     * @returns {Promise<object[]>} Menu items with an url.
     */
    async function menuActions() {
        let m;
        try {
            m = await Sw.Net.Send(Sw.Url.Root + "Api/application/GetMenu", "User");
        }
        catch {
            return [];
        }
        //  Items with a NameArg (C# WebMenuItem.NameArg) have the placeholder {0} in their translated Name / Title (as Sw.Shell.FillNameArgs)
        const fill = items => {
            for (const it of items || []) {
                if (!it)
                    continue;
                if (it.NameArg != null) {
                    it.Name = Sw.Auth.FillName(it.Name, it.NameArg);
                    it.Title = Sw.Auth.FillName(it.Title, it.NameArg);
                }
                fill(it.Children);
            }
        };
        fill(m && m.Items);
        const out = [];
        //  A folder in the menu (ex: "Management") is a group of its own, named as the folder
        const walk = (items, folder) => {
            for (const it of items || []) {
                if (!it || it.Id === "-")
                    continue;
                if (Array.isArray(it.Children) && it.Children.length)
                    walk(it.Children, it.Name);
                else if (it.Data && !Skip.test(it.Id || ""))
                    out.push(Object.assign({}, it, { Folder: folder || null }));
            }
        };
        let items = (m && m.Items) || [];
        //  The menu as the shell shows it: a single root folder ("User") is unwrapped
        if (items.length === 1 && Array.isArray(items[0].Children))
            items = items[0].Children;
        walk(items, null);
        return out;
    }

    /**
     * The group of an account action.
     * @param {object} it Menu item.
     * @returns {string} "signin" | "contact" | "more" | "folder:<name>".
     */
    function groupOf(it) {
        if (it.Folder)
            return "folder:" + it.Folder;
        const s = (it.Id || "") + " " + (it.Data || "");
        if (/passkey|password/i.test(s))
            return "signin";
        if (/email|phone/i.test(s))
            return "contact";
        return "more";
    }

    /**
     * A card with account actions (each a row that opens the page of the action).
     * @param {string} title Card title.
     * @param {string} sub Sub title.
     * @param {object[]} items Menu items.
     * @param {number} span Grid span.
     * @returns {object} The card.
     */
    function actionsCard(title, sub, items, span) {
        const ul = el("ul.sw-rows.prof-actions");
        for (const it of items) {
            const danger = /delete/i.test(it.Id || "") && !/email|phone|password|passkey/i.test(it.Id || "");
            const b = el("button.sw-rows-link" + (danger ? ".prof-danger" : ""), { type: "button", title: it.Title || null },
                el("span.prof-act-ico", { attrs: { "aria-hidden": "true" } }, it.IconClass ? Sw.LineIcon(iconUrl(it.IconClass), "prof-act-icon") : Sw.Icon("right")),
                el("span.sw-rows-text", { text: it.Name }),
                el("span.prof-act-go", { attrs: { "aria-hidden": "true" } }, Sw.Icon("right")));
            b.addEventListener("click", ev => {
                if (!Sw.BadClick(ev))
                    open(it.Data);
            });
            ul.append(el("li", {}, b));
        }
        return Sw.Card({ Title: title, Sub: sub, Span: span, Flush: true, Body: ul });
    }

    // ------------------------------------------------------------------ sessions

    /**
     * The sessions card (live: rebuilt after every change).
     * @returns {object} The card with Load().
     */
    function sessionsCard() {
        const ul = el("ul.sw-rows.prof-list");
        const others = new Sw.Button({
            Text: _TF("Sign out other sessions", "Button of the sessions card on the profile page: signs out every session but this one"),
            Icon: "logout", Kind: "danger", Small: true,
            Title: _TF("Sign out every other browser and device where you are signed in; this one stays signed in", "Tool tip of the sign out other sessions button"),
            OnClick: async () => {
                if (!await Sw.Dialog.Confirm(
                    _TF("Sign out other sessions?", "Title of the confirmation of signing out every other session"),
                    _TF("Every other browser and device where you are signed in is signed out. This one stays signed in.", "Text of the confirmation of signing out every other session"),
                    _TF("Sign out others", "Button of the confirmation that signs out every other session"),
                    { Danger: true, OkIcon: "logout" }))
                    return;
                const n = await call("EndMyOtherSessions", 0);
                Sw.Info(_T("{0} sessions signed out", Sw.Format.Number(n || 0), "Toast after signing out the other sessions on the profile page.{0} is the number of sessions"));
                await card.Load();
            },
        });
        const card = Sw.Card({
            Title: _TF("Sessions", "Title of the card with the sessions of the signed in user on the profile page"),
            Sub: _TF("Where you are signed in now", "Sub title of the sessions card on the profile page"),
            Span: 6, Flush: true, Tools: [others], Body: ul,
        });
        const state = { Sig: null };
        /**
         * Load the sessions.
         * @param {boolean} [quiet] A periodic refresh: a failure keeps the rows that are shown (no error state, no toast).
         */
        card.Load = async quiet => {
            let list;
            try {
                list = await get("GetMySessions", quiet) || [];
            }
            catch (e) {
                if (quiet && state.Sig !== null)
                    return;
                state.Sig = null;
                ul.replaceChildren(el("li.prof-state", {}, Sw.StateView({ Kind: "error", Small: true, Title: _TF("Can't show the sessions", "Error of the sessions card"), Text: Sw.Net.Message ? Sw.Net.Message(null, e) : String(e) }).E));
                return;
            }
            card.SetCount && card.SetCount(list.length);
            others.SetDisabled(list.length <= 1, list.length <= 1 ? _TF("You are not signed in anywhere else", "Why the sign out other sessions button is disabled") : false);
            //  (the last activity in minutes: the relative times stay live by themselves, a new request of this session changes nothing visible)
            setRows(ul, state, list.map(s => [s.Id, s.Current, s.ThisDevice, s.PassKey, s.UserAgent, s.Address, Math.floor(new Date(s.LastActivity).getTime() / 60000)]), () => list.map(s => {
                const badges = [];
                if (s.Current)
                    badges.push(Sw.Badge(_TF("This session", "Badge of the session that shows the page, on the profile page"), "accent"));
                else if (s.ThisDevice)
                    badges.push(Sw.Badge(_TF("This browser", "Badge of a session in the same browser, on the profile page")));
                if (s.PassKey)
                    badges.push(Sw.Badge(_TF("Passkey", "Badge of a session that signed in with a passkey, on the profile page"), "ok"));
                const end = s.Current ? null : new Sw.Button({
                    Text: _TF("Sign out", "Button of a session row on the profile page: signs that session out"), Kind: "ghost", Small: true,
                    AriaLabel: _T("Sign out the session of {0}", Sw.Cells.UserAgentText(s.UserAgent), "Accessible name of the sign out button of a session row.{0} is the browser, ex: Edge 140 on Windows"),
                    Title: _TF("Sign out this session: that browser has to sign in again", "Tool tip of the sign out button of a session row"),
                    OnClick: async () => {
                        await call("EndMySession", s.Id);
                        await card.Load();
                    },
                });
                return row({
                    Icon: deviceIcon(s.UserAgent),
                    Text: Sw.Cells.UserAgentText(s.UserAgent),
                    Badges: badges,
                    Sub: [Sw.Cells.IpLink(s.Address), dot(), document.createTextNode(_TF("active", "Before the time of the last request of a session, on the profile page, ex: active 5 minutes ago") + " "), liveAgo(s.LastActivity)],
                    Actions: [end],
                });
            }));
        };
        return card;
    }

    // ------------------------------------------------------------------ devices

    /**
     * The recent devices card.
     * @param {object} sessions The sessions card (reloaded after a device was forgotten: its sessions are signed out).
     * @returns {object} The card with Load().
     */
    function devicesCard(sessions) {
        const ul = el("ul.sw-rows.prof-list");
        const card = Sw.Card({
            Title: _TF("Recent devices", "Title of the card with the browsers the user signed in from, on the profile page"),
            Sub: _TF("Browsers you signed in from", "Sub title of the recent devices card on the profile page"),
            Span: 6, Flush: true, Body: ul,
        });
        const state = { Sig: null };
        /**
         * Load the devices.
         * @param {boolean} [quiet] A periodic refresh: a failure keeps the rows that are shown (no error state, no toast).
         */
        card.Load = async quiet => {
            let list;
            try {
                list = await get("GetMyDevices", quiet) || [];
            }
            catch (e) {
                if (quiet && state.Sig !== null)
                    return;
                state.Sig = null;
                ul.replaceChildren(el("li.prof-state", {}, Sw.StateView({ Kind: "error", Small: true, Title: _TF("Can't show the devices", "Error of the recent devices card"), Text: String(e && e.message || e) }).E));
                return;
            }
            card.SetCount && card.SetCount(list.length);
            if (!list.length) {
                setRows(ul, state, [], () => [el("li.prof-state", {}, Sw.StateView({
                    Kind: "empty", Small: true, Icon: "monitor",
                    Title: _TF("No devices yet", "Empty state of the recent devices card"),
                    Text: _TF("The browsers you sign in from show up here.", "Empty state text of the recent devices card"),
                }).E)]);
                return;
            }
            setRows(ul, state, list, () => list.map(d => {
                const badges = [];
                if (d.ThisDevice)
                    badges.push(Sw.Badge(_TF("This device", "Badge of the device that shows the page, on the profile page"), "accent"));
                else if (d.SignedIn)
                    badges.push(Sw.Badge(_TF("Signed in", "Badge of a device where the user is signed in now, on the profile page"), "ok"));
                const forget = d.ThisDevice ? null : new Sw.Button({
                    Text: _TF("Forget", "Button of a device row on the profile page: removes it from the list and signs it out"), Kind: "ghost", Small: true,
                    AriaLabel: _T("Forget {0}", Sw.Cells.UserAgentText(d.UserAgent), "Accessible name of the forget button of a device row.{0} is the browser, ex: Edge 140 on Windows"),
                    Title: _TF("Remove the device from the list and sign it out", "Tool tip of the forget button of a device row"),
                    OnClick: async () => {
                        if (!await Sw.Dialog.Confirm(
                            _TF("Forget the device?", "Title of the confirmation of forgetting a device on the profile page"),
                            _T("{0} is removed from the list and signed out. It shows up again when you sign in there.", Sw.Cells.UserAgentText(d.UserAgent), "Text of the confirmation of forgetting a device.{0} is the browser, ex: Edge 140 on Windows"),
                            _TF("Forget device", "Button of the confirmation that forgets a device"),
                            { Danger: true, OkIcon: "trash" }))
                            return;
                        await call("ForgetMyDevice", d.Id);
                        await Promise.all([card.Load(), sessions.Load()]);
                    },
                });
                const count = d.SignIns === 1
                    ? _TF("1 sign in", "Number of sign ins on a device, on the profile page (one)")
                    : _T("{0} sign ins", Sw.Format.Number(d.SignIns || 0), "Number of sign ins on a device, on the profile page.{0} is the number");
                const sub = [document.createTextNode(_TF("last", "Before the time of the last sign in on a device, on the profile page, ex: last 2 days ago") + " "), liveAgo(d.LastSeen), dot(), document.createTextNode(count)];
                if (d.Address)
                    sub.push(dot(), Sw.Cells.IpLink(d.Address));
                return row({
                    Icon: deviceIcon(d.UserAgent),
                    Text: Sw.Cells.UserAgentText(d.UserAgent),
                    Badges: badges, Sub: sub, Actions: [forget],
                });
            }));
        };
        return card;
    }

    // ------------------------------------------------------------------ storage

    /**
     * The storage card (when a user storage service runs): the used space of the quota as a meter and text, the counts and the limits,
     * and "Show data" (the file browser, userStorage/index.html). Api/UserStorage/GetMyStorageStats.
     * @returns {object} The card with Load(quiet).
     */
    function storageCard() {
        const bytes = v => Sw.Format.Bytes(v || 0);
        const number = v => Sw.Format.Number(v || 0);
        let page = "userStorage/index.html";
        const meter = Sw.Meter({ Label: _TF("Storage used", "Accessible name of the meter of the used storage on the profile page"), Value: 0, Max: 1, Warn: 0.8, Danger: 0.95 });
        const text = el("p.prof-storage-text.sw-selectable");
        const facts = el("div.prof-storage-facts");
        const show = new Sw.Button({
            Text: _TF("Show data", "Button of the storage card on the profile page: opens the file browser with the stored files and links"), Icon: "folder", Small: true,
            Title: _TF("See, share, download and delete your stored files and links", "Tool tip of the show data button of the storage card on the profile page"),
            OnClick: () => open(page),
        });
        const card = Sw.Card({
            Title: _TF("Storage", "Title of the card with the stored files of the signed in user on the profile page"),
            Sub: _TF("Your stored files and links", "Sub title of the storage card on the profile page"),
            Span: 12, Class: "prof-storage", Tools: [show],
            Body: [el("div.prof-storage-use", {}, meter.E, text), facts],
        });
        const state = { Sig: null };
        card.Load = async quiet => {
            let s;
            try {
                s = await Sw.Net.Get(Sw.Url.Root + "Api/UserStorage/GetMyStorageStats", { Reload: true, NoNavigate: true, Detached: !!quiet });
            }
            catch (e) {
                if (quiet && state.Sig !== null)
                    return;
                state.Sig = null;
                facts.replaceChildren(Sw.StateView({ Kind: "error", Small: true, Title: _TF("Can't show the storage", "Error of the storage card on the profile page"), Text: String(e && e.message || e) }).E);
                return;
            }
            if (!s)
                return;
            page = s.Page || page;
            const sig = JSON.stringify(s);
            if (sig === state.Sig)
                return;
            state.Sig = sig;
            const pct = s.QuotaBytes > 0 ? Math.round(100 * s.UsedBytes / s.QuotaBytes) : 0;
            meter.Set(s.UsedBytes, Math.max(1, s.QuotaBytes));
            text.textContent = _T("{0} of {1} used ({2} %)", bytes(s.UsedBytes), bytes(s.QuotaBytes), number(pct), "The used storage on the profile page.{0} is the used size, ex: 12.3 MB.{1} is the quota, ex: 100 MB.{2} is the percentage");
            const d = s.RetentionDays || [];
            const items = [
                { Label: _TF("Files", "Label of the number of stored files on the profile page"), Value: number(s.FileCount), Title: _T("{0} private, {1} protected, {2} public", number(s.PrivateCount), number(s.ProtectedCount), number(s.PublicCount), "Tool tip of the number of stored files on the profile page.{0}, {1} and {2} are numbers of files") },
                { Label: _TF("Links", "Label of the number of stored links on the profile page"), Value: number(s.LinkCount) },
                { Label: _TF("Files in links", "Label of the number of stored files that are part of a link, on the profile page"), Value: number(s.LinkedFileCount), Title: _TF("They can't be deleted until their link is", "Tool tip of the number of files in links on the profile page") },
                { Label: _TF("Quota", "Label of the storage quota on the profile page"), Value: bytes(s.QuotaBytes), Title: _TF("When you use more, the files you viewed least recently are deleted", "Tool tip of the quota on the profile page") },
                { Label: _TF("Largest upload", "Label of the largest file that may be uploaded, on the profile page"), Value: s.MaxFileSize > 0 ? bytes(s.MaxFileSize) : _TF("Uploads are off", "Value of the largest upload on the profile page when uploads are not enabled") },
                { Label: _TF("Kept after the last view", "Label of how long stored files are kept, on the profile page"), Value: _T("{0} / {1} / {2} days", number(d[0]), number(d[1]), number(d[2]), "How long files are kept after the last view, on the profile page.{0} private, {1} protected, {2} public: numbers of days"), Title: _TF("Private / protected / public files", "Tool tip of how long stored files are kept, on the profile page") },
            ];
            facts.replaceChildren(Sw.Facts({ Items: items, Card: false, Label: _TF("Storage facts", "Accessible name of the facts of the storage card on the profile page") }).E);
        };
        return card;
    }

    /**
     * Refresh the live cards (sessions, devices, storage) every RefreshMs while the page is visible: paused while the tab is hidden, at once
     * when it is shown again after more than RefreshMs. A refresh only rebuilds a list that changed (no flicker, the focus stays) and a
     * failure keeps what is shown.
     * @param {object[]} cards Cards with Load(quiet).
     */
    function autoRefresh(cards) {
        let last = Date.now();
        let busy = false;
        const run = async () => {
            if (busy || document.hidden)
                return;
            busy = true;
            try {
                await Promise.all(cards.map(c => c.Load(true)));
            }
            finally {
                last = Date.now();
                busy = false;
            }
        };
        setInterval(() => {
            if (Date.now() - last >= RefreshMs)
                run();
        }, 5000);
        document.addEventListener("visibilitychange", () => {
            if (!document.hidden && (Date.now() - last >= RefreshMs))
                run();
        });
    }

    // ------------------------------------------------------------------ page

    /**
     * Page entry point (body onload).
     * @returns {Promise<void>}
     */
    async function profileMain() {
        const done = Sw.Page.Loading ? Sw.Page.Loading() : () => { };
        try {
            const signOut = new Sw.Button({
                Text: _TF("Sign out", "Button in the header of the profile page that signs out"), Icon: "logout",
                Title: _TF("Sign out of this session", "Tool tip of the sign out button of the profile page"),
                OnClick: async () => { await Sw.Auth.Logout(); },
            });
            const page = Sw.PageLayout({
                Type: "dash",
                Title: _TF("Profile", "Title of the profile page of the signed in user"),
                Description: _TF("Your account, how you sign in and where you are signed in.", "One line description of the profile page"),
                Actions: [signOut],
            });
            let p;
            try {
                p = await get("GetProfile");
            }
            catch (e) {
                p = null;
            }
            if (!p) {
                page.Add(Sw.StateView({
                    Kind: "empty", Icon: "user",
                    Title: _TF("You are not signed in", "Title of the profile page when no user is signed in"),
                    Text: _TF("Sign in to see your profile.", "Text of the profile page when no user is signed in"),
                }));
                signOut.E.hidden = true;
                return;
            }
            const actions = await menuActions();
            const groups = { signin: [], contact: [], more: [] };
            for (const it of actions)
                (groups[groupOf(it)] ??= []).push(it);
            const sessions = sessionsCard();
            const devices = devicesCard(sessions);
            const cards = [];
            //  Roles held back until a passkey sign in (the server's PassKeyRoles): say which, and how to get them
            if (p.WithheldRoles && p.WithheldRoles.length) {
                const add = actions.find(x => /(^|\/)AddPassKey$/i.test(x.Id || ""));
                const tools = [];
                if (add)
                    tools.push(new Sw.Button({ Text: add.Name, Icon: "plus", Kind: "primary", Small: true, Title: add.Title || null, OnClick: () => open(add.Data) }));
                tools.push(new Sw.Button({
                    Text: _TF("Sign out", "Button of the notice about roles that need a passkey sign in, on the profile page"), Icon: "logout", Small: true,
                    Title: _TF("Sign out, then sign in with a passkey to get every role", "Tool tip of the sign out button of the notice about roles that need a passkey sign in"),
                    OnClick: async () => { await Sw.Auth.Logout(); },
                }));
                const text = el("p.prof-notice-text.sw-selectable", {
                    text: _T("Your roles {0} are only given when you sign in with a passkey.", p.WithheldRoles.join(", "), "Notice on the profile page.{0} is a comma separated list of roles, ex: admin, ops") + " " +
                        (add ? _TF("Add a passkey, then sign out and sign in with it.", "Second sentence of the notice about roles that need a passkey sign in, when the user can add a passkey")
                            : _TF("Sign out and sign in with your passkey.", "Second sentence of the notice about roles that need a passkey sign in, when the user already has a passkey")),
                });
                cards.push(Sw.Card({
                    Title: _TF("Sign in with a passkey to use every role", "Title of the notice on the profile page about roles that need a passkey sign in"),
                    Class: "prof-notice", Span: 12, Tools: tools, Body: text,
                }));
            }
            cards.push(accountCard(p));
            const wide = !(groups.signin.length && groups.contact.length);
            if (groups.signin.length)
                cards.push(actionsCard(_TF("Sign in", "Title of the card with the password and passkey actions on the profile page"), _TF("Password and passkeys", "Sub title of the sign in card on the profile page"), groups.signin, wide ? 12 : 6));
            if (groups.contact.length)
                cards.push(actionsCard(_TF("Contact details", "Title of the card with the e-mail and phone actions on the profile page"), _TF("Email and phone", "Sub title of the contact details card on the profile page"), groups.contact, wide ? 12 : 6));
            cards.push(sessions, devices);
            const storage = p.HasUserStorage ? storageCard() : null;
            if (storage)
                cards.push(storage);
            //  The other actions ("Account": ex: delete account) and the menu folders (ex: "Management"), two per row
            const rest = [];
            if (groups.more.length)
                rest.push([_TF("Account", "Title of the card with the other account actions on the profile page (ex: delete account)"), _TF("Other account pages", "Sub title of the account card on the profile page"), groups.more]);
            for (const k of Object.keys(groups).filter(k => k.startsWith("folder:")))
                rest.push([k.substring(7), null, groups[k]]);
            for (const r of rest)
                cards.push(actionsCard(r[0], r[1], r[2], rest.length > 1 ? 6 : 12));
            page.Add(Sw.Grid({ Content: cards, Label: _TF("Profile", "Accessible name of the cards of the profile page") }));
            const live = [sessions, devices, storage].filter(Boolean);
            await Promise.all(live.map(c => c.Load()));
            autoRefresh(live);
        }
        finally {
            done();
        }
    }

    window.profileMain = profileMain;
})();
