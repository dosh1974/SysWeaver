/**
 * @file ui/editors.js - SysWeaver UI library (Sw), part 5 of 7: the property editor.
 *
 * Sw.PropertyEditor edits setting definitions (the shape of the C# SettingDef in EffectWeaver.Common) in the object editor of the Edit
 * service (Sw.Edit, through Sw.Edit.Defs of edit/EditDefs.js, loaded on demand from ../edit/Edit.js): every setting has what every
 * other value of the object editor has (copy / paste, drag and drop, the member menu, undo / redo, the changed marks). There is no
 * second set of controls: a page without the Edit service shows a message instead of the settings.
 * Needs ui/base.js, ui/controls.js. Documentation: ui/README.md.
 */

(() => {
    "use strict";

    const Sw = window.Sw = window.Sw || {};
    const { el } = Sw;

    /**
     * Edits a list of setting definitions (in Sw.Edit).
     * Definitions: { Key, Label, Type: "float" | "int" | "bool" | "enum" | "vec2" | "vec3" | "vec4" | "color" | "color4" | "string",
     *      Default, Min, Max, Step, Log, Unit, Desc (tooltip of the label), Options: [{ Value, Label, Hint }] (enum), Names: [component names] (vectors),
     *      Descs: [component descriptions] (vectors), Group (a heading before the first definition of a group), NoSlider (number boxes only,
     *      for unbounded values), Multiline (strings), Hint (the hint line under the label; default for numbers: the range and unit; "" = none),
     *      Help (a help text under the value), ReadOnly, Map: { Min, Max, Unit, Format, Decimals } (numbers: a normalized value also shown in the
     *      units it stands for: "= 3000 lm"), Format (numbers: "{0} BPM", "{0:1} %"), Scale (numbers: shown and typed × Scale, ex: 0.3 with
     *      Scale 100 and Unit "%" shows as 30 %), Menu (items, or a function(def) returning them: the row's own member menu items), Show(values)
     *      (false hides the row), Css (colors: the value is a css color text), Hdr (colors: allow values above 1), Password (strings: a password box) }.
     * Options: Defs, Values ({ key: value }, missing values show the defaults), OnInput(key, value) (while a slider is dragged), OnChange(key, value)
     *          (committed), Realtime (default true), ResetButtons (accepted: every row with a default has a reset), Hints (default true),
     *          RowMenu(def) -> [Sw.Menu items] (the member menu of every row), ReadOnly, UndoStack, Layout, Tip (see Sw.Edit.Defs).
     * Methods: SetValues(values) (no events), Get(key), SetHelp(key, text), SetEnabled(keyOrFn, enabled), SetVisible(keyOrFn, visible),
     * SetError(key, text). They can be called at once: the editor applies them when it is there. Ready: a promise of this editor, shown.
     */
    class PropertyEditor {
        /**
         * @param {object} [o] Options (see the class description).
         */
        constructor(o) {
            const t = this;
            o = o || {};
            t.O = o;
            t.E = el("div.sw-props");
            t.Values = Object.assign({}, o.Values || {});
            t.DefMap = new Map((o.Defs || []).map(d => [d.Key, d]));
            t.Queue = [];
            t.Ready = PropertyEditor.Load().then(() => {
                t.Impl = new Sw.Edit.Defs(Object.assign({}, o, {
                    Host: t.E, Values: t.Values,
                    OnInput: (k, v) => {
                        t.Values[k] = v;
                        if (o.OnInput)
                            o.OnInput(k, v);
                    },
                    OnChange: (k, v) => {
                        t.Values[k] = v;
                        if (o.OnChange)
                            o.OnChange(k, v);
                    },
                }));
                const q = t.Queue;
                t.Queue = null;
                for (const f of q)
                    f(t.Impl);
                return t.Impl.Ready;
            }).then(() => t, e => {
                console.error("Sw.PropertyEditor: the object editor (edit/Edit.js) could not be loaded: " + (e && e.message ? e.message : e));
                t.E.replaceChildren(el("p.sw-muted", { text: _TF("The settings can't be shown: the editor could not be loaded.", "Text shown instead of a list of settings when the object editor could not be loaded") }));
                return t;
            });
        }

        /**
         * Load the object editor (Sw.Edit and Sw.Edit.Defs) once.
         * @returns {Promise<void>}
         */
        static Load() {
            if (PropertyEditor.Loading)
                return PropertyEditor.Loading;
            const init = () => {
                if (!Sw.Edit)
                    throw new Error("Sw.Edit is missing (is the Edit service there?)");
                return Promise.resolve(Sw.Edit.Init()).then(() => {
                    if (!Sw.Edit.Defs)
                        throw new Error("Sw.Edit.Defs is missing (edit/EditDefs.js)");
                });
            };
            PropertyEditor.Loading = Sw.Edit ? init() : Sw.Net.IncludeJs(null, "../edit/Edit.js").then(r => {
                if (r && r.error)
                    throw new Error(r.error);
                return init();
            });
            //  (a failed load can be tried again by the next editor)
            PropertyEditor.Loading.catch(() => PropertyEditor.Loading = null);
            return PropertyEditor.Loading;
        }

        /** Call f(impl) now, or when the editor is there. */
        Do(f) {
            if (this.Impl)
                f(this.Impl);
            else if (this.Queue)
                this.Queue.push(f);
        }

        /**
         * The display text of a number: Format, a template ("{0} BPM", "{0:1} %" = 1 decimal, "{0:0}" = whole numbers), else the value (3
         * significant digits) and the Unit.
         * @param {{Format: string, Unit: string}} spec The definition (or a Map).
         * @param {number} v The value.
         * @param {number} [decimals] The decimals (default: 3 significant digits).
         * @returns {string} The text.
         */
        static Display(spec, v, decimals) {
            const f = spec && spec.Format;
            const num = x => typeof decimals === "number" && decimals >= 0
                ? Number(x).toFixed(Math.min(6, decimals))
                : String(+Number(x).toPrecision(3));
            if (f && f.indexOf("{0") >= 0)
                return f.replace(/\{0(?::(\d+))?\}/g, (_, dec) => dec !== undefined ? Number(v).toFixed(+dec) : num(v));
            return num(v) + (spec && spec.Unit ? " " + spec.Unit : "");
        }

        /**
         * The decimals of numbers as written (0.25 -> 2, 1000 -> 0).
         * @param {...number} values The numbers.
         * @returns {number} The most decimals of them.
         */
        static Decimals(...values) {
            let d = 0;
            for (const v of values) {
                const s = String(+Number(v).toPrecision(10));
                const i = s.indexOf(".");
                if (i >= 0 && !/e/i.test(s))
                    d = Math.max(d, s.length - i - 1);
            }
            return d;
        }

        /**
         * A value as shown (definition option Scale, default 1: 0.3 with Scale 100 shows as 30). Arrays scale per component.
         * @param {object} d The definition.
         * @param {*} v The value.
         * @returns {*} The shown value.
         */
        static Scaled(d, v) {
            const s = d && typeof d.Scale === "number" && d.Scale ? d.Scale : 1;
            if (s === 1 || v === null || v === undefined)
                return v;
            if (Array.isArray(v))
                return v.map(x => PropertyEditor.Scaled(d, x));
            return typeof v === "number" ? +(v * s).toPrecision(12) : v;
        }

        /**
         * A shown value back to the value (see Scaled).
         * @param {object} d The definition.
         * @param {*} v The shown value.
         * @returns {*} The value.
         */
        static Unscaled(d, v) {
            const s = d && typeof d.Scale === "number" && d.Scale ? d.Scale : 1;
            if (s === 1 || typeof v !== "number")
                return v;
            return +(v / s).toPrecision(12);
        }

        /**
         * The default hint line of a definition: numbers "min to max unit" (or the unit alone), else "".
         * @param {object} d The definition.
         * @returns {string} The hint.
         */
        static Hint(d) {
            if (d.Hint !== undefined && d.Hint !== null)
                return String(d.Hint);
            const num = !d.Type || d.Type === "float" || d.Type === "int";
            const unit = d.Unit ? " " + d.Unit : "";
            if (num && d.Min !== undefined && d.Max !== undefined && !d.NoSlider)
                return _T("{0} to {1}", PropertyEditor.Scaled(d, d.Min), PropertyEditor.Scaled(d, d.Max), "Range in the hint line of a member, ex: 1 to 500.{0} is the minimum.{1} the maximum") + unit;
            return unit.trim();
        }

        /**
         * The display text of a value (summaries, read only texts).
         * @param {object} d The definition.
         * @param {*} x The value.
         * @returns {string} The text.
         */
        static Text(d, x) {
            if (x === null || x === undefined)
                return "null";
            if (d.Type === "bool")
                return x ? _TF("Yes", "Read only boolean value shown as text: true") : _TF("No", "Read only boolean value shown as text: false");
            if (d.Type === "enum") {
                const o = (d.Options || []).find(p => p.Value === x);
                return o ? (o.Label ?? String(x)) : String(x);
            }
            x = PropertyEditor.Scaled(d, x);
            if (Array.isArray(x))
                return x.map(v => typeof v === "number" ? +v.toFixed(4) : v).join(", ");
            if (typeof x === "number")
                return String(+x.toFixed(6)) + (d.Unit ? " " + d.Unit : "");
            return typeof x === "object" ? JSON.stringify(x) : String(x);
        }

        /**
         * A value.
         * @param {string} key The key.
         * @returns {*} The value (the default when not set), undefined for unknown keys.
         */
        Get(key) {
            const d = this.DefMap.get(key);
            if (!d)
                return undefined;
            const v = this.Values[key];
            return v === undefined || v === null ? d.Default : v;
        }

        /**
         * Update the values (no events), keys that are missing get their defaults.
         * @param {object} values The values.
         */
        SetValues(values) {
            this.Values = Object.assign({}, values || {});
            const v = this.Values;
            this.Do(i => i.SetValues(v));
        }

        /**
         * Enable / disable rows: match = a key, or a function(def) returning true for the rows to change. Disabled rows are dimmed and
         * don't take input (their values still update with SetValues; the member menu stays).
         * @param {string|function(object):boolean} match A key or a filter.
         * @param {boolean} enabled Enabled.
         */
        SetEnabled(match, enabled) {
            this.Do(i => i.SetEnabled(match, enabled));
        }

        /**
         * Show / hide rows: match = a key, or a function(def) returning true for the rows to change. A hidden row keeps its value.
         * @param {string|function(object):boolean} match A key or a filter.
         * @param {boolean} visible Visible.
         */
        SetVisible(match, visible) {
            this.Do(i => i.SetVisible(match, visible));
        }

        /**
         * Show (or clear) a validation message under a value.
         * @param {string} key The key.
         * @param {?string} text The message (null / "" clears it).
         */
        SetError(key, text) {
            this.Do(i => i.SetError(key, text));
        }

        /**
         * Change the help text under a value (null / "" hides it).
         * @param {string} key The key.
         * @param {?string} text The help text.
         */
        SetHelp(key, text) {
            this.Do(i => i.SetHelp(key, text));
        }
    }

    Sw.PropertyEditor = PropertyEditor;
})();
