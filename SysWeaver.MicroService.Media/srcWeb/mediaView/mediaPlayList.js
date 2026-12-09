/**
 * @file mediaView/mediaPlayList.js - Sw.MediaPlayList: play lists of media (a slide show of pictures, videos, effects and sounds), the
 * rules every player of a list shares and the play list editor (a plug-in of the object editor, Sw.Edit spec "PlayList").
 *
 * A play list is an array of media items { Type (MediaTypes: Image 0, Video 1, Audio 2, YouTube 3, Effect 4, Text 5), Link, Data }.
 * The time of each item is Data.Duration in seconds (C# MediaImage / MediaEffect / MediaAudio .Duration), 0 = the default:
 * - a picture, an effect or a text is shown that long; 0 = the default of the list (Seconds: an even share of the list's total time when
 *   it has one, ex: the time of a question, else the list's default, ex: "Seconds per picture" of a theme);
 * - a video, a sound or a YouTube video plays at most that long; 0 = to its end.
 * A list of one item plays it in a loop.
 *
 * The editor (a member with the spec "PlayList", ex: C# [EditType("PlayList:visual")] on a media array, or a client member with
 * Type: "PlayList"): one row per item (picture, name, kind, seconds, settings, remove), "Add" (the app's media picker), re-order by drag
 * and drop or Alt+Up / Down; every change is one undo step of the object editor. Spec arguments: the kinds that can be added ("visual",
 * "audio", "image"; none = every kind). Member fields it reads (all optional): Max (the most items), DefaultText (what 0 seconds means,
 * shown as the placeholder of the seconds), EmptyText, MediaDefaults (Data every added media starts with).
 *
 * The app supplies the media library with Sw.MediaPlayList.Configure({ Pick, Thumb, Name, Kind, Settings }), see Configure.
 * Global: Sw.MediaPlayList. Needs sw/ui.js (Sw.el, Sw.Button); the editor needs edit/Edit.js (it registers itself when that is loaded).
 */
(function () {
    "use strict";

    const scriptUrl = document.currentScript ? document.currentScript.src : document.baseURI;
    const Image = 0, Video = 1, Audio = 2, YouTube = 3, Effect = 4, Text = 5;
    const el = (tag, cls, text) => Sw.el(tag, { class: cls, text });
    const clone = v => (v === undefined || v === null) ? v : JSON.parse(JSON.stringify(v));

    /** The app's media library (see Configure) */
    const hooks = {
        Pick: null,
        Thumb: m => "",
        Name: m => {
            const p = ("" + ((m && m.Link) || "")).split("/");
            let n = p[p.length - 1] || "";
            try {
                n = decodeURIComponent(n);
            }
            catch { }
            return n.replace(/\.[a-z0-9]{1,5}$/i, "").replace(/[_]+/g, " ");
        },
        Kind: m => [_T("Picture", "Media play list: the kind of an item: a picture"), _T("Video", "Media play list: the kind of an item: a video"),
            _T("Sound", "Media play list: the kind of an item: a sound"), _T("YouTube", "Media play list: the kind of an item: a YouTube video"),
            _T("Effect", "Media play list: the kind of an item: an animated effect"), _T("Text", "Media play list: the kind of an item: a text")][m ? m.Type : 0] || "",
        Settings: null,
        Allowed: null,
    };

    /** True for a kind that is shown for a time (a picture, an effect, a text), false for one that plays to its end (video, sound). */
    function IsTimed(type) {
        return (type === Image) || (type === Effect) || (type === Text) || (type === undefined) || (type === null);
    }

    /** The seconds set on an item (Data.Duration), 0 = the default. */
    function OwnSeconds(item) {
        const d = item && item.Data;
        const s = d ? Math.round(+d.Duration || 0) : 0;
        return s > 0 ? s : 0;
    }

    /**
     * The seconds of every item of a list as it plays.
     * @param {object[]} items The items.
     * @param {object} [o] { Default: the seconds of a shown item without its own (default 10), Total: the time of the whole list
     *   (ex: the time of a question): the items without their own time share what the others leave (at least Min each), Min (default 3) }.
     * @returns {number[]} The seconds of each item, 0 = it plays to its end (a video or sound without its own time).
     */
    function Seconds(items, o) {
        o = o || {};
        const list = items || [];
        const def = (+o.Default > 0) ? +o.Default : 10;
        const min = (+o.Min > 0) ? +o.Min : 3;
        let share = def;
        const total = +o.Total || 0;
        if (total > 0) {
            let fixed = 0, open = 0;
            for (const m of list) {
                const s = OwnSeconds(m);
                if (s > 0)
                    fixed += s;
                else if (IsTimed(m && m.Type))
                    ++open;
            }
            if (open > 0)
                share = Math.max(min, (total - fixed) / open);
        }
        return list.map(m => {
            const s = OwnSeconds(m);
            if (s > 0)
                return s;
            return IsTimed(m && m.Type) ? share : 0;
        });
    }

    /**
     * Set the media library of the app (once, before an editor is shown). Every field is optional:
     * - Pick(allow): async, the media picker; allow(type) tells which kinds can be used; returns an item { Type, Link, Data } or null.
     * - Thumb(item): the url of a small picture of an item ("" for none).
     * - Name(item): a readable name; Kind(item): the kind as a word ("Picture").
     * - Settings(item, onLive): async, the settings dialog of an item; onLive(data) shows settings while they are changed; returns the
     *   new Data or null (cancelled).
     * @param {object} o The hooks.
     */
    function Configure(o) {
        for (const k in o)
            if (o[k])
                hooks[k] = o[k];
    }

    let cssReady = null;
    function Css() {
        if (!cssReady)
            cssReady = Sw.Net.IncludeCss(scriptUrl, "mediaPlayList.css").catch(() => { });
        return cssReady;
    }

    /** A text of seconds ("8 s", "1:30") */
    function SecText(s) {
        s = Math.round(s);
        if (s < 60)
            return _T("{0} s", s, "Media play list: a time in seconds, {0} is the number");
        return Math.floor(s / 60) + ":" + String(s % 60).padStart(2, "0");
    }

    function Register() {
        if (!(window.Sw && Sw.Edit && Sw.Edit.Handler) || Register.Done)
            return;
        Register.Done = true;

        class EditTypePlayList extends Sw.Edit.Handler {
            IgnoreMembers = true;

            /** @param {string[]} kinds The kinds that can be added ("visual", "audio", "image"; none = every kind) */
            constructor(kinds) {
                super();
                const visual = t => t === Image || t === Video || t === YouTube || t === Effect || t === Text;
                const maps = { visual, audio: t => t === Audio || t === Video || t === YouTube, image: t => t === Image };
                //  ("=Name": the member of the same object with the default seconds of the list, ex: "PlayList:visual:=BodyDuration")
                const sib = (kinds || []).find(k => String(k).startsWith("="));
                this.DefaultFrom = sib ? String(sib).substring(1) : null;
                const use = (kinds || []).filter(k => !String(k).startsWith("=")).map(k => maps[String(k).toLowerCase()]).filter(x => x);
                this.Allow = use.length ? (t => use.some(f => f(t))) : (t => true);
            }

            GetDefault() { return []; }
            IsOfType(obj) { return Array.isArray(obj); }
            Condition(obj) { return Array.isArray(obj) ? obj.filter(m => m && typeof m === "object" && typeof m.Link === "string") : []; }
            ToString(obj) {
                const n = Array.isArray(obj) ? obj.length : 0;
                return n === 1 ? _T("1 item", "Media play list: the number of items when there is one") : _T("{0} items", n, "Media play list: the number of items, {0} is the number");
            }
            Hint(member) { return member.Hint || ""; }
            async Validate(obj, member, name) {
                const max = +member.Max || 0;
                if (max > 0 && Array.isArray(obj) && obj.length > max)
                    return [name, _T("At most {0} items", max, "Media play list: error when the list has too many items, {0} is the most")];
                return null;
            }

            async AddEditor(obj, editor, ctx, member, title, opts) {
                await Css();
                const mn = member.Name;
                if (!Array.isArray(obj[mn]))
                    obj[mn] = [];
                const readOnly = this.IsReadOnly(member, opts);
                const allow = this.Allow;
                const max = +member.Max || 0;
                const box = el("div", "sw-mpl");
                const list = el("ol", "sw-mpl-list");
                list.setAttribute("aria-label", Sw.Edit.Handler.Label(member));
                const empty = el("div", "sw-mpl-empty", member.EmptyText || _T("Nothing added yet", "Media play list: shown when the list is empty"));
                const foot = el("div", "sw-mpl-foot");
                const total = el("span", "sw-mpl-total");
                const nameOf = m => hooks.Name(m) || "";
                const set = (v, what) => editor.SetMemberValue(member, v, obj[mn], what);

                const add = new Sw.Button({
                    Text: _T("Add", "Media play list: button that adds a picture, video or effect to the list"), Icon: "plus", Kind: "secondary", Small: true,
                    Title: _T("Add a picture, video or effect (yours, a stock one, an upload or a link)", "Media play list: tool tip of the Add button"),
                    OnClick: async () => {
                        if (!hooks.Pick)
                            return;
                        const m = await hooks.Pick(allow);
                        if (!m)
                            return;
                        if (!allow(m.Type)) {
                            Sw.Fail(_T("That kind of media can not be used here.", "Media play list: error when a media of a kind the list does not take was chosen"));
                            return;
                        }
                        m.Data = Object.assign({}, m.Data || {}, member.MediaDefaults || {});
                        const v = (obj[mn] || []).concat([m]);
                        await set(v, _T("Added: {0}", nameOf(m), "Media play list: undo step after an item was added, {0} is its name"));
                        const rows = list.querySelectorAll(".sw-mpl-row");
                        const last = rows[rows.length - 1];
                        if (last)
                            last.focus();
                    },
                });

                const move = async (from, to) => {
                    const v = (obj[mn] || []).slice();
                    if (to < 0 || to >= v.length || from === to)
                        return;
                    const [m] = v.splice(from, 1);
                    v.splice(to, 0, m);
                    await set(v, _T("Moved: {0}", nameOf(m), "Media play list: undo step after an item was moved, {0} is its name"));
                    const r = list.children[to];
                    if (r)
                        r.firstElementChild.focus();
                };
                const remove = async i => {
                    const v = (obj[mn] || []).slice();
                    const [m] = v.splice(i, 1);
                    await set(v, _T("Removed: {0}", nameOf(m), "Media play list: undo step after an item was removed, {0} is its name"));
                    const r = list.children[Math.min(i, list.children.length - 1)];
                    (r ? r.firstElementChild : add.E).focus();
                };
                const setData = async (i, data, what) => {
                    const v = (obj[mn] || []).slice();
                    v[i] = Object.assign({}, v[i], { Data: data });
                    await set(v, what);
                };

                let dragFrom = -1;
                //  One row of an item. The row keeps its state ({M: the item, I: its place}): a change of the list that keeps the same media in the
                //  same order (the seconds, the settings) updates the rows in place, so an open section of settings stays open while it is used.
                const row = (m, i) => {
                    const st = { M: m, I: i, Secs: 0 };
                    const r = el("li", "sw-mpl-row-wrap");
                    const line = el("div", "sw-mpl-row");
                    line.tabIndex = 0;
                    r.append(line);
                    r.State = st;
                    r.Key = (m.Type ?? 0) + "|" + m.Link;
                    if (!readOnly) {
                        const grip = el("span", "sw-mpl-grip");
                        grip.setAttribute("aria-hidden", "true");
                        grip.title = _T("Drag to change the order (or Alt + Up / Down)", "Media play list: tool tip of the handle that moves an item");
                        line.append(grip);
                        line.draggable = true;
                        line.addEventListener("dragstart", ev => {
                            dragFrom = st.I;
                            line.classList.add("is-drag");
                            ev.dataTransfer.effectAllowed = "move";
                            ev.dataTransfer.setData("text/plain", nameOf(st.M));
                        });
                        line.addEventListener("dragend", () => {
                            dragFrom = -1;
                            line.classList.remove("is-drag");
                            list.querySelectorAll(".is-over").forEach(x => x.classList.remove("is-over"));
                        });
                        line.addEventListener("dragover", ev => {
                            if (dragFrom < 0)
                                return;
                            ev.preventDefault();
                            line.classList.add("is-over");
                        });
                        line.addEventListener("dragleave", () => line.classList.remove("is-over"));
                        line.addEventListener("drop", ev => {
                            if (dragFrom < 0)
                                return;
                            ev.preventDefault();
                            ev.stopPropagation();
                            const f = dragFrom;
                            dragFrom = -1;
                            move(f, st.I);
                        });
                        line.addEventListener("keydown", ev => {
                            if (ev.target !== line)
                                return;
                            if (ev.altKey && (ev.key === "ArrowUp" || ev.key === "ArrowDown")) {
                                ev.preventDefault();
                                ev.stopPropagation();
                                move(st.I, st.I + (ev.key === "ArrowUp" ? -1 : 1));
                            }
                            else if (ev.key === "Delete") {
                                ev.preventDefault();
                                ev.stopPropagation();
                                remove(st.I);
                            }
                        });
                    }
                    const pic = el("span", "sw-mpl-pic");
                    const src = hooks.Thumb(m);
                    if (src) {
                        const img = document.createElement("img");
                        img.alt = "";
                        img.loading = "lazy";
                        img.draggable = false;
                        img.src = src;
                        img.onerror = () => img.remove();
                        pic.append(img);
                    }
                    const num = el("span", "sw-mpl-num");
                    pic.append(num);
                    const text = el("span", "sw-mpl-text");
                    const name = nameOf(m);
                    text.append(el("span", "sw-mpl-name", name), el("span", "sw-mpl-kind", hooks.Kind(m)));
                    line.append(pic, text);
                    line.setAttribute("aria-label", name + ", " + hooks.Kind(m));

                    //  The seconds of the item (Data.Duration, 0 = the default: empty shows what that is)
                    const timed = IsTimed(m.Type);
                    const secBox = el("label", "sw-mpl-secs");
                    const sec = document.createElement("input");
                    sec.type = "number";
                    sec.min = "0";
                    sec.max = "" + (timed ? 300 : 3600);
                    sec.step = "1";
                    sec.inputMode = "numeric";
                    sec.title = timed ? _T("Seconds it is shown. Empty = the default.", "Media play list: tool tip of the seconds of a picture or effect")
                        : _T("The most seconds it plays. Empty = to its end.", "Media play list: tool tip of the seconds of a video or sound");
                    sec.setAttribute("aria-label", _T("Seconds of {0}", name, "Media play list: accessible name of the seconds of an item, {0} is its name"));
                    sec.disabled = readOnly;
                    sec.addEventListener("change", async () => {
                        const n = Math.max(0, Math.min(+sec.max, Math.round(+sec.value || 0)));
                        const d = Object.assign({}, st.M.Data || {}, { Duration: n });
                        await setData(st.I, d, n > 0 ? _T("{0}: {1} seconds", name, n, "Media play list: undo step after the seconds of an item were set, {0} is its name, {1} the seconds")
                            : _T("{0}: the default time", name, "Media play list: undo step after the seconds of an item were cleared"));
                    });
                    secBox.append(sec, el("span", "sw-mpl-unit", _T("s", "Media play list: the unit after the seconds of an item (seconds)")));
                    line.append(secBox);

                    //  (live: shows settings while they change, no undo step; the value before is put back before the one undo step)
                    let liveBefore = null;
                    const live = d => {
                        if (!liveBefore)
                            liveBefore = obj[mn];
                        const v = liveBefore.slice();
                        v[st.I] = Object.assign({}, st.M, { Data: Object.assign({}, d, { Duration: OwnSeconds(st.M) }) });
                        obj[mn] = v;
                        editor.Changed(member, v);
                    };
                    const commit = async (d, what) => {
                        if (liveBefore) {
                            obj[mn] = liveBefore;
                            liveBefore = null;
                        }
                        if (d)
                            await setData(st.I, Object.assign({}, d, { Duration: OwnSeconds(st.M) }), what);
                        else
                            editor.Changed(member, obj[mn]);
                    };

                    if (!readOnly) {
                        const tools = el("span", "sw-mpl-tools");
                        if (hooks.Settings) {
                            tools.append(new Sw.Button({
                                Text: "", Icon: "settings", Kind: "ghost", Small: true,
                                AriaLabel: _T("Settings of {0}", name, "Media play list: accessible name of the settings button of an item, {0} is its name"),
                                Title: _T("How it is shown: fit, crop, sound, the values of an effect", "Media play list: tool tip of the settings button of an item"),
                                OnClick: async () => {
                                    const d = await hooks.Settings(st.M, live);
                                    if (d || liveBefore)
                                        await commit(d, _T("Settings of {0}", name, "Media play list: undo step after the settings of an item were changed"));
                                },
                            }).E);
                        }
                        tools.append(new Sw.Button({
                            Text: "", Icon: "trash", Kind: "ghost", Small: true,
                            AriaLabel: _T("Remove {0}", name, "Media play list: accessible name of the remove button of an item, {0} is its name"),
                            Title: _T("Remove it from the list", "Media play list: tool tip of the remove button of an item"),
                            OnClick: () => remove(st.I),
                        }).E);
                        line.append(tools);
                    }

                    //  The settings of the item in place under it (hooks.Details, ex: the colours and sizes of an effect), made when opened
                    let details = null, detailsEd = null;
                    if (hooks.Details && (!hooks.HasDetails || hooks.HasDetails(m))) {
                        details = el("details", "sw-mpl-details");
                        const sum = el("summary", "sw-mpl-details-head", _T("Settings", "Media play list: heading of the settings of an item shown in place under it"));
                        details.append(sum);
                        if (member.OpenDetails || member.InlineFx)
                            details.open = true;
                        const make = async () => {
                            if (detailsEd || !details.open)
                                return;
                            detailsEd = { E: null, Set: null };
                            try {
                                const ed = await hooks.Details(st.M, {
                                    ReadOnly: readOnly,
                                    OnInput: d => live(d),
                                    OnChange: d => commit(d, _T("Settings of {0}", name, "Media play list: undo step after the settings of an item were changed")),
                                });
                                if (!ed || !ed.E) {
                                    details.remove();
                                    return;
                                }
                                detailsEd = ed;
                                if (ed.Count)
                                    sum.textContent = _T("Settings ({0})", ed.Count, "Media play list: heading of the settings of an item shown in place under it, {0} is the number of settings");
                                details.append(ed.E);
                            }
                            catch (e) {
                                console.warn("The settings of the media could not be shown: " + e);
                                details.remove();
                            }
                        };
                        details.addEventListener("toggle", make);
                        r.append(details);
                        if (details.open)
                            make();
                    }

                    r.Update = (nm, ni, secs) => {
                        st.M = nm;
                        st.I = ni;
                        num.textContent = "" + (ni + 1);
                        const own = OwnSeconds(nm);
                        if (document.activeElement !== sec)
                            sec.value = own > 0 ? "" + own : "";
                        sec.placeholder = timed ? (member.DefaultText || (secs > 0 ? SecText(secs) : _T("default", "Media play list: placeholder of the seconds of an item that uses the default time of the list"))) : _T("to the end", "Media play list: placeholder of the seconds of a video or sound that plays to its end");
                        if (detailsEd && typeof detailsEd.Set === "function" && !liveBefore)
                            detailsEd.Set(nm.Data || {});
                    };
                    return r;
                };

                const show = v => {
                    v = Array.isArray(v) ? v : [];
                    //  (the default seconds: the member's DefaultSeconds, else the member named by "=Name" in the spec, else unknown: "default")
                    const def = (+member.DefaultSeconds > 0) ? +member.DefaultSeconds : (this.DefaultFrom && (+obj[this.DefaultFrom] > 0) ? +obj[this.DefaultFrom] : 0);
                    const secs = Seconds(v, { Default: def || 1 }).map((s, i) => (def || OwnSeconds(v[i]) > 0 || !IsTimed(v[i].Type)) ? s : 0);
                    //  (the same media in the same order: update in place; else the rows again)
                    const rows = Array.from(list.children);
                    const same = rows.length === v.length && rows.every((r, i) => r.Key === ((v[i].Type ?? 0) + "|" + v[i].Link));
                    if (!same) {
                        const had = list.contains(document.activeElement);
                        list.replaceChildren(...v.map((m, i) => row(m, i)));
                        if (had && list.firstElementChild)
                            list.firstElementChild.firstElementChild.focus();
                    }
                    Array.from(list.children).forEach((r, i) => r.Update(v[i], i, secs[i]));
                    empty.hidden = v.length > 0;
                    list.hidden = v.length === 0;
                    add.E.hidden = readOnly || !hooks.Pick || (max > 0 && v.length >= max);
                    let sum = 0, open = false, unknown = false;
                    secs.forEach((s, i) => s > 0 ? sum += s : (IsTimed(v[i].Type) ? unknown = true : open = true));
                    total.textContent = v.length < 2 ? "" : (unknown || sum <= 0) ? _T("{0} items", v.length, "Media play list: the number of items of the list") : (open ? _T("{0} items, at least {1}", v.length, SecText(sum), "Media play list: the number of items and the time of the list when a video plays to its end")
                        : _T("{0} items, {1} in all", v.length, SecText(sum), "Media play list: the number of items and the time of the whole list"));
                };
                foot.append(add.E, total);
                box.append(list, empty, foot);
                show(obj[mn]);
                ctx.Element.append(box);
                const first = list.querySelector(".sw-mpl-row");
                return Sw.Edit.Handler.Item(obj, editor, member, { Focus: readOnly ? box : (first || add), Set: v => show(v) });
            }
        }

        Sw.Edit.RegisterSpec("PlayList", (typeName, parts) => new EditTypePlayList((parts || []).slice(1)));
    }

    window.Sw = window.Sw || {};
    Sw.MediaPlayList = { Configure, Seconds, OwnSeconds, IsTimed, Register, Css };
    Register();
})();
