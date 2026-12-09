/**
 * @file edit/EditDefs.js - Sw.Edit.Defs: setting definitions (the shape of the C# SettingDef of EffectWeaver.Common, the definitions of
 * Sw.PropertyEditor / Sw.Dialog.Form) edited by the object editor (Sw.Edit).
 *
 * The one editor of settings: the definitions become the members of a client type (labels, groups, units, hints, sliders, enums,
 * colors, vectors, read only rows, row menus) and Sw.Edit edits a view object of their values. So every setting gets what every other
 * value of the object editor has: copy / paste, drag a value onto another, the member menu (right click / long press: reset, copy,
 * paste, the definition's own items), undo / redo, the changed marks.
 *
 * Loaded by Edit.js (Sw.Edit.Init). Sw.PropertyEditor (ui/editors.js) creates one of these; a page can also use it directly:
 *   const ed = new Sw.Edit.Defs({ Defs, Values, OnInput, OnChange });  host.append(ed.E);  await ed.Ready;
 *
 * Definitions: { Key, Label, Type: "float" | "int" | "bool" | "enum" | "vec2" | "vec3" | "vec4" | "color" | "color4" | "string", Default,
 *   Min, Max, Step, Log, Unit, Desc (tool tip), Options: [{ Value, Label, Hint }] (enum), Names / Descs (vector components), Group,
 *   NoSlider, Multiline, Password (strings: a password input), Hint ("" = none), Help (a line under the value), ReadOnly, Map: { Min, Max, Unit, Format, Decimals } (a normalized
 *   value also shown in the units it stands for: "= 3000 lm"), Format ("{0} BPM", "{0:1} %"), Scale (shown and typed × Scale), Menu
 *   (items or function(def) -> items: the definition's own member menu items), Show(values) (false hides the row) }.
 * Options: Defs, Values, OnInput(key, value) (while a slider is dragged), OnChange(key, value) (committed: typed, a slider let go, a
 *   menu, paste, drop, undo), Realtime (default true: OnInput while dragging), Hints (default true), RowMenu(def) -> items (every row),
 *   ResetButtons (accepted: every row with a default has its reset button), ReadOnly, UndoStack (share one; false: the page owns the undo, Ctrl+Z goes on to it), Layout ("Desktop" |
 *   "Mobile", default: by the screen width), Tip (true: one dismissable tip above the rows on how to copy / paste / drag).
 * Methods (the same as Sw.PropertyEditor): SetValues(values), Get(key), SetVisible(keyOrFn, visible), SetEnabled(keyOrFn, enabled),
 *   SetError(key, text), SetHelp(key, text). Properties: E (the element, filled when Ready), Ready (a promise), Editor (the Sw.Edit).
 */

(() => {
    "use strict";

    const Sw = window.Sw;
    const Edit = Sw.Edit;
    const { el } = Sw;

    let Seq = 0;
    const TipKey = "SysWeaver.Edit.Defs.Tip";

    /** [r, g, b(, a)] (0..1) as a css hex color (#rrggbb, #rrggbbaa with alpha). */
    function colorToCss(v) {
        v = Array.isArray(v) ? v : [1, 1, 1];
        const h = x => Math.round(Math.max(0, Math.min(1, x || 0)) * 255).toString(16).padStart(2, "0");
        const a = v.length > 3 ? v[3] : 1;
        return "#" + h(v[0]) + h(v[1]) + h(v[2]) + (a < 1 ? h(a) : "");
    }

    /** A css color as [r, g, b, a] (0..1). */
    function cssToColor(s) {
        const c = typeof s === "string" && s ? Sw.Color.ParseCss(s) : null;
        return c ? [c[0] / 255, c[1] / 255, c[2] / 255, c[3]] : [0, 0, 0, 0];
    }

    /** The number of decimals of the numbers as written (0.25 -> 2). */
    function decimalsOf(...values) {
        let d = 0;
        for (const v of values) {
            const s = String(+Number(v).toPrecision(10));
            const i = s.indexOf(".");
            if (i >= 0 && !/e/i.test(s))
                d = Math.max(d, s.length - i - 1);
        }
        return d;
    }

    /** A number as shown: a Format template ("{0} BPM", "{0:1} %"), else 3 significant digits (or decimals) and the Unit. */
    function display(spec, v, decimals) {
        const f = spec && spec.Format;
        const num = x => typeof decimals === "number" && decimals >= 0 ? Number(x).toFixed(Math.min(6, decimals)) : String(+Number(x).toPrecision(3));
        if (f && f.indexOf("{0") >= 0)
            return f.replace(/\{0(?::(\d+))?\}/g, (_, dec) => dec !== undefined ? Number(v).toFixed(+dec) : num(v));
        return num(v) + (spec && spec.Unit ? " " + spec.Unit : "");
    }

    class Defs {
        /**
         * @param {object} o Options (see the file description).
         */
        constructor(o) {
            const t = this;
            o = o || {};
            t.O = o;
            t.Defs = (o.Defs || []).filter(d => d && d.Key !== undefined && d.Key !== null);
            t.DefMap = new Map(t.Defs.map(d => [d.Key, d]));
            t.Values = Object.assign({}, o.Values || {});
            t.Hidden = new Set();
            t.Disabled = new Set();
            t.Errors = new Map();
            t.Helps = new Map();
            for (const d of t.Defs)
                if (d.Help)
                    t.Helps.set(d.Key, d.Help);
            t.E = o.Host || el("div");
            t.E.classList.add("sw-props", "sw-edit-defs");
            t.Ready = t.Render().catch(e => {
                console.error("Sw.Edit.Defs: the settings could not be shown: " + (e && e.stack ? e.stack : e));
                t.E.replaceChildren(el("p.sw-muted", { text: _TF("The settings could not be shown.", "Text shown instead of a list of settings that failed to load") }));
            });
        }

        /**
         * The current value of a definition (its default when not set).
         * @param {object} d The definition.
         * @returns {*} The value.
         */
        Value(d) {
            const v = this.Values[d.Key];
            return v === undefined || v === null ? d.Default : v;
        }

        /**
         * The members of the client type, and how a value of each goes to / from the view object.
         */
        Build() {
            const t = this;
            const Fl = Edit.Flags;
            const members = [];
            const map = new Map();
            const seq = ++Seq;
            t.Seq = seq;
            const name = k => "m_" + String(k).replace(/[^A-Za-z0-9]/g, "_");
            const allRo = !!t.O.ReadOnly;
            const hints = t.O.Hints !== false;
            for (const d of t.Defs) {
                const ro = allRo || !!d.ReadOnly;
                const base = { DisplayName: d.Label || String(d.Key), Summary: d.Desc || null, Group: d.Group || null, Flags: Fl.IsPrimitive | (ro ? Fl.ReadOnly : 0) };
                if (!hints)
                    base.Hint = "";
                else if (d.Hint !== undefined && d.Hint !== null)
                    base.Hint = String(d.Hint);
                base.HideIf = () => t.Hidden.has(d.Key) || (typeof d.Show === "function" && !d.Show(t.Values));
                const menu = d.Menu ? () => (typeof d.Menu === "function" ? d.Menu(d) : d.Menu) : t.O.RowMenu ? () => t.O.RowMenu(d) : null;
                if (menu)
                    base.MenuItems = async () => ((await menu()) || []).filter(x => x);
                const add = (n, m, conv) => {
                    const mem = Object.assign({}, base, m, { Name: n });
                    if (m.Flags)
                        mem.Flags = base.Flags | m.Flags;
                    members.push(mem);
                    map.set(n, Object.assign({ Def: d, Name: n }, conv));
                };
                const S = typeof d.Scale === "number" && d.Scale && d.Scale !== 1 ? d.Scale : 1;
                const fix = x => +Number(x).toFixed(6);
                const num = (m, comp) => {
                    const slider = !d.NoSlider && d.Min !== undefined && d.Max !== undefined;
                    const isInt = d.Type === "int" && S === 1;
                    const step = d.Step !== undefined ? d.Step * S : undefined;
                    const def = comp === undefined ? d.Default : (Array.isArray(d.Default) ? d.Default[comp] : 0);
                    return Object.assign({
                        TypeName: isInt ? "System.Int32" : "System.Double", Flags: slider ? Fl.Slider : 0,
                        Min: d.Min !== undefined ? String(fix(d.Min * S)) : null, Max: d.Max !== undefined ? String(fix(d.Max * S)) : null,
                        EditParams: step !== undefined ? String(fix(step)) : null, Unit: d.Unit || null, Log: !!d.Log,
                        Default: typeof def === "number" ? String(fix(def * S)) : null,
                    }, m);
                };
                const toNum = v => typeof v === "number" ? fix(v * S) : v;
                const fromNum = v => typeof v === "number" ? (S === 1 ? v : +(v / S).toPrecision(12)) : v;
                switch (d.Type) {
                    case "bool":
                        add(name(d.Key), { TypeName: "System.Boolean", Default: d.Default ? "true" : "false" }, { To: v => !!v, From: v => !!v });
                        break;
                    case "enum": {
                        const opts = d.Options || [];
                        const clean = s => String(s ?? "").replace(/[<>|]/g, " ");
                        const di = Math.max(0, opts.findIndex(x => x.Value === d.Default));
                        add(name(d.Key), {
                            TypeName: "SysWeaver.EditDefs.Enum" + seq + "_" + String(d.Key).replace(/[^A-Za-z0-9]/g, ""), Flags: Fl.IsEnum,
                            Default: di + ">" + opts.map((x, i) => i + "<" + clean(x.Label ?? x.Value) + (x.Hint ? "<" + clean(x.Hint) : "")).join("|"),
                        }, { To: v => Math.max(0, opts.findIndex(x => x.Value === v)), From: i => (opts[i] || opts[0] || {}).Value });
                        break;
                    }
                    case "string":
                        add(name(d.Key), { TypeName: "System.String", Flags: (d.Multiline ? Fl.Multiline : 0) | (d.Password ? Fl.Password : 0), Default: d.Default ?? "" }, { To: v => v ?? "", From: v => v ?? "" });
                        break;
                    case "color":
                    case "color4": {
                        const four = d.Type === "color4";
                        const dv = Array.isArray(d.Default) ? d.Default : [1, 1, 1, 1];
                        if (d.Css)          //  a css color text (with alpha)
                            add(name(d.Key), { TypeName: "System.String", Type: "Color:Css:Alpha", Default: typeof d.Default === "string" ? d.Default : colorToCss(dv) }, {
                                //  (the value stays in its own form: a css text, or [r, g, b, a] when the default is one)
                                To: v => typeof v === "string" ? v : colorToCss(v || [0, 0, 0, 0]), From: v => typeof d.Default === "string" ? v : cssToColor(v),
                            });
                        else if (dv.slice(0, 3).every(x => x <= 1) && !d.Hdr)    //  a color in 0..1: as hex
                            add(name(d.Key), { TypeName: "System.String", Type: four ? "Color:Hex:Alpha" : "Color:Hex", Default: colorToCss(four ? dv : dv.slice(0, 3)) }, {
                                To: v => colorToCss(Array.isArray(v) ? (four ? v : v.slice(0, 3)) : [1, 1, 1]),
                                From: v => { const c = cssToColor(v); return four ? c : c.slice(0, 3); },
                            });
                        else                //  an HDR color (above 1): floats with an intensity
                            add(name(d.Key), { TypeName: "System.Single[]", Type: four ? "Color:HdrRgba::16" : "Color:HdrRgb::16", Default: JSON.stringify(dv) }, { To: v => (v || []).slice(), From: v => (v || []).slice() });
                        break;
                    }
                    case "vec2":
                    case "vec3":
                    case "vec4": {
                        //  A vector: one number per component ("Offset x"), each with the vector's range
                        const n = +d.Type[3];
                        const names = d.Names || ["x", "y", "z", "w"];
                        for (let i = 0; i < n; ++i) {
                            const m = num({ DisplayName: (d.Label || d.Key) + " " + (names[i] || i) }, i);
                            if (d.Descs && d.Descs[i])
                                m.Summary = d.Descs[i];
                            add(name(d.Key) + "_" + i, m, { Comp: i, N: n, To: v => toNum(Array.isArray(v) ? v[i] ?? 0 : 0), From: fromNum });
                        }
                        break;
                    }
                    default: {
                        //  A number; Map / Format: the value also shown in the units it stands for, after the box (see Suffix)
                        const m = num({});
                        const mapped = t.MapOf(d);
                        if (mapped || (d.Format && !d.Map)) {
                            //  (the unit slot is as wide as the widest text it shows)
                            const w = [d.Min ?? 0, d.Max ?? 1, d.Default ?? 0].map(x => t.SuffixText(d, x)).sort((a, b) => b.length - a.length)[0];
                            m.Unit = w || null;
                        }
                        add(name(d.Key), m, { To: toNum, From: fromNum, Suffix: mapped || (d.Format && !d.Map) ? x => t.SuffixText(d, x) : null });
                        break;
                    }
                }
            }
            return { members, map };
        }

        /** The Map of a definition when it is a usable one. */
        MapOf(d) {
            const m = d.Map;
            return m && typeof m.Min === "number" && typeof m.Max === "number" ? m : null;
        }

        /**
         * The text after the value box of a mapped / formatted number ("= 3000 lm", "BPM").
         * @param {object} d The definition.
         * @param {number} x The value.
         * @returns {string} The text.
         */
        SuffixText(d, x) {
            const m = this.MapOf(d);
            if (!m) {
                if (!d.Format)
                    return d.Unit || "";
                const f = String(d.Format).trim();
                const S = typeof d.Scale === "number" && d.Scale ? d.Scale : 1;
                return /^\{0(:\d+)?\}/.test(f) ? f.replace(/^\{0(:\d+)?\}/, "").trim() : display(d, (x ?? 0) * S);
            }
            const lo = d.Min ?? 0, hi = d.Max ?? 1;
            const k = hi > lo ? ((x ?? lo) - lo) / (hi - lo) : 0;
            const mv = m.Min + (m.Max - m.Min) * k;
            //  (decimals for steps of about 1 % of the range: a 0 .. 4 multiplier showed 0.123 as "= 0x")
            const span = Math.abs(m.Max - m.Min);
            const dec = m.Decimals ?? Math.min(4, Math.max(decimalsOf(m.Min, m.Max), span > 0 ? Math.ceil(-Math.log10(span / 100)) : 0));
            return _T("= {0}", display(m, mv, dec), "A normalized setting shown in the units it stands for, {0} the value");
        }

        /**
         * Build the editor.
         * @returns {Promise<void>}
         */
        async Render() {
            const t = this;
            await Edit.Init();
            const { members, map } = t.Build();
            t.Map = map;
            const vm = {};
            for (const [n, m] of map)
                vm[n] = m.To(t.Value(m.Def));
            const type = {
                TypeName: "SysWeaver.EditDefs.Settings" + t.Seq, DisplayName: _TF("Settings", "Name of an object of settings edited in the object editor"),
                Flags: Edit.Flags.IsObject, Members: members, Asm: "EditDefs.js",
            };
            Edit.AddType(type);
            const options = Edit.Options.CleanMenu.Clone();
            options.PlainHints = true;
            options.MarkChanged = t.O.MarkChanged !== false;
            options.TypeHints = t.O.Hints !== false;
            options.ReadOnly = !!t.O.ReadOnly;
            //  (UndoStack false: the page owns the undo (ex: the settings are a part of a bigger editor that records each change):
            //  Ctrl+Z / Ctrl+Y go on to it, the editor's own steps are never used)
            options.UndoStack = (t.O.UndoStack !== false && t.O.UndoStack) || new Edit.UndoStack();
            if (t.O.UndoStack === false)
                options.NoUndo = true;
            const layout = t.O.Layout || (window.matchMedia("(max-width: 760px)").matches ? "Mobile" : "Desktop");
            const ed = new Edit(type, layout, options);
            t.VM = vm;
            t.Last = {};
            for (const k of Object.keys(vm))
                t.Last[k] = JSON.stringify(vm[k]);
            await ed.SetObject(vm);
            t.Editor = ed;
            t.UndoStack = options.UndoStack;
            ed.Element.classList.add("sw-edit-defs-editor");
            //  A slider being dragged: OnInput; let go (or any other change): OnChange
            t.Pending = new Map();
            t.Down = false;
            ed.Element.addEventListener("pointerdown", () => t.Down = true, true);
            const up = () => {
                if (!t.Down)
                    return;
                t.Down = false;
                setTimeout(() => t.Flush(), 0);
            };
            window.addEventListener("pointerup", up, true);
            window.addEventListener("pointercancel", up, true);
            ed.Element.addEventListener("EditChange", () => t.Sync());
            options.UndoStack.OnChange(() => t.Sync());
            const parts = [];
            if (t.O.Tip && !options.ReadOnly && Sw.Storage && Sw.Storage.Get(TipKey) !== "hidden") {
                const touch = window.matchMedia("(hover: none)").matches;
                /* SwWeb:allow ux-tip-7 (one tip above the whole settings editor, not a text per row) */
                const text = touch ? _TF("Long press a setting's name to reset, copy or paste it.", "Tip above settings edited in the object editor on touch screens")
                    /* SwWeb:allow ux-tip-7 (one tip above the whole settings editor, not a text per row) */
                    : _TF("Right click a setting to reset, copy or paste it; drag its name onto another setting to copy the value.", "Tip above settings edited in the object editor");
                let tip = null;
                const close = new Sw.Button({
                    Icon: "close", Kind: "ghost", Small: true, Title: _TF("Hide this tip", "Tool tip of the button that hides the tip above settings"),
                    OnClick: () => {
                        Sw.Storage.Set(TipKey, "hidden");
                        tip.remove();
                    },
                });
                tip = el("div.sw-edit-defs-tip", null, el("span", { text }), close.E);
                parts.push(tip);
            }
            parts.push(ed.Element);
            t.E.replaceChildren(...parts);
            //  What was set before the editor was there
            for (const k of t.Disabled)
                t.ApplyEnabled(k, false);
            for (const [k, v] of t.Helps)
                t.ApplyNote(k, "help", v);
            for (const [k, v] of t.Errors)
                t.ApplyNote(k, "error", v);
            t.UpdateSuffixes();
        }

        /** The member items of a key (a vector has one per component). */
        Items(key) {
            const out = [];
            if (!this.Editor)
                return out;
            for (const [n, m] of this.Map)
                if (m.Def.Key === key) {
                    const it = this.Editor.MemberMap.get(n);
                    if (it)
                        out.push(it);
                }
            return out;
        }

        /** The keys a match selects (a key, or a function(def) returning true). */
        Keys(match) {
            return this.Defs.filter(d => typeof match === "function" ? match(d) : d.Key === match).map(d => d.Key);
        }

        /**
         * Read the view object back: every member that changed is a change of its definition (a slider being dragged: OnInput, else
         * OnChange).
         */
        Sync() {
            const t = this;
            const vm = (t.Editor && t.Editor.Object) || t.VM;
            const changed = new Set();
            for (const [n, m] of t.Map) {
                const j = JSON.stringify(vm[n]);
                if (j === t.Last[n])
                    continue;
                t.Last[n] = j;
                const d = m.Def;
                let v = m.From(vm[n]);
                //  A typed number outside the range is kept in it, as the slider keeps it (a critic typed 150 % and -5 and both were
                //  taken: the typed, the slid and a dropped value disagreed); the box shows what is kept
                if (typeof v === "number" && !d.NoSlider && (d.Type === "float" || d.Type === "int" || /^vec/.test(d.Type || "") || !d.Type)) {
                    const c = Math.min(d.Max ?? Infinity, Math.max(d.Min ?? -Infinity, v));
                    if (c !== v) {
                        v = c;
                        vm[n] = m.To(m.Comp !== undefined ? Object.assign([], (Array.isArray(t.Value(d)) ? t.Value(d) : []), { [m.Comp]: c }) : c);
                        t.Last[n] = JSON.stringify(vm[n]);
                        //  (after the change is done (the box does not reload while it processes one), and not while the box is
                        //  typed in: "150" must not jump to "100" at the "15")
                        const it = t.Editor && t.Editor.MemberMap.get(n);
                        if (it && it.UpdateValue) {
                            const show = () => {
                                const f = it.Focus;
                                if (f && document.activeElement === f)
                                    f.addEventListener("blur", () => setTimeout(show, 30), { once: true });
                                else
                                    it.UpdateValue(true);
                            };
                            //  (the box skips a reload while it still processes its change: tried again a moment later)
                            for (const ms of [30, 250, 800])
                                setTimeout(show, ms);
                        }
                    }
                }
                if (m.Comp !== undefined) {
                    const cur = (Array.isArray(t.Value(d)) ? t.Value(d) : []).slice();
                    while (cur.length < m.N)
                        cur.push(0);
                    cur[m.Comp] = v;
                    v = cur;
                }
                t.Values[d.Key] = v;
                changed.add(d.Key);
            }
            if (!changed.size)
                return;
            t.UpdateSuffixes();
            t.UpdateVisible();
            for (const k of changed) {
                const v = t.Values[k];
                if (t.Down) {
                    t.Pending.set(k, v);
                    if (t.O.Realtime !== false && t.O.OnInput)
                        t.O.OnInput(k, v);
                }
                else {
                    t.Pending.delete(k);
                    if (t.O.OnChange)
                        t.O.OnChange(k, v);
                }
            }
        }

        /** A drag ended: the values it left are committed (OnChange). */
        Flush() {
            const t = this;
            const p = Array.from(t.Pending.entries());
            t.Pending.clear();
            for (const [k] of p)
                if (t.O.OnChange)
                    t.O.OnChange(k, t.Values[k]);
        }

        /** The texts after the mapped / formatted numbers. */
        UpdateSuffixes() {
            const t = this;
            if (!t.Editor)
                return;
            for (const [n, m] of t.Map) {
                if (!m.Suffix)
                    continue;
                const it = t.Editor.MemberMap.get(n);
                const s = it && it.Row && it.Row.querySelector(".sw-edit-suffix");
                if (s)
                    s.textContent = m.Suffix(t.Value(m.Def));
            }
        }

        /** Hidden rows (SetVisible, a definition's Show) again. */
        UpdateVisible() {
            const t = this;
            if (!t.Editor)
                return;
            for (const [n, m] of t.Map) {
                const it = t.Editor.MemberMap.get(n);
                if (!it || !it.Hide)
                    continue;
                const d = m.Def;
                const hide = t.Hidden.has(d.Key) || (typeof d.Show === "function" && !d.Show(t.Values));
                hide ? it.Hide() : it.Show();
                for (const k of ["help", "error"]) {
                    const x = it.Row && it.Row.nextElementSibling;
                    if (x && x.classList.contains("sw-edit-defs-" + k))
                        x.classList.toggle("sw-hide", hide);
                }
            }
            if (t.Editor.UpdateGroups)
                t.Editor.UpdateGroups();
        }

        /**
         * Update the values (no events); keys that are missing get their defaults.
         * @param {object} values The values.
         */
        SetValues(values) {
            const t = this;
            t.Values = Object.assign({}, values || {});
            if (!t.Editor)
                return;
            const vm = t.Editor.Object || t.VM;
            for (const [n, m] of t.Map) {
                const x = m.To(t.Value(m.Def));
                const j = JSON.stringify(x);
                if (j === t.Last[n])
                    continue;
                vm[n] = x;
                t.Last[n] = j;
                const it = t.Editor.MemberMap.get(n);
                if (it && it.UpdateValue)
                    it.UpdateValue(true);
            }
            if (t.Editor.MarkChanged)
                t.Editor.MarkChanged();
            t.UpdateSuffixes();
            t.UpdateVisible();
        }

        /**
         * A value.
         * @param {string} key The key.
         * @returns {*} The value (the default when not set), undefined for unknown keys.
         */
        Get(key) {
            const d = this.DefMap.get(key);
            return d ? this.Value(d) : undefined;
        }

        /**
         * Show / hide rows (a hidden row keeps its value).
         * @param {string|function(object):boolean} match A key or a filter.
         * @param {boolean} visible Visible.
         */
        SetVisible(match, visible) {
            for (const k of this.Keys(match))
                visible ? this.Hidden.delete(k) : this.Hidden.add(k);
            this.UpdateVisible();
        }

        /**
         * Enable / disable rows: a disabled row is dimmed and takes no input (its value still updates with SetValues; its member menu
         * stays, ex: to edit the definition of the row).
         * @param {string|function(object):boolean} match A key or a filter.
         * @param {boolean} enabled Enabled.
         */
        SetEnabled(match, enabled) {
            for (const k of this.Keys(match)) {
                enabled ? this.Disabled.delete(k) : this.Disabled.add(k);
                this.ApplyEnabled(k, enabled);
            }
        }

        ApplyEnabled(key, enabled) {
            for (const it of this.Items(key)) {
                const row = it.Row;
                if (!row)
                    continue;
                row.classList.toggle("sw-disabled", !enabled);
                const v = row.querySelector(":scope > .sw-edit-value");
                if (v)
                    enabled ? v.removeAttribute("inert") : v.setAttribute("inert", "");
            }
        }

        /**
         * A validation message under a value (null / "" clears it).
         * @param {string} key The key.
         * @param {?string} text The message.
         */
        SetError(key, text) {
            text ? this.Errors.set(key, text) : this.Errors.delete(key);
            this.ApplyNote(key, "error", text);
        }

        /**
         * The help line under a value (null / "" hides it).
         * @param {string} key The key.
         * @param {?string} text The help text.
         */
        SetHelp(key, text) {
            text ? this.Helps.set(key, text) : this.Helps.delete(key);
            this.ApplyNote(key, "help", text);
        }

        /** A line after the (last) row of a key: "help" or "error". */
        ApplyNote(key, kind, text) {
            const items = this.Items(key);
            const it = items[items.length - 1];
            if (!it || !it.Row)
                return;
            const cls = "sw-edit-defs-" + kind;
            let n = it.Row.nextElementSibling;
            //  (the help line comes first, the error after it)
            if (n && kind === "error" && n.classList.contains("sw-edit-defs-help"))
                n = n.nextElementSibling;
            let e = n && n.classList.contains(cls) ? n : null;
            if (!text) {
                if (e)
                    e.remove();
                if (kind === "error") {
                    it.Row.classList.remove("sw-edit-haserror");
                    if (it.Focus)
                        it.Focus.removeAttribute("aria-invalid");
                }
                return;
            }
            if (!e) {
                e = el("div." + cls, kind === "error" ? { attrs: { role: "alert" } } : { attrs: { role: "note" } });
                const after = kind === "error" && it.Row.nextElementSibling && it.Row.nextElementSibling.classList.contains("sw-edit-defs-help") ? it.Row.nextElementSibling : it.Row;
                after.after(e);
            }
            e.textContent = text;
            e.classList.toggle("sw-hide", it.Row.classList.contains("sw-hide"));
            if (kind === "error") {
                it.Row.classList.add("sw-edit-haserror");
                if (it.Focus)
                    it.Focus.setAttribute("aria-invalid", "true");
            }
        }
    }

    Defs.Display = display;
    Defs.Decimals = decimalsOf;
    Edit.Defs = Defs;
})();
