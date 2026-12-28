/**
 * @file ui/layout.js - SysWeaver UI library (Sw), part 4 of 7: layout components.
 *
 * Tabs (tab strip + bodies), Split (two resizable panes), Pager (a strip of items moved by pages / swipes), PageHeader (title,
 * description, status, actions; Design v2 page anatomy), EmptyState (empty / error state of a region),
 * Columns (responsive columns that wrap to fewer columns on narrow screens) and Tree (an ARIA tree to browse, filter and choose from; Tree.Pick:
 * the tree in a dialog with search and group chips).
 * Needs ui/base.js and ui/controls.js. Documentation: ui/README.md.
 */

(() => {
    "use strict";

    const Sw = window.Sw = window.Sw || {};
    const { el, clamp, Icon } = Sw;

    /** A text option (a type name, not a label). */
    const Str = "string";

    /**
     * The option schemas of the layout parts (DevMode checks through the one registry, Sw.Work.RegisterOptions: every public api
     * that takes options checks them, a typo is never silently ignored).
     */
    const LayoutSchema = {
        Tabs: {
            Class: Str, Closable: "boolean", OnSelect: "function", OnLeave: "function", OnClose: "function", OnAdd: "function", AddTitle: Str, Small: "boolean",
            Label: Str, Fill: "boolean",
        },
        "Tabs tab": { Id: "any", Title: Str, Icon: "any", Tip: Str, Content: "any", Closable: "boolean", Data: "any", Select: "boolean", End: "boolean" },
        Split: { A: "any", B: "any", Vertical: "boolean", Size: "number", Min: "number", Key: Str, Label: Str, OnResize: "function" },
        Pager: { OnChange: "function", Swipe: "boolean" },
        Columns: { MinWidth: "number", Gap: "string|number", Max: "number", Class: Str, Content: "any" },
        PageHeader: {
            Title: Str, Description: Str, Status: "any", Actions: "any", Compact: "boolean", Level: "number", Class: Str,
            MenuTitle: "boolean|string", Overflow: "boolean",
        },
        EmptyState: { Icon: "any", Title: Str, Text: Str, Actions: "any", Error: "boolean", Class: Str },
        Tree: {
            Items: "array", Value: "any", Key: Str, OneBranch: "boolean", Counts: "boolean", CurrentText: "string|boolean", Label: Str,
            MaxMatches: "number", ChooseBranches: "boolean", OnSelect: "function", OnStatus: "function", Class: Str,
        },
        "Tree item": { Text: Str, Value: "any", Icon: "any", Hint: Str, Title: Str, Keywords: Str, Picture: Str, Class: Str, Children: "array", Data: "any" },
        "Tree.Pick": {
            Title: Str, Items: "array", Value: "any", Key: Str, Label: Str, Placeholder: Str, Groups: "boolean", OneBranch: "boolean",
            Counts: "boolean", CurrentText: "string|boolean", MaxMatches: "number", Id: Str, View: Str, Status: "function",
        },
        TreeSelect: {
            Items: "array", ChooseBranches: "boolean", DialogTitle: Str, Key: Str, Id: Str, SearchPlaceholder: Str, SearchLabel: Str, Groups: "boolean",
            OneBranch: "boolean", Counts: "boolean", Status: "function", MaxMatches: "number",
            Label: Str, AriaLabel: Str, Title: Str, Hint: Str, Value: "any", Placeholder: Str, Small: "boolean", Width: Str,
            Required: "boolean|string", Validate: "function", Disabled: "boolean|string", Dirty: "boolean|string", OnChange: "function", Messages: "array",
        },
    };
    /** Check the options of a layout part (DevMode; nothing in production): checkOpts("Tabs", o). */
    const checkOpts = Sw.Work.OptionSet(LayoutSchema);

    // ------------------------------------------------------------------ tabs

    /**
     * Tabs: a strip of tab headers and a body showing the content of the selected tab (the others are hidden, not removed, so they keep their state).
     * Options: Class, Closable (default for the tabs), OnSelect(tab, previous), OnLeave(tab, next) (asked before the user leaves the selected tab
     *          for another: return false / a promise of false to stay, ex: after a "save, discard or cancel" question), OnClose(tab) (return false /
     *          a promise of false to keep it),
     *          OnAdd() (shows a "+" button), AddTitle, Small (compact headers), Label (aria label of the tab list), Fill (tab contents fill the body:
     *          position absolute, default true; false = the body grows with the content).
     * Tab options (Add): { Id, Title, Icon, Tip (tooltip), Content (element), Closable, Data (anything), Select (false: don't select it even if it's the first) }.
     * Methods: Add(tab) (returns the tab: { Id, Head, Content, Data, SetTitle(text), SetTip(text), SetDirty(bool), SetBadge(text, kind) }),
     *          Select(idOrTab) (at once, OnLeave is not asked), Request(idOrTab) (asks OnLeave first, as a click does), Close(idOrTab) (asks OnClose), Remove(idOrTab) (no questions), Get(id), All() (in order), Next(dir), Active,
     *          Tools (append buttons right of the headers).
     * Keyboard (tab headers, roving focus): Left / Right / Home / End move and select, Delete closes a closable tab. Middle click closes a tab.
     * Ctrl+Tab / Ctrl+Shift+Tab are left to the page (call Next(dir)).
     */
    class Tabs {
        /**
         * @param {object} [o] Options (see the class description).
         */
        constructor(o) {
            checkOpts("Tabs", o);
            const t = this;
            o = o || {};
            t.O = o;
            t.Items = [];
            t.Active = null;
            t.Strip = el("div.sw-tabs-strip", { attrs: { role: "tablist", "aria-label": o.Label || null } });
            t.Tools = el("div.sw-tabs-tools");
            if (o.OnAdd)
                t.Tools.append(new Sw.Button({ Icon: "plus", Title: o.AddTitle || _TF("Add", "Tool tip of the button that adds a new tab"), Kind: "ghost", Small: true, OnClick: () => o.OnAdd() }).E);
            t.Head = el("div.sw-tabs-head", null, t.Strip, t.Tools);
            t.Body = el("div.sw-tabs-body");
            t.E = el("div.sw-tabs", { class: (o.Class || "") + (o.Small ? " sw-tabs-small" : "") + (o.Fill === false ? " sw-tabs-flow" : "") }, t.Head, t.Body);
            //  Vertical wheel scrolls the strip sideways
            t.Strip.addEventListener("wheel", e => {
                if (Math.abs(e.deltaY) > Math.abs(e.deltaX) && t.Strip.scrollWidth > t.Strip.clientWidth) {
                    t.Strip.scrollLeft += e.deltaY;
                    e.preventDefault();
                }
            }, { passive: false });
            t.Strip.addEventListener("keydown", e => {
                const i = t.Items.findIndex(x => x.Head === document.activeElement);
                if (i < 0)
                    return;
                let n = -1;
                switch (e.key) {
                    case "ArrowRight": n = (i + 1) % t.Items.length; break;
                    case "ArrowLeft": n = (i - 1 + t.Items.length) % t.Items.length; break;
                    case "Home": n = 0; break;
                    case "End": n = t.Items.length - 1; break;
                    case "Delete":
                        if (t.Items[i].Closable) {
                            e.preventDefault();
                            t.Close(t.Items[i]);
                        }
                        return;
                    default: return;
                }
                e.preventDefault();
                const tab = t.Items[n];
                t.Request(tab).then(r => r && r.Head.focus());
            });
        }

        /**
         * Find a tab.
         * @param {string|object} x An id or a tab.
         * @returns {object|null} The tab.
         */
        Find(x) {
            return typeof x === "object" && x ? x : this.Items.find(i => i.Id === x) || null;
        }

        /**
         * Get a tab by id.
         * @param {string} id The id.
         * @returns {object|null} The tab.
         */
        Get(id) {
            return this.Find(id);
        }

        /**
         * All tabs in order.
         * @returns {object[]} The tabs.
         */
        All() {
            return this.Items.slice();
        }

        /**
         * Add a tab.
         * @param {object} opts Tab options (see the class description).
         * @returns {object} The tab.
         */
        Add(opts) {
            const t = this;
            checkOpts("Tabs tab", opts);
            const id = opts.Id ?? Sw.Uid("tab");
            const tab = { Id: id, Data: opts.Data, Content: opts.Content || el("div") };
            const closable = !!(opts.Closable ?? t.O.Closable);
            tab.Closable = closable;
            const headId = Sw.Uid("sw-tab");
            const panelId = Sw.Uid("sw-panel");
            const label = el("span.sw-tab-label");
            const dirty = el("span.sw-tab-dirty", { text: "●", title: _TF("Modified", "Tool tip of the dot on a tab with unsaved changes") });
            const badge = el("span.sw-tab-badge");
            badge.hidden = true;
            dirty.hidden = true;
            tab.Head = el("div.sw-tab", { id: headId, tabIndex: -1, attrs: { role: "tab", "aria-selected": "false", "aria-controls": panelId } },
                opts.Icon ? Icon(opts.Icon) : null, label, badge, dirty);
            if (closable) {
                const x = el("button.sw-tab-close", { type: "button", tabIndex: -1, title: _TF("Close", "Tool tip of the button that closes a tab"), attrs: { "aria-label": _TF("Close", "Tool tip of the button that closes a tab") } }, Icon("close"));
                x.addEventListener("click", e => {
                    e.stopPropagation();
                    t.Close(tab);
                });
                tab.Head.append(x);
            }
            tab.SetTitle = text => {
                tab.Title = text;
                label.textContent = text;
            };
            tab.SetTip = text => tab.Head.title = text || "";
            tab.SetDirty = d => {
                tab.Dirty = !!d;
                dirty.hidden = !d;
                tab.Head.classList.toggle("sw-tab-modified", !!d);
            };
            tab.SetBadge = (text, kind) => {
                badge.hidden = !text;
                badge.textContent = text || "";
                badge.className = "sw-tab-badge" + (kind ? " sw-" + kind : "");
            };
            tab.SetTitle(opts.Title || "");
            tab.SetTip(opts.Tip);
            tab.Head.addEventListener("pointerdown", e => {
                if (e.button === 1)
                    e.preventDefault();
            });
            tab.Head.addEventListener("click", () => t.Request(tab));
            tab.Head.addEventListener("auxclick", e => {
                if (e.button === 1 && closable)
                    t.Close(tab);
            });
            tab.Head.addEventListener("keydown", e => {
                if (e.key === "Enter" || e.key === " ") {
                    e.preventDefault();
                    t.Request(tab);
                }
            });
            tab.Content.classList.add("sw-tab-content");
            tab.Content.id = tab.Content.id || panelId;
            tab.Head.setAttribute("aria-controls", tab.Content.id);
            tab.Content.setAttribute("role", "tabpanel");
            tab.Content.setAttribute("aria-labelledby", headId);
            tab.Content.hidden = true;
            //  End tabs (option End: panels that are not about the current document) sit at the right of the strip, the others before them
            const firstEnd = opts.End ? null : t.Strip.querySelector(".sw-tab-end");
            const at = firstEnd ? t.Items.findIndex(i => i.Head === firstEnd) : -1;
            t.Items.splice(at < 0 ? t.Items.length : at, 0, tab);
            if (opts.End)
                tab.Head.classList.add("sw-tab-end");
            t.Strip.insertBefore(tab.Head, firstEnd);
            t.Body.append(tab.Content);
            if (!t.Active && opts.Select !== false)
                t.Select(tab);
            else if (!t.Active && t.Items.length === 1)
                tab.Head.tabIndex = 0;
            return tab;
        }

        /**
         * Select a tab.
         * @param {string|object} x An id or a tab.
         * @returns {object|null} The tab.
         */
        Select(x) {
            const t = this;
            const tab = t.Find(x);
            if (!tab || tab === t.Active)
                return tab;
            const prev = t.Active;
            if (prev) {
                prev.Head.classList.remove("sw-active");
                prev.Head.setAttribute("aria-selected", "false");
                prev.Head.tabIndex = -1;
                prev.Content.hidden = true;
            }
            t.Items.forEach(i => i.Head.tabIndex = -1);
            t.Active = tab;
            tab.Head.classList.add("sw-active");
            tab.Head.setAttribute("aria-selected", "true");
            tab.Head.tabIndex = 0;
            tab.Content.hidden = false;
            tab.Head.scrollIntoView({ block: "nearest", inline: "nearest" });
            t.O.OnSelect && t.O.OnSelect(tab, prev);
            return tab;
        }

        /**
         * Select a tab as the user does: OnLeave is asked first (it may keep the selected tab).
         * @param {string|object} x An id or a tab.
         * @returns {Promise<object|null>} The selected tab afterwards (the old one when OnLeave said no).
         */
        async Request(x) {
            const t = this;
            const tab = t.Find(x);
            if (!tab || tab === t.Active)
                return t.Active;
            const prev = t.Active;
            if (prev && t.O.OnLeave && (await t.O.OnLeave(prev, tab)) === false)
                return t.Active;
            //  (the tab may have been removed or another selected while the question was open)
            if (t.Active !== prev || !t.Items.includes(tab))
                return t.Active;
            return t.Select(tab);
        }

        /**
         * Select the next (dir 1) / previous (dir -1) tab.
         * @param {number} dir Direction.
         */
        Next(dir) {
            const t = this;
            if (t.Items.length < 2)
                return;
            const i = t.Items.indexOf(t.Active);
            t.Select(t.Items[(i + (dir < 0 ? t.Items.length - 1 : 1)) % t.Items.length]);
        }

        /**
         * Close a tab (asks OnClose).
         * @param {string|object} x An id or a tab.
         * @returns {Promise<boolean>} True if closed.
         */
        async Close(x) {
            const t = this;
            const tab = t.Find(x);
            if (!tab)
                return false;
            if (t.O.OnClose && (await t.O.OnClose(tab)) === false)
                return false;
            const hadFocus = tab.Head.contains(document.activeElement);
            t.Remove(tab);
            if (hadFocus && t.Active)
                t.Active.Head.focus();
            return true;
        }

        /**
         * Remove a tab (no questions).
         * @param {string|object} x An id or a tab.
         */
        Remove(x) {
            const t = this;
            const tab = t.Find(x);
            if (!tab)
                return;
            const i = t.Items.indexOf(tab);
            if (i < 0)
                return;
            t.Items.splice(i, 1);
            tab.Head.remove();
            tab.Content.remove();
            if (t.Active === tab) {
                t.Active = null;
                const next = t.Items[Math.min(i, t.Items.length - 1)];
                if (next)
                    t.Select(next);
                else
                    t.O.OnSelect && t.O.OnSelect(null, tab);
            }
        }
    }

    // ------------------------------------------------------------------ split

    /**
     * Two panes with a draggable bar between them.
     * Options: A, B (elements), Vertical (true: A above B, else A left of B), Size (fraction of A, default 0.5), Min (px, default 80),
     *          Key (local storage key to remember the size), Label (aria label of the bar), OnResize(fraction).
     * Methods: SetSize(fraction), Collapse(null | "A" | "B") (hide a pane, the other one takes all the space), SetVertical(bool) (switch
     * the direction, ex: side by side on a desktop, stacked on a phone; the size is kept).
     * Double click (or double tap) on the bar resets the size. Keyboard on the bar: arrows move it (Shift = bigger steps), Home / End = minimum / maximum,
     * Enter resets. The panes are flex columns, give their child flex: 1.
     */
    class Split {
        /**
         * @param {object} [o] Options (see the class description).
         */
        constructor(o) {
            checkOpts("Split", o);
            const t = this;
            o = o || {};
            t.O = o;
            t.Default = o.Size ?? 0.5;
            t.Size = t.Default;
            if (o.Key) {
                try {
                    const v = parseFloat(localStorage.getItem(o.Key));
                    if (v > 0 && v < 1)
                        t.Size = v;
                }
                catch {
                }
            }
            t.A = el("div.sw-split-pane.sw-split-a", null, o.A || null);
            t.B = el("div.sw-split-pane.sw-split-b", null, o.B || null);
            t.Bar = el("div.sw-split-bar", {
                tabIndex: 0,
                attrs: { role: "separator", "aria-orientation": o.Vertical ? "horizontal" : "vertical", "aria-valuemin": "0", "aria-valuemax": "100", "aria-label": o.Label || _TF("Resize", "Accessible name of the bar between two resizable panes") },
            });
            t.E = el("div.sw-split" + (o.Vertical ? ".sw-split-v" : ".sw-split-h"), null, t.A, t.Bar, t.B);
            t.Collapsed = null;
            t.Apply();
            let drag = null;
            let lastTap = 0;
            Sw.Drag(t.Bar, {
                Threshold: 0,
                OnStart: e => {
                    e.preventDefault();
                    drag = { R: t.E.getBoundingClientRect() };
                    t.E.classList.add("sw-split-dragging");
                    const now = performance.now();
                    if (now - lastTap < 320) {
                        t.SetSize(t.Default);
                        t.Store();
                        drag = null;
                        return false;
                    }
                    lastTap = now;
                },
                OnMove: e => {
                    if (!drag)
                        return;
                    const r = drag.R;
                    const total = o.Vertical ? r.height : r.width;
                    const pos = o.Vertical ? e.clientY - r.top : e.clientX - r.left;
                    const min = Math.min(o.Min ?? 80, total / 2);
                    t.SetSize(clamp(pos, min, total - min) / total);
                },
                OnEnd: () => {
                    drag = null;
                    t.E.classList.remove("sw-split-dragging");
                    t.Store();
                },
                OnTap: () => t.E.classList.remove("sw-split-dragging"),
            });
            t.Bar.addEventListener("keydown", e => {
                const step = e.shiftKey ? 0.1 : 0.02;
                const dec = o.Vertical ? "ArrowUp" : "ArrowLeft";
                const inc = o.Vertical ? "ArrowDown" : "ArrowRight";
                switch (e.key) {
                    case dec: t.SetSize(t.Size - step); break;
                    case inc: t.SetSize(t.Size + step); break;
                    case "Home": t.SetSize(0.05); break;
                    case "End": t.SetSize(0.95); break;
                    case "Enter": t.SetSize(t.Default); break;
                    default: return;
                }
                e.preventDefault();
                t.Store();
            });
        }

        /** Remember the size (if Key is set). */
        Store() {
            if (!this.O.Key)
                return;
            try {
                localStorage.setItem(this.O.Key, String(this.Size));
            }
            catch {
            }
        }

        /** Apply the size / collapsed state to the panes. */
        Apply() {
            const t = this;
            const c = t.Collapsed;
            t.A.hidden = c === "A";
            t.B.hidden = c === "B";
            t.Bar.hidden = !!c;
            t.A.style.flex = c ? "1 1 0" : (t.Size * 100) + " 1 0";
            t.B.style.flex = c ? "1 1 0" : ((1 - t.Size) * 100) + " 1 0";
            t.Bar.setAttribute("aria-valuenow", String(Math.round(t.Size * 100)));
        }

        /**
         * Set the size of pane A.
         * @param {number} f Fraction 0..1 (clamped to 0.02..0.98).
         */
        SetSize(f) {
            this.Size = clamp(f, 0.02, 0.98);
            this.Apply();
            this.O.OnResize && this.O.OnResize(this.Size);
        }

        /**
         * Collapse (hide) a pane.
         * @param {null|"A"|"B"} pane The pane to hide, null shows both.
         */
        Collapse(pane) {
            this.Collapsed = pane === "A" || pane === "B" ? pane : null;
            this.Apply();
            this.O.OnResize && this.O.OnResize(this.Size);
        }

        /**
         * Switch the direction of the split (the size fraction is kept; dragging and the arrow keys follow the new direction).
         * @param {boolean} vertical True: A above B, false: A left of B.
         */
        SetVertical(vertical) {
            const t = this;
            vertical = !!vertical;
            if (!!t.O.Vertical === vertical)
                return;
            //  (O is read by the drag and key handlers, so they follow)
            t.O.Vertical = vertical;
            t.E.classList.toggle("sw-split-v", vertical);
            t.E.classList.toggle("sw-split-h", !vertical);
            t.Bar.setAttribute("aria-orientation", vertical ? "horizontal" : "vertical");
            t.O.OnResize && t.O.OnResize(t.Size);
        }
    }

    // ------------------------------------------------------------------ pager

    /**
     * A horizontal strip of items that is scrolled by pages (no scroll bar): Next() / Prev() move one page (smoothly),
     * swiping (touch / pen drag) moves too, and the keyboard focus (Tab into a hidden item) reveals the item.
     * Items are the children of .Content and should have the same width.
     * The offset is always a whole number of items (the stride = item width + gap), so several pagers with the same item size
     * stay aligned (the last page may end with empty space).
     * Options: OnChange(pager) (page / page count changed, update your buttons with CanPrev() / CanNext()), Swipe (default true).
     * Methods: Next(), Prev(), CanPrev(), CanNext(), Reveal(item), Go(offset, animate), CancelSwipe().
     */
    class Pager {
        /**
         * @param {object} [o] Options (see the class description).
         */
        constructor(o) {
            checkOpts("Pager", o);
            const t = this;
            o = o || {};
            t.O = o;
            t.Content = el("div.sw-pager-content");
            t.E = el("div.sw-pager", null, t.Content);
            t.Offset = 0;
            t.Last = "";
            const ro = new ResizeObserver(() => t.Clamp());
            ro.observe(t.E);
            ro.observe(t.Content);
            if (o.Swipe !== false)
                t.BindSwipe();
            //  Keyboard focus on a hidden item: page to it
            t.Content.addEventListener("focusin", e => {
                const item = Array.from(t.Content.children).find(c => c.contains(e.target));
                if (item) {
                    t.E.scrollLeft = 0;
                    t.Reveal(item);
                }
            });
        }

        /**
         * The visible width.
         * @returns {number} px.
         */
        Viewport() {
            return this.E.clientWidth;
        }

        /**
         * Item width + gap (the width of the first item), 0 if empty.
         * @returns {number} px.
         */
        Stride() {
            const first = this.Content.firstElementChild;
            if (!first)
                return 0;
            const gap = parseFloat(getComputedStyle(this.Content).columnGap) || 0;
            return first.offsetWidth + gap;
        }

        /**
         * The largest offset: whole items, the last item fully visible.
         * @returns {number} px.
         */
        MaxOffset() {
            const t = this;
            const over = t.Content.scrollWidth - t.Viewport();
            if (over <= 0)
                return 0;
            const s = t.Stride();
            return s > 0 ? Math.ceil(over / s - 0.01) * s : over;
        }

        /**
         * Page step: the items that fit in the viewport (at least one).
         * @returns {number} px.
         */
        PageStep() {
            const t = this;
            const s = t.Stride();
            if (s <= 0)
                return t.Viewport();
            const pad = parseFloat(getComputedStyle(t.Content).paddingLeft) || 0;
            return Math.max(1, Math.floor((t.Viewport() - pad) / s + 0.01)) * s;
        }

        /**
         * Move to an offset (snapped to whole items).
         * @param {number} offset px.
         * @param {boolean} [animate] False: jump without the transition.
         */
        Go(offset, animate) {
            const t = this;
            const s = t.Stride();
            if (s > 0)
                offset = Math.round(offset / s) * s;
            t.Offset = clamp(offset, 0, t.MaxOffset());
            if (animate === false)
                t.Content.style.transition = "none";
            t.Content.style.transform = "translateX(" + (-t.Offset) + "px)";
            if (animate === false) {
                void t.Content.offsetWidth;
                t.Content.style.transition = "";
            }
            t.Notify();
        }

        /** Move one page forward. */
        Next() {
            this.Go(this.Offset + this.PageStep());
        }

        /** Move one page back. */
        Prev() {
            this.Go(this.Offset - this.PageStep());
        }

        /**
         * Test if there is a previous page.
         * @returns {boolean} True if possible.
         */
        CanPrev() {
            return this.Offset > 1;
        }

        /**
         * Test if there is a next page.
         * @returns {boolean} True if possible.
         */
        CanNext() {
            return this.Offset < this.MaxOffset() - 1;
        }

        /**
         * Make sure an item is visible (moves by whole pages).
         * @param {HTMLElement} item The item.
         * @param {boolean} [animate] False: jump.
         */
        Reveal(item, animate) {
            const t = this;
            if (!item)
                return;
            const l = item.offsetLeft, r = l + item.offsetWidth;
            const vw = t.Viewport();
            if (l >= t.Offset && r <= t.Offset + vw)
                return;
            const step = t.PageStep();
            let off = t.Offset;
            while (r > off + vw && off < t.MaxOffset())
                off += step;
            while (l < off && off > 0)
                off -= step;
            t.Go(off, animate);
        }

        /** Keep the offset valid (resized, items added / removed). */
        Clamp() {
            const t = this;
            const s = t.Stride();
            const max = t.MaxOffset();
            if (t.Offset > max || (s > 0 && Math.abs(t.Offset / s - Math.round(t.Offset / s)) > 0.01))
                t.Go(Math.min(t.Offset, max), false);
            else
                t.Notify();
        }

        /** Call OnChange when CanPrev / CanNext changed. */
        Notify() {
            const t = this;
            const s = t.CanPrev() + "," + t.CanNext();
            if (s !== t.Last) {
                t.Last = s;
                t.O.OnChange && t.O.OnChange(t);
            }
        }

        /** Stop a touch swipe that hasn't started yet (another gesture, e.g. dragging an item, takes over). */
        CancelSwipe() {
            this.CancelSwipeFn && this.CancelSwipeFn();
        }

        /** Set up touch / pen swiping. */
        BindSwipe() {
            const t = this;
            let drag = null;
            t.CancelSwipeFn = () => {
                if (drag && !drag.Active)
                    drag = null;
            };
            t.E.addEventListener("pointerdown", e => {
                if (e.pointerType === "mouse" || drag)
                    return;
                drag = { Id: e.pointerId, X: e.clientX, Y: e.clientY, Off: t.Offset, Active: false };
            });
            t.E.addEventListener("pointermove", e => {
                if (!drag || e.pointerId !== drag.Id)
                    return;
                const dx = e.clientX - drag.X;
                if (!drag.Active) {
                    if (Math.abs(dx) < 14 || Math.abs(dx) < Math.abs(e.clientY - drag.Y))
                        return;
                    drag.Active = true;
                    try {
                        t.E.setPointerCapture(e.pointerId);
                    }
                    catch {
                    }
                    t.E.classList.add("sw-dragging");
                }
                const max = t.MaxOffset();
                let off = drag.Off - dx;
                //  Rubber band at the ends
                if (off < 0)
                    off *= 0.3;
                else if (off > max)
                    off = max + (off - max) * 0.3;
                t.Content.style.transform = "translateX(" + (-off) + "px)";
            });
            const end = e => {
                if (!drag || e.pointerId !== drag.Id)
                    return;
                const d = drag;
                drag = null;
                if (!d.Active)
                    return;
                t.E.classList.remove("sw-dragging");
                //  The click after a swipe is not a tap
                const block = ev => {
                    ev.stopPropagation();
                    ev.preventDefault();
                };
                t.E.addEventListener("click", block, { capture: true, once: true });
                setTimeout(() => t.E.removeEventListener("click", block, { capture: true }), 50);
                const dx = e.clientX - d.X;
                const step = t.PageStep();
                if (Math.abs(dx) > 40)
                    t.Go(d.Off + (dx < 0 ? step : -step));
                else
                    t.Go(d.Off);
            };
            t.E.addEventListener("pointerup", end);
            t.E.addEventListener("pointercancel", end);
        }
    }

    // ------------------------------------------------------------------ responsive columns

    /**
     * Responsive columns: as many columns of at least MinWidth as fit (css grid auto-fit), one column on narrow screens.
     * Options: MinWidth (px, default 320), Gap (css length, default var(--sw-gap) * 2), Max (maximum number of columns), Class, Content (elements / components).
     * Methods: Add(...items) (elements or components with .E).
     */
    class Columns {
        /**
         * @param {object} [o] Options (see the class description).
         */
        constructor(o) {
            o = o || {};
            checkOpts("Columns", o);
            this.E = el("div.sw-columns", { class: o.Class || null });
            const s = this.E.style;
            s.setProperty("--sw-col-min", (o.MinWidth ?? 320) + "px");
            if (o.Gap)
                s.setProperty("--sw-col-gap", o.Gap);
            if (o.Max)
                s.setProperty("--sw-col-max", String(o.Max));
            if (o.Content)
                this.Add(...o.Content);
        }

        /**
         * Add items.
         * @param {...(Node|{E: Node})} items Elements or components.
         * @returns {Columns} This.
         */
        Add(...items) {
            for (const x of items)
                if (x)
                    this.E.append(x.E ? x.E : x);
            return this;
        }
    }

    // ------------------------------------------------------------------ page header

    /**
     * Turn a list of elements / components / texts into nodes (components contribute their E).
     * @param {Array<*>|*} items Items (null / false are skipped).
     * @returns {Node[]} The nodes.
     */
    function nodes(items) {
        return (Array.isArray(items) ? items : [items]).filter(x => x !== null && x !== undefined && x !== false)
            .map(x => x.E ? x.E : (Sw.IsNode(x) ? x : document.createTextNode(String(x))));
    }

    /**
     * Make a status badge from a status option.
     * @param {string|{Text:string, Kind:string, Dot:boolean, Title:string}|Node|{E:Node}} s The status.
     * @returns {Node|null} The badge.
     */
    function statusBadge(s) {
        if (!s)
            return null;
        if (Sw.IsNode(s))
            return s;
        if (s.E)
            return s.E;
        const o = typeof s === "string" ? { Text: s } : s;
        const b = Sw.Badge ? Sw.Badge(o.Text, o.Kind, o.Title) : el("span.sw-badge", { text: o.Text });
        if (o.Dot)
            b.classList.add("sw-dot");
        return b;
    }

    /**
     * Page header (Design v2 page anatomy): the page title (h1, the heading font), a one line description, an optional status badge
     * and the page actions on the right (secondary buttons, at most one primary, destructive ones as danger outline, an overflow menu).
     * Put it first in the page container (sw-page-dash / -form / -read; on fill pages use Compact: smaller, hidden on phones where the
     * shell's top bar shows the title).
     * Options: Title, Description, Status (a text, {Text, Kind ("ok" | "error" | "warning" | "accent" | "info"), Dot, Title}, or an element),
     *          Actions (buttons / elements / components), Compact, Level (heading level, default 1), Class,
     *          MenuTitle (default true: inside the app shell a level 1 header of a page that is a main menu item shows the item's name,
     *          Sw.MenuTitle (ui/page.js), and the document title follows, so the h1, the breadcrumb and the menu say the same; false
     *          keeps Title, ex: a page that shows one record),
     *          Overflow (default true: actions that do not fit collapse into a "More actions" kebab menu, see below).
     * Overflow (every app): the actions stay on one line. A wide header keeps them beside the title (the text keeps at least
     * 20rem); a narrow one (phones) puts them on their own line under the text. When they do not fit, the last actions move into the
     * "More actions" menu (a kebab button at the end), in their order, with their text, icon, tool tip, disabled and danger look; the
     * menu item clicks the hidden button, so confirmations and busy states are the same. The primary action and controls that are not
     * buttons (a select, a segmented control) never move. An action with the class `sw-ph-in-menu` (`new Sw.Button({ Class:
     * "sw-ph-in-menu" })`) is always in the menu (a destructive action such as Delete, kept away from the daily ones). The header fits
     * again on every size change and when actions are added, removed, shown, hidden, enabled or renamed (also when a page changes
     * ActionsE directly). Compact headers of fill pages are hidden on phones, but a header with actions keeps its action row there.
     * Properties: E (the header), TitleE, DescE, StatusE (the status slot), ActionsE, MoreB (the kebab button), FromMenu (the title is the
     * menu item name).
     * Methods: SetTitle(text), SetDescription(text), SetStatus(status), SetActions(items), AddAction(item), FitActions() (fit now).
     */
    class PageHeader {
        /**
         * @param {object} [o] Options (see the class description).
         */
        constructor(o) {
            checkOpts("PageHeader", o);
            const t = this;
            o = o || {};
            const level = Math.max(1, Math.min(6, o.Level || 1));
            const menu = level === 1 && o.MenuTitle !== false && typeof Sw.MenuTitle === "function" ? Sw.MenuTitle() : null;
            t.FromMenu = !!menu;
            //  A level 1 header that does not show the menu item's name (MenuTitle: false, a record page,
            //  or no menu item) makes the document title follow its Title / SetTitle, so the shell's breadcrumb says what the h1 says
            t.DocTitle = level === 1 && !menu;
            if (menu) {
                o = Object.assign({}, o, { Title: menu });
                if (document.title !== menu)
                    document.title = menu;
            }
            t.TitleE = el("h" + level + ".sw-ph-title");
            t.StatusE = el("span.sw-ph-status");
            t.DescE = el("p.sw-ph-desc");
            t.ActionsE = el("div.sw-ph-actions");
            t.E = el("header.sw-ph", { class: o.Class || null },
                el("div.sw-ph-text", null, el("div.sw-ph-titlerow", null, t.TitleE, t.StatusE), t.DescE), t.ActionsE);
            if (o.Compact)
                t.E.classList.add("sw-ph-compact");
            /** @type {WeakMap<Node, object>} The component of an action element (its text and icon for the overflow menu). */
            t.Comps = new WeakMap();
            /** @type {?object} The "More actions" kebab button at the end of the actions (only shown when actions overflow). */
            t.MoreB = null;
            if (o.Overflow !== false && Sw.Button) {
                const more = _TF("More actions", "Tool tip and accessible name of the kebab button of a page header that lists the page actions that do not fit");
                //  A menu button (UX guide INP-3): click, right click, long press, Menu key, Shift+F10; aria-haspopup + aria-expanded
                t.MoreB = new Sw.Button({ Icon: "kebab", Kind: "ghost", Title: more, Label: more, Class: "sw-ph-more", Menu: () => t.MoreItems(), MenuOptions: { Align: "end", Label: more } });
                t.MoreB.E.hidden = true;
                t.ActionsE.classList.add("sw-ph-fit");
            }
            t.SetTitle(o.Title);
            t.SetDescription(o.Description);
            t.SetStatus(o.Status);
            t.SetActions(o.Actions);
            if (t.MoreB) {
                let raf = 0;
                const later = () => {
                    if (!raf)
                        raf = requestAnimationFrame(() => {
                            raf = 0;
                            t.FitActions();
                        });
                };
                if (window.ResizeObserver)
                    new ResizeObserver(later).observe(t.E);
                if (window.MutationObserver)
                    new MutationObserver(recs => {
                        if (recs.some(r => r.target !== t.MoreB.E && r.target !== t.ActionsE || r.type === "childList"))
                            later();
                    }).observe(t.ActionsE, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: ["hidden", "disabled"] });
                if (document.fonts && document.fonts.ready)
                    document.fonts.ready.then(later);
            }
        }

        /**
         * The action elements (without the kebab button).
         * @returns {HTMLElement[]} The elements.
         */
        ActionItems() {
            const m = this.MoreB ? this.MoreB.E : null;
            return Array.from(this.ActionsE.children).filter(c => c !== m);
        }

        /**
         * Fit the actions on one line (see the class description): show all, then move the last movable ones into the kebab menu
         * until the rest fits. Called on size and action changes; call it after changing an action's size in another way.
         */
        FitActions() {
            const t = this;
            if (!t.MoreB)
                return;
            const a = t.ActionsE;
            const more = t.MoreB.E;
            if (a.lastElementChild !== more)
                a.append(more);
            const items = t.ActionItems();
            items.forEach(c => c.classList.remove("sw-ph-overflowed"));
            more.hidden = true;
            //  (the actions the page shows: not hidden by the page, displayed)
            a.classList.remove("sw-ph-actions-none");
            const shown = items.filter(c => !c.hidden && c.getClientRects().length > 0);
            a.classList.toggle("sw-ph-actions-none", shown.length === 0);
            const W = t.E.clientWidth;
            //  Actions with the class sw-ph-in-menu always live in the menu (a destructive action, ex: Delete, that
            //  should not sit beside the daily ones; the table row kebab pattern)
            const always = shown.filter(c => c.classList.contains("sw-ph-in-menu"));
            always.forEach(c => c.classList.add("sw-ph-overflowed"));
            if (always.length)
                more.hidden = false;
            const fit = shown.filter(c => !c.classList.contains("sw-ph-in-menu"));
            if (!fit.length || !(W > 0))
                return;
            const cs = getComputedStyle(a);
            const gap = parseFloat(cs.columnGap) || 8;
            const hgap = parseFloat(getComputedStyle(t.E).columnGap) || 24;
            const ws = fit.map(c => c.getBoundingClientRect().width);
            const total = ws.reduce((s, w) => s + w, 0) + gap * (fit.length - 1) + (always.length ? gap + more.getBoundingClientRect().width : 0);
            //  Beside the text (it keeps at least 20rem) on wide headers, else a line of its own
            const textMin = 20 * (parseFloat(getComputedStyle(document.documentElement).fontSize) || 16);
            const besideRoom = W - textMin - hgap;
            if (total <= besideRoom || total <= W && W < 760)
                return;
            const room = W >= 760 ? Math.max(besideRoom, 0) : W;
            more.hidden = false;
            const moreW = more.getBoundingClientRect().width;
            /** Can the element move into the menu: a button / link / label, not the primary action. */
            const movable = c => /^(BUTTON|A|LABEL)$/.test(c.tagName) && !c.classList.contains("sw-primary");
            let used = always.length ? total : total + gap + moreW;
            for (let i = fit.length - 1; i >= 0 && used > room; --i) {
                if (!movable(fit[i]))
                    continue;
                fit[i].classList.add("sw-ph-overflowed");
                used -= ws[i] + gap;
            }
            if (!shown.some(c => c.classList.contains("sw-ph-overflowed")))
                more.hidden = true;
        }

        /** Open the "More actions" menu with the actions that do not fit (FitActions). */
        ShowMore() {
            const t = this;
            if (t.MoreB && t.MoreB.OpenMenu)
                t.MoreB.OpenMenu();
        }

        /**
         * The items of the "More actions" menu: the actions that do not fit (FitActions), destructive ones last.
         * @returns {Array} Sw.Menu items.
         */
        MoreItems() {
            const t = this;
            const items = t.ActionItems().filter(c => c.classList.contains("sw-ph-overflowed") && !c.hidden).map(c => {
                const comp = t.Comps.get(c);
                const text = (comp && comp.Text) || c.textContent.trim() || c.getAttribute("aria-label") || c.title || "";
                const pressed = c.getAttribute("aria-pressed");
                return {
                    Text: text,
                    Icon: (comp && comp.IconName) || undefined,
                    Title: c.title && c.title !== text ? c.title : undefined,
                    Disabled: !!c.disabled || c.getAttribute("aria-disabled") === "true",
                    Danger: c.classList.contains("sw-danger") || c.classList.contains("sw-danger-solid"),
                    Checked: pressed === null ? undefined : pressed === "true",
                    OnClick: () => c.click(),
                };
            });
            //  (destructive actions last, after a separator: Design v2, PORTING.md B12)
            const di = items.findIndex(x => x.Danger);
            if (di > 0 && items.slice(di).every(x => x.Danger))
                items.splice(di, 0, "-");
            return items;
        }

        /**
         * Change the title.
         * @param {string} text The title.
         */
        SetTitle(text) {
            this.TitleE.textContent = text || "";
            if (this.DocTitle && text && document.title !== String(text))
                document.title = String(text);
        }

        /**
         * Change the description (empty hides it).
         * @param {string} text The description.
         */
        SetDescription(text) {
            this.DescE.textContent = text || "";
        }

        /**
         * Change the status badge (null removes it).
         * @param {string|object|Node|null} s The status (see the class description).
         */
        SetStatus(s) {
            const b = statusBadge(s);
            this.StatusE.replaceChildren(...(b ? [b] : []));
            this.StatusE.hidden = !b;
        }

        /**
         * Replace the actions.
         * @param {Array<*>} items Buttons / elements / components.
         */
        SetActions(items) {
            this.Remember(items);
            //  (the focused action keeps its place when the actions are replaced: FOC-1)
            const keep = Sw.Focus && Sw.Focus.Keep ? Sw.Focus.Keep(this.ActionsE) : null;
            this.ActionsE.replaceChildren(...(items ? nodes(items) : []), ...(this.MoreB ? [this.MoreB.E] : []));
            if (keep) {
                keep.Restore();
                keep.Stop();
            }
        }

        /**
         * Append an action.
         * @param {*} item A button / element / component.
         */
        AddAction(item) {
            this.Remember(item);
            const n = nodes(item);
            if (this.MoreB)
                this.MoreB.E.before(...n);
            else
                this.ActionsE.append(...n);
        }

        /**
         * Remember the components of action elements (their text and icon name for the overflow menu).
         * @param {*} items Components / elements, or an array of them.
         */
        Remember(items) {
            (Array.isArray(items) ? items : [items]).forEach(x => {
                if (x && Sw.IsNode(x.E))
                    this.Comps.set(x.E, x);
            });
        }
    }

    // ------------------------------------------------------------------ empty state

    /**
     * Empty / error state for a region (a table without rows, a null result, a failed load): an icon in a sunken circle, a title, one
     * sentence, actions ("Clear filters", "Try again").
     * Options: Icon (an Sw.Icons name, default "info"; "warning" for errors), Title, Text, Actions (buttons / elements), Error (danger look,
     * role alert), Class.
     * Properties: E. Methods: Set({Icon, Title, Text, Actions, Error}).
     */
    class EmptyState {
        /**
         * @param {object} [o] Options (see the class description).
         */
        constructor(o) {
            checkOpts("EmptyState", o);
            this.E = el("div.sw-empty", { class: (o && o.Class) || null });
            this.Set(o || {});
        }

        /**
         * Change the content.
         * @param {object} o Options (see the class description).
         */
        Set(o) {
            const e = this.E;
            e.classList.toggle("sw-error", !!o.Error);
            e.setAttribute("role", o.Error ? "alert" : "status");
            //  (a focused action, ex: Try again, keeps the focus on its successor: FOC-1)
            const keep = Sw.Focus && Sw.Focus.Keep ? Sw.Focus.Keep(e) : null;
            e.replaceChildren(
                el("div.sw-empty-icon", null, Icon(o.Icon || (o.Error ? "warning" : "info"))),
                el("h3.sw-empty-title", { text: o.Title || "" }),
                el("p.sw-empty-text", { text: o.Text || "" }),
                el("div.sw-empty-actions", null, ...(o.Actions ? nodes(o.Actions) : [])));
            if (keep) {
                keep.Restore();
                keep.Stop();
            }
        }
    }

    // ------------------------------------------------------------------ tree

    /**
     * The model of the items of a tree (recursive): nodes { It (the item), Text, Value, Icon, Hint, Title, P (parent), D (depth), Kids (null
     * for a leaf), Leaf, Count (leaves below, 1 for a leaf), Key (a stable path: remembers the open branches), Find (lower case text, hint,
     * value and keywords: the filter) }.
     * @param {Array<object>} items The items.
     * @returns {{Roots: Array<object>, All: Array<object>}} The model.
     */
    function treeModel(items) {
        const all = [];
        const walk = (arr, parent, depth) => (arr || []).filter(Boolean).map(it => {
            const value = it.Value === undefined ? null : it.Value;
            const n = {
                It: it,
                Text: String(it.Text ?? (value ?? "")),
                Value: value,
                Icon: it.Icon || null,
                Hint: it.Hint == null ? "" : String(it.Hint),
                Title: it.Title || "",
                Picture: it.Picture ? String(it.Picture) : "",
                P: parent,
                D: depth,
            };
            n.Key = (parent ? parent.Key + "/" : "") + (value ?? n.Text);
            n.Kids = Array.isArray(it.Children) && it.Children.length ? walk(it.Children, n, depth + 1) : null;
            n.Leaf = !n.Kids;
            n.Count = n.Leaf ? 1 : n.Kids.reduce((s, k) => s + k.Count, 0);
            n.Find = [n.Text, n.Hint, value ?? "", it.Keywords || ""].join(" ").toLowerCase();
            all.push(n);
            return n;
        });
        return { Roots: walk(items, null, 0), All: all };
    }

    /**
     * The top level node (group) of a tree node.
     * @param {object} n A node of a tree model.
     * @returns {object} The root: n itself when it is a top level node.
     */
    function treeRoot(n) {
        while (n.P)
            n = n.P;
        return n;
    }

    /** @returns {HTMLElement} The "nothing matches" element of a filtered tree or icon grid (hidden). */
    function treeEmptyState() {
        const e = el("div.sw-tree-empty", { attrs: { role: "status" } },
            Icon("search", "sw-tree-empty-icon"),
            el("div", null,
                el("div.sw-tree-empty-title", { text: _TF("Nothing matches", "Title of the empty state of a filtered tree") }),
                el("div.sw-tree-empty-text", { text: _TF("Try other words, or show all groups.", "Text of the empty state of a filtered tree") })));
        e.hidden = true;
        return e;
    }

    /**
     * A tree of items to browse, filter and choose from (an ARIA tree: div.sw-tree > ul[role=tree] > li[role=treeitem][aria-level]
     * [aria-expanded] > div.sw-tree-row + ul[role=group]). Branches (items with Children) fold, the leaves are chosen.
     * Options: Items ([{ Text, Value, Icon (a name, class or url), Hint (secondary text: a code, shown at the right end), Title (tool tip),
     *          Keywords (more text the filter finds), Picture (the url of an image of a leaf: drawn by the Icons view of Sw.Tree.Pick),
     *          Class (a css class of the row), Children, Data }]), Value (the current leaf: revealed and marked), Key (local storage
     *          key: the open branches and OneBranch are remembered), OneBranch (opening a branch closes its open siblings; default false or
     *          the remembered choice), Counts (branches show how many leaves they hold, default true), CurrentText (the badge of the
     *          current leaf, default "Current", false: none), Label (the accessible name), MaxMatches (filter: at most this many matching
     *          leaves are drawn, default 400), ChooseBranches (branches are chosen too, like the leaves: a click, Enter or Space chooses, the
     *          caret, a double click or Left / Right folds; the chosen item is marked; default false), OnSelect(item, tree) (a leaf was
     *          chosen: click, Enter or Space), OnStatus(status, tree)
     *          (after every draw), Class.
     * Children are drawn when their branch opens, so large trees (thousands of leaves) stay fast.
     * Filter (SetFilter): the items whose text, hint, value or keywords contain every word, with their branches open and the words marked; a
     * matching branch keeps all of its items. Scope (SetScope): only one top level item (a group).
     * Keys (one tab stop): Up / Down, Home / End, Right (open / first child), Left (close / parent), Enter / Space (choose a leaf, fold a
     * branch); a printable key calls OnType(key) when given (ex: move to a search box).
     * Methods: SetItems(items, value), Get() (the current value), Set(value) (mark another item, OnSelect is not called), SetFilter(text), SetScope(item | null), Groups() (the top level items with
     * their Count), CollapseAll(), SetOneBranch(bool), Reveal(value), Focus(), Status() -> { Total, Shown, Matches, Capped, Filtered, Empty },
     * Leaves() (the leaf nodes the filter and scope show: what an icon grid draws).
     * Sw.Tree.Pick(o) shows a tree (or a grid of the pictures of its leaves) in a dialog with a search box, group chips and the tool bar, and
     * resolves to the chosen value.
     */
    class Tree {
        /**
         * @param {object} [o] Options (see the class description).
         */
        constructor(o) {
            checkOpts("Tree", o);
            const t = this;
            o = o || {};
            t.O = o;
            /** @type {Set<string>} The open branches (keys; remembered with Key). */
            t.Open = new Set(t.Load("Open", []));
            /** @type {boolean} Opening a branch closes its open siblings (the remembered choice, else the option). */
            const one = t.Load("OneBranch", null);
            t.One = typeof one === "boolean" ? one : !!o.OneBranch;
            /** @type {?object} The top level node the tree is limited to. */
            t.Scope = null;
            /** @type {string[]} The filter words (lower case). */
            t.Words = [];
            /** @type {?{Inc: Set<object>, Full: Set<object>, Open: Set<string>, Count: number}} The filter result. */
            t.Hits = null;
            /** @type {Map<string, HTMLElement>} The drawn items by key. */
            t.Items = new Map();
            t.List = el("ul.sw-tree-list", { attrs: { role: "tree", "aria-label": o.Label || _TF("Tree", "Accessible name of a tree of items without a name") } });
            t.Empty = treeEmptyState();
            t.E = el("div.sw-tree", { class: o.Class || null }, t.List, t.Empty);
            t.List.addEventListener("click", ev => t.OnClick(ev));
            t.List.addEventListener("keydown", ev => t.OnKey(ev));
            if (o.ChooseBranches)
                t.List.addEventListener("dblclick", ev => {
                    const row = ev.target.closest(".sw-tree-row");
                    if (row && !row.parentElement.SwNode.Leaf && !t.OnCaret(ev, row))
                        t.Toggle(row.parentElement);
                });
            t.SetItems(o.Items || [], o.Value);
        }

        /** Read a remembered value (with Key). */
        Load(name, def) {
            if (!this.O.Key)
                return def;
            const v = Sw.Storage.Local.GetJson(this.O.Key + "." + name, def);
            return v == null ? def : v;
        }

        /** Remember a value (with Key). */
        Save(name, v) {
            if (this.O.Key)
                Sw.Storage.Local.SetJson(this.O.Key + "." + name, v);
        }

        /**
         * Set the items (the filter, scope and open branches stay).
         * @param {Array<object>} items The items.
         * @param {*} [value] The current leaf (revealed and marked), undefined: keep the current value.
         */
        SetItems(items, value) {
            const t = this;
            //  (developer mode: the first item is checked, not thousands)
            if (Array.isArray(items) && items[0])
                checkOpts("Tree item", items[0]);
            t.Model = treeModel(items);
            if (value !== undefined)
                t.Value = value;
            t.Current = t.Value == null ? null : t.Model.All.find(n => (n.Leaf || t.O.ChooseBranches) && n.Value === t.Value) || null;
            //  (the current leaf is revealed: its branches open)
            if (t.Current)
                for (let p = t.Current.P; p; p = p.P)
                    t.Open.add(p.Key);
            if (t.Scope)
                t.Scope = t.Model.Roots.find(n => n.Key === t.Scope.Key) || null;
            t.Search();
            t.Draw();
        }

        /** @returns {*} The current value. */
        Get() {
            return this.Value ?? null;
        }

        /**
         * Mark another item as the current one: its branches open and it scrolls into view. OnSelect is not called.
         * @param {*} value The value of the item (a leaf; any item with ChooseBranches), null: none.
         */
        Set(value) {
            const t = this;
            const old = t.Current && t.Items.get(t.Current.Key);
            if (old) {
                old.classList.remove("sw-tree-current");
                old.setAttribute("aria-selected", "false");
                old.querySelector(":scope > .sw-tree-row > .sw-tree-badge")?.remove();
            }
            t.Value = value;
            const n = t.Current = value == null ? null : t.Model.All.find(x => (x.Leaf || t.O.ChooseBranches) && x.Value === value) || null;
            if (!n)
                return;
            let closed = false;
            for (let p = n.P; p; p = p.P)
                if (!t.Open.has(p.Key)) {
                    t.Open.add(p.Key);
                    closed = true;
                }
            if (closed) {
                t.SaveOpen();
                t.Draw();
            }
            const li = t.Items.get(n.Key);
            if (!li)
                return;
            li.classList.add("sw-tree-current");
            li.setAttribute("aria-selected", "true");
            t.SetStop(li);
            li.querySelector(":scope > .sw-tree-row").scrollIntoView({ block: "nearest" });
        }

        /**
         * Filter the tree.
         * @param {string} text The words (all must be found, case insensitive); empty: no filter.
         */
        SetFilter(text) {
            this.Words = String(text || "").toLowerCase().split(/\s+/).filter(Boolean);
            this.Search();
            this.Draw();
        }

        /**
         * Limit the tree to one top level item (a group).
         * @param {?object} item The item (one of the top level Items, or a node of Groups()), null: all.
         */
        SetScope(item) {
            const t = this;
            const it = item && item.It ? item.It : item;
            t.Scope = it ? t.Model.Roots.find(n => n.It === it) || null : null;
            //  (one group: it opens)
            if (t.Scope && !t.Scope.Leaf && !t.Open.has(t.Scope.Key)) {
                t.Open.add(t.Scope.Key);
                t.SaveOpen();
            }
            t.Search();
            t.Draw();
        }

        /** @returns {Array<{It: object, Text: string, Icon: *, Count: number}>} The top level items (groups) with their leaf count. */
        Groups() {
            return this.Model.Roots.map(n => ({ It: n.It, Text: n.Text, Icon: n.Icon, Count: n.Count }));
        }

        /** Close every branch. */
        CollapseAll() {
            const t = this;
            if (t.Hits)
                t.Hits.Open.clear();
            else {
                t.Open.clear();
                t.SaveOpen();
            }
            t.Draw();
        }

        /**
         * Opening a branch closes its open siblings (remembered with Key).
         * @param {boolean} on On.
         */
        SetOneBranch(on) {
            this.One = !!on;
            this.Save("OneBranch", this.One);
        }

        /**
         * Open the branches of a leaf and scroll to it.
         * @param {*} value The value of the leaf.
         * @returns {boolean} True if found.
         */
        Reveal(value) {
            const t = this;
            const n = t.Model.All.find(x => x.Value === value);
            if (!n)
                return false;
            let changed = false;
            for (let p = n.P; p; p = p.P)
                if (!t.Open.has(p.Key)) {
                    t.Open.add(p.Key);
                    changed = true;
                }
            if (changed || !t.Items.has(n.Key)) {
                t.SaveOpen();
                t.Draw();
            }
            const li = t.Items.get(n.Key);
            if (li)
                li.querySelector(":scope > .sw-tree-row").scrollIntoView({ block: "center" });
            return !!li;
        }

        /** Focus the tab stop of the tree (the current leaf, else the first item). */
        Focus() {
            const li = this.List.querySelector("li[tabindex='0']") || this.List.querySelector("li");
            if (li)
                this.FocusItem(li);
        }

        /** @returns {{Total: number, Shown: number, Matches: number, Capped: boolean, Filtered: boolean, Empty: boolean}} What is shown. */
        Status() {
            const t = this;
            const total = t.Scope ? t.Scope.Count : t.Model.Roots.reduce((s, n) => s + n.Count, 0);
            const h = t.Hits;
            return {
                Total: total,
                Matches: h ? h.Count : total,
                Shown: h ? Math.min(h.Count, t.Max()) : total,
                Capped: !!h && h.Count > t.Max(),
                Filtered: !!h,
                Empty: !t.List.firstChild,
            };
        }

        /** @returns {number} The most matches drawn. */
        Max() {
            return Math.max(1, this.O.MaxMatches || 400);
        }

        SaveOpen() {
            this.Save("Open", [...this.Open]);
        }

        // ---- filter

        /**
         * Test if a node is in the scope and holds every filter word.
         * @param {object} n A node of the model.
         * @returns {boolean} True if the filter and the scope show it.
         */
        Hit(n) {
            const t = this;
            if (t.Scope && treeRoot(n) !== t.Scope)
                return false;
            return t.Words.every(w => n.Find.includes(w));
        }

        /**
         * The leaves the filter and the scope show, in tree order (the filtered ones: at most Max()).
         * @returns {Array<object>} The leaf nodes.
         */
        Leaves() {
            const t = this;
            const max = t.Words.length ? t.Max() : Infinity;
            const leaves = [];
            for (const n of t.Model.All)
                if (n.Leaf && t.Hit(n)) {
                    leaves.push(n);
                    if (leaves.length >= max)
                        break;
                }
            return leaves;
        }

        /** Find the items that match the filter words (in the scope). */
        Search() {
            const t = this;
            if (!t.Words.length) {
                t.Hits = null;
                return;
            }
            const inc = new Set();
            const full = new Set();
            const open = new Set();
            let count = 0;
            const max = t.Max();
            for (const n of t.Model.All) {
                if (!t.Hit(n))
                    continue;
                if (n.Leaf) {
                    if (++count > max)
                        continue;
                }
                else
                    full.add(n);
                inc.add(n);
                for (let p = n.P; p; p = p.P) {
                    inc.add(p);
                    open.add(p.Key);
                }
            }
            t.Hits = { Inc: inc, Full: full, Open: open, Count: count };
        }

        /** A text with the filter words marked (nodes). */
        Marked(text) {
            text = String(text || "");
            const words = this.Words;
            if (!words.length || !text)
                return [text];
            const low = text.toLowerCase();
            const spans = [];
            for (const w of words)
                for (let i = low.indexOf(w); i >= 0; i = low.indexOf(w, i + w.length))
                    spans.push([i, i + w.length]);
            if (!spans.length)
                return [text];
            spans.sort((a, b) => a[0] - b[0]);
            const out = [];
            let at = 0;
            for (const [s, e] of spans) {
                if (e <= at)
                    continue;
                const from = Math.max(s, at);
                if (from > at)
                    out.push(text.substring(at, from));
                out.push(el("mark.sw-tree-mark", { text: text.substring(from, e) }));
                at = e;
            }
            if (at < text.length)
                out.push(text.substring(at));
            return out;
        }

        /** The children of a branch that are shown (filter: the matches, all of a matching branch). */
        KidsOf(n) {
            const h = this.Hits;
            if (!h)
                return n.Kids;
            for (let p = n; p; p = p.P)
                if (h.Full.has(p))
                    return n.Kids;
            return n.Kids.filter(k => h.Inc.has(k));
        }

        // ---- drawing

        /** The tree item of a node (its open children drawn too). */
        Item(n) {
            const t = this;
            const o = t.O;
            const li = el("li.sw-tree-item", { tabIndex: -1, attrs: { role: "treeitem", "aria-level": String(n.D + 1) } });
            li.SwNode = n;
            t.Items.set(n.Key, li);
            const cur = n === t.Current;
            li.setAttribute("aria-selected", cur ? "true" : "false");
            if (cur)
                li.classList.add("sw-tree-current");
            const curText = o.CurrentText === false ? null : (o.CurrentText || _TF("Current", "Badge on the current item of a tree"));
            const row = el("div.sw-tree-row", { title: n.Title || null },
                n.Leaf ? el("span.sw-tree-caret") : Icon("right", "sw-tree-caret"),
                n.Icon ? Icon(n.Icon, "sw-tree-icon") : null,
                el("span.sw-tree-text", null, ...t.Marked(n.Text)),
                n.Hint ? el("span.sw-tree-hint", null, ...t.Marked(n.Hint)) : null,
                !n.Leaf && o.Counts !== false ? el("span.sw-tree-count", { text: Sw.Format.Number(n.Count), attrs: { "aria-label": _T("{0} items", Sw.Format.Number(n.Count), "Accessible text of the number of items in a branch of a tree; {0} the number") } }) : null,
                cur && curText ? el("span.sw-tree-badge", { text: curText }) : null);
            if (n.It.Class)
                row.classList.add(...String(n.It.Class).split(" ").filter(Boolean));
            //  (the indent: a custom property)
            row.style.setProperty("--sw-tree-depth", String(n.D));
            li.append(row);
            if (!n.Leaf) {
                li.setAttribute("aria-expanded", "false");
                if (t.Hits ? t.Hits.Open.has(n.Key) : t.Open.has(n.Key))
                    t.Expand(li, false);
            }
            return li;
        }

        /** Draw the children of a branch (open it). */
        Expand(li, user) {
            const t = this;
            if (li.getAttribute("aria-expanded") === "true")
                return;
            const n = li.SwNode;
            //  One branch open: the open siblings close (not while filtering: the matches stay in view)
            if (user && t.One && !t.Hits)
                for (const sib of li.parentElement.children)
                    if (sib !== li && sib.getAttribute("aria-expanded") === "true")
                        t.Collapse(sib, true);
            const group = el("ul.sw-tree-group", { attrs: { role: "group" } });
            for (const k of t.KidsOf(n))
                group.append(t.Item(k));
            li.append(group);
            li.setAttribute("aria-expanded", "true");
            if (user) {
                (t.Hits ? t.Hits.Open : t.Open).add(n.Key);
                if (!t.Hits)
                    t.SaveOpen();
            }
        }

        /** Remove the children of a branch (close it). */
        Collapse(li, user) {
            const t = this;
            const group = li.querySelector(":scope > ul");
            if (group) {
                group.querySelectorAll("li").forEach(x => t.Items.delete(x.SwNode.Key));
                group.remove();
            }
            li.setAttribute("aria-expanded", "false");
            if (user) {
                (t.Hits ? t.Hits.Open : t.Open).delete(li.SwNode.Key);
                if (!t.Hits)
                    t.SaveOpen();
            }
        }

        /** Draw the whole tree, keeping the focused item when it is still there. */
        Draw() {
            const t = this;
            const act = document.activeElement;
            const hadFocus = t.List.contains(act);
            const focused = hadFocus && act.SwNode ? act.SwNode.Key : null;
            t.Items.clear();
            const roots = (t.Scope ? [t.Scope] : t.Model.Roots).filter(n => !t.Hits || t.Hits.Inc.has(n));
            t.List.replaceChildren(...roots.map(n => t.Item(n)));
            const stop = (focused && t.Items.get(focused)) || (t.Current && t.Items.get(t.Current.Key)) || t.List.querySelector("li");
            t.SetStop(stop);
            if (hadFocus && stop)
                stop.focus({ preventScroll: true });
            t.Empty.hidden = !!roots.length || !t.Hits;
            t.O.OnStatus && t.O.OnStatus(t.Status(), t);
        }

        // ---- keyboard and mouse

        SetStop(li) {
            this.List.querySelectorAll("li[tabindex='0']").forEach(x => { x.tabIndex = -1; });
            if (li)
                li.tabIndex = 0;
        }

        FocusItem(li) {
            if (!li)
                return;
            this.SetStop(li);
            li.focus({ preventScroll: true });
            li.querySelector(":scope > .sw-tree-row").scrollIntoView({ block: "nearest" });
        }

        Toggle(li) {
            if (li.getAttribute("aria-expanded") === "true")
                this.Collapse(li, true);
            else
                this.Expand(li, true);
        }

        /** Test if a click is on the caret of a row (or on the indent left of it: a larger target). */
        OnCaret(ev, row) {
            const x = row.querySelector(":scope > .sw-tree-icon") || row.querySelector(":scope > .sw-tree-text");
            //  (detail 0: no pointer, ex: the click of a screen reader)
            return ev.detail > 0 && ev.clientX < x.getBoundingClientRect().left;
        }

        /** Choose a leaf (with ChooseBranches: any item). */
        Choose(n) {
            if (!n || !(n.Leaf || this.O.ChooseBranches))
                return;
            if (this.O.ChooseBranches)
                this.Set(n.Value);
            this.Value = n.Value;
            this.O.OnSelect && this.O.OnSelect(n.It, this);
        }

        OnClick(ev) {
            if (Sw.BadClick(ev))
                return;
            const row = ev.target.closest(".sw-tree-row");
            if (!row)
                return;
            const li = row.parentElement;
            this.FocusItem(li);
            if (li.SwNode.Leaf || (this.O.ChooseBranches && !this.OnCaret(ev, row)))
                this.Choose(li.SwNode);
            else
                this.Toggle(li);
        }

        OnKey(ev) {
            const t = this;
            const li = ev.target.closest("li[role=treeitem]");
            if (!li || !Sw.IsPureEvent(ev))
                return;
            const n = li.SwNode;
            const list = [...t.List.querySelectorAll("li[role=treeitem]")];
            const at = list.indexOf(li);
            const isOpen = li.getAttribute("aria-expanded") === "true";
            switch (ev.key) {
                case "ArrowDown": t.FocusItem(list[at + 1]); break;
                case "ArrowUp":
                    if (at <= 0 && t.OnTop)
                        t.OnTop();
                    else
                        t.FocusItem(list[at - 1]);
                    break;
                case "Home": t.FocusItem(list[0]); break;
                case "End": t.FocusItem(list[list.length - 1]); break;
                case "ArrowRight":
                    if (n.Leaf)
                        return;
                    if (!isOpen)
                        t.Expand(li, true);
                    else
                        t.FocusItem(li.querySelector(":scope > ul > li"));
                    break;
                case "ArrowLeft":
                    if (!n.Leaf && isOpen)
                        t.Collapse(li, true);
                    else if (n.P)
                        t.FocusItem(li.parentElement.closest("li[role=treeitem]"));
                    break;
                case "Enter":
                case " ":
                    if (n.Leaf || t.O.ChooseBranches)
                        t.Choose(n);
                    else
                        t.Toggle(li);
                    break;
                default:
                    //  (a printable key: ex: to a search box)
                    if (t.OnType && ev.key.length === 1 && !ev.ctrlKey && !ev.metaKey && !ev.altKey)
                        t.OnType(ev.key);
                    return;
            }
            ev.preventDefault();
        }
    }

    /** @type {number} Counter of the heading ids of the icon grids. */
    let treeIconsSeq = 0;

    /**
     * The Icons view of Sw.Tree.Pick: a responsive grid of tiles (a square picture, the text under it) for the leaves a Tree shows, like the
     * "large icons" view of a file explorer. It draws the leaves of Tree.Leaves() (so the filter and the scope of the tree apply), with a
     * heading per top level group when the tree is not limited to one group and has several. A tile shows the Picture of its item; an item
     * without one, or whose image fails to load, shows its Icon (else a generic icon) instead.
     * The grid is one tab stop (role listbox, tiles role option, roving tabindex): Left / Right, Up / Down (a row: found by the tiles'
     * positions), Home / End, Enter / Space (choose), Up from the first row calls OnTop(), a printable key calls OnType(key).
     * The tree stays the model: a tile is chosen with tree.Choose(node), so the tree's OnSelect runs.
     */
    class TreeIcons {
        /**
         * @param {Tree} tree The tree (the filter, scope, current value and choice).
         */
        constructor(tree) {
            const t = this;
            t.Tree = tree;
            /** @type {Array<HTMLElement>} The drawn tiles, in order. */
            t.Tiles = [];
            /** @type {Map<string, HTMLElement>} The drawn tiles by node key. */
            t.ByKey = new Map();
            /** @type {?HTMLElement} The tab stop (the tile that gets focus with Tab). */
            t.Stop = null;
            t.Body = el("div.sw-tree-icons-body", { attrs: { role: "listbox", "aria-label": tree.O.Label || _TF("Items", "Accessible name of the icon grid of a tree dialog without a name") } });
            t.Empty = treeEmptyState();
            t.E = el("div.sw-tree.sw-tree-icons", null, t.Body, t.Empty);
            t.Body.addEventListener("click", ev => t.OnClick(ev));
            t.Body.addEventListener("keydown", ev => t.OnKey(ev));
        }

        /** Draw the grid (keeps the focused tile when it is still there). */
        Draw() {
            const t = this;
            const tree = t.Tree;
            const act = document.activeElement;
            const focusedKey = t.Body.contains(act) && act.SwNode ? act.SwNode.Key : null;
            const leaves = tree.Leaves();
            //  (headings: only when several groups are shown; top level leaves have none)
            const headings = !tree.Scope && tree.Model.Roots.length > 1;
            const sections = [];
            let section = null;
            for (const n of leaves) {
                const root = treeRoot(n);
                const group = headings && !root.Leaf ? root : null;
                if (!section || section.Group !== group) {
                    section = { Group: group, Nodes: [] };
                    sections.push(section);
                }
                section.Nodes.push(n);
            }
            t.Tiles = [];
            t.ByKey.clear();
            t.Body.replaceChildren(...sections.map(s => t.Section(s)));
            t.Stop = (focusedKey && t.ByKey.get(focusedKey)) || (tree.Current && t.ByKey.get(tree.Current.Key)) || t.Tiles[0] || null;
            if (t.Stop)
                t.Stop.tabIndex = 0;
            if (focusedKey && t.Stop)
                t.Stop.focus({ preventScroll: true });
            t.Empty.hidden = !!leaves.length || !tree.Hits;
        }

        /** The section of a group (a heading and its tiles) or of the leaves without a group (only the tiles). */
        Section(s) {
            const t = this;
            const grid = el("div.sw-tree-icons-grid", null, ...s.Nodes.map(n => t.Tile(n)));
            if (!s.Group)
                return el("div.sw-tree-icons-section", { attrs: { role: "presentation" } }, grid);
            const id = "sw-tree-icons-" + (++treeIconsSeq);
            return el("div.sw-tree-icons-section", { attrs: { role: "group", "aria-labelledby": id } },
                el("div.sw-tree-icons-head", { attrs: { id } },
                    s.Group.Icon ? Icon(s.Group.Icon, "sw-tree-icons-head-icon") : null,
                    el("span.sw-tree-icons-head-text", { text: s.Group.Text }),
                    el("span.sw-tree-icons-head-count", { text: Sw.Format.Number(s.Nodes.length) })),
                grid);
        }

        /** The tile of a leaf. */
        Tile(n) {
            const t = this;
            const tree = t.Tree;
            const cur = n === tree.Current;
            const frame = el("div.sw-tree-tile-frame");
            const placeholder = () => Icon(n.Icon || "image", "sw-tree-tile-icon");
            if (n.Picture) {
                const img = el("img.sw-tree-tile-image", { attrs: { src: n.Picture, alt: "", loading: "lazy", decoding: "async", draggable: "false" } });
                //  (a picture that fails to load: the placeholder)
                img.addEventListener("error", () => img.replaceWith(placeholder()), { once: true });
                frame.append(img);
            }
            else
                frame.append(placeholder());
            const tile = el("div.sw-tree-tile", { tabIndex: -1, title: n.Title || n.Hint || null, attrs: { role: "option", "aria-selected": cur ? "true" : "false" } },
                frame,
                el("span.sw-tree-tile-text", null, ...tree.Marked(n.Text)));
            if (cur)
                tile.classList.add("sw-tree-current");
            tile.SwNode = n;
            t.Tiles.push(tile);
            t.ByKey.set(n.Key, tile);
            return tile;
        }

        /** Scroll the current value's tile to the middle of the grid. */
        ScrollToCurrent() {
            const cur = this.Tree.Current;
            const tile = cur && this.ByKey.get(cur.Key);
            if (tile)
                tile.scrollIntoView({ block: "center" });
        }

        /** Focus the tab stop of the grid (the current value's tile, else the first one). */
        Focus() {
            if (this.Stop)
                this.FocusTile(this.Stop);
        }

        /** Make a tile the tab stop and focus it. */
        FocusTile(tile) {
            if (!tile)
                return;
            if (this.Stop && this.Stop !== tile)
                this.Stop.tabIndex = -1;
            this.Stop = tile;
            tile.tabIndex = 0;
            tile.focus({ preventScroll: true });
            tile.scrollIntoView({ block: "nearest" });
        }

        /**
         * The tile one row up or down: the tile of the nearest row above / below (by offsetTop) whose offsetLeft is closest to the tile's.
         * @param {HTMLElement} tile The tile.
         * @param {number} dir 1 down, -1 up.
         * @returns {?HTMLElement} The tile, null when there is no such row.
         */
        TileInRow(tile, dir) {
            let rowTop = null;
            for (const x of this.Tiles) {
                const top = x.offsetTop;
                if (dir > 0 ? top > tile.offsetTop && (rowTop === null || top < rowTop) : top < tile.offsetTop && (rowTop === null || top > rowTop))
                    rowTop = top;
            }
            if (rowTop === null)
                return null;
            let best = null;
            for (const x of this.Tiles)
                if (x.offsetTop === rowTop && (!best || Math.abs(x.offsetLeft - tile.offsetLeft) < Math.abs(best.offsetLeft - tile.offsetLeft)))
                    best = x;
            return best;
        }

        OnClick(ev) {
            if (Sw.BadClick(ev))
                return;
            const tile = ev.target.closest(".sw-tree-tile");
            if (!tile)
                return;
            this.FocusTile(tile);
            this.Tree.Choose(tile.SwNode);
        }

        OnKey(ev) {
            const t = this;
            const tile = ev.target.closest(".sw-tree-tile");
            if (!tile || !Sw.IsPureEvent(ev))
                return;
            const at = t.Tiles.indexOf(tile);
            switch (ev.key) {
                case "ArrowRight": t.FocusTile(t.Tiles[at + 1]); break;
                case "ArrowLeft": t.FocusTile(t.Tiles[at - 1]); break;
                case "ArrowDown": t.FocusTile(t.TileInRow(tile, 1)); break;
                case "ArrowUp": {
                    const up = t.TileInRow(tile, -1);
                    if (up)
                        t.FocusTile(up);
                    else if (t.OnTop)
                        t.OnTop();
                    break;
                }
                case "Home": t.FocusTile(t.Tiles[0]); break;
                case "End": t.FocusTile(t.Tiles[t.Tiles.length - 1]); break;
                case "Enter":
                case " ": t.Tree.Choose(tile.SwNode); break;
                default:
                    //  (a printable key: ex: to a search box)
                    if (t.OnType && ev.key.length === 1 && !ev.ctrlKey && !ev.metaKey && !ev.altKey)
                        t.OnType(ev.key);
                    return;
            }
            ev.preventDefault();
        }
    }

    /**
     * Show a tree in a dialog and let the user choose a leaf: a search box (filters as you type; Down moves into the tree, Enter with one
     * matching leaf chooses it), chips of the top level groups (Groups, default true), "One branch open" and "Collapse all", the tree and its
     * status. A click on a leaf (or Enter) chooses it and closes the dialog.
     * When any leaf has a Picture (an image url), the tool bar has a switch between the "List" (the tree) and the "Icons" view: a grid of
     * large tiles (the picture, the text under it; headings per group) that replaces the tree, with the same search, group chips and status;
     * "One branch open" and "Collapse all" are hidden there.
     * Options: Title, Items, Value, Key (remembers the open branches, One branch open and the view: Key + ".View"), Label, Placeholder,
     * Groups, OneBranch (the default when nothing is remembered, default true), Counts, CurrentText, MaxMatches, View ("list" or "icons":
     * the view when nothing is remembered, default "list"), Id (the dialog kind: its size is remembered),
     * Status(status) -> text (the status line; default "{0} items", "{0} matching items" ...).
     * @param {object} o Options.
     * @returns {Promise<*>} The value of the chosen leaf, null when closed without one.
     */
    Tree.Pick = async function Pick(o) {
        checkOpts("Tree.Pick", o);
        o = o || {};
        let close = null;
        const statusE = el("div.sw-tree-status", { attrs: { role: "status" } });
        const statusText = s => o.Status ? o.Status(s)
            : s.Filtered && !s.Matches ? _TF("Nothing matches the search.", "Status of a tree dialog when the search finds nothing")
                : s.Capped ? _T("{0} of {1} matches are shown; type more to narrow the search.", Sw.Format.Number(s.Shown), Sw.Format.Number(s.Matches), "Status of a tree dialog when the search finds too many items; {0} the shown number, {1} all matches")
                    : s.Filtered ? _T("{0} matches", Sw.Format.Number(s.Matches), "Status of a tree dialog: how many items match the search; {0} the number")
                        : _T("{0} items", Sw.Format.Number(s.Total), "Status of a tree dialog: how many items there are; {0} the number");
        //  The icon grid (when a leaf has a Picture) is redrawn after every tree draw: a filter, scope or items change
        let icons = null;
        let view = "list";
        const tree = new Tree({
            Items: o.Items || [], Value: o.Value, Key: o.Key, Label: o.Label || o.Title,
            OneBranch: o.OneBranch !== false,
            Counts: o.Counts, CurrentText: o.CurrentText, MaxMatches: o.MaxMatches,
            OnSelect: it => close && close(it.Value),
            OnStatus: s => {
                statusE.textContent = statusText(s);
                if (icons && view === "icons")
                    icons.Draw();
            },
        });
        tree.E.classList.add("sw-tree-framed");
        const hasPictures = tree.Model.All.some(n => n.Leaf && n.Picture);
        if (hasPictures) {
            icons = new TreeIcons(tree);
            icons.E.classList.add("sw-tree-framed");
            icons.E.hidden = true;
            const remembered = tree.Load("View", null);
            view = [remembered, o.View].find(v => v === "list" || v === "icons") || "list";
        }
        const apply = Sw.Util.Debounce(v => tree.SetFilter(v), 120);
        const search = new Sw.TextBox({
            AriaLabel: o.Label ? _T("Search {0}", o.Label, "Accessible name of the search box of a tree dialog; {0} what the tree holds") : _TF("Search", "Accessible name of the search box of a tree dialog"),
            Placeholder: o.Placeholder || _TF("Search…", "Placeholder of the search box of a tree dialog"),
            Icon: "search",
            Clear: true,
            OnInput: v => apply(v),
        });
        search.E.classList.add("sw-tree-search");
        search.Input.addEventListener("keydown", ev => {
            if (!Sw.IsPureEvent(ev))
                return;
            if (ev.key === "ArrowDown") {
                ev.preventDefault();
                apply.Cancel();
                tree.SetFilter(search.Input.value);
                if (view === "icons")
                    icons.Focus();
                else
                    tree.Focus();
            }
            else if (ev.key === "Enter") {
                //  (Enter with one matching leaf chooses it, in either view)
                apply.Cancel();
                tree.SetFilter(search.Input.value);
                const leaves = view === "icons" ? tree.Leaves() : [...tree.List.querySelectorAll("li[role=treeitem]:not([aria-expanded])")].map(li => li.SwNode);
                if (tree.Words.length && leaves.length === 1) {
                    ev.preventDefault();
                    tree.Choose(leaves[0]);
                }
            }
        });
        tree.OnTop = () => search.Focus();
        tree.OnType = () => search.Focus();
        if (icons) {
            icons.OnTop = () => search.Focus();
            icons.OnType = () => search.Focus();
        }

        //  The chips: all groups, or one top level group
        let chips = null;
        const groups = tree.Groups();
        if (o.Groups !== false && groups.length > 1) {
            chips = el("div.sw-tree-chips", { attrs: { role: "group", "aria-label": _TF("Show", "Accessible name of the group chips of a tree dialog") } });
            const all = groups.reduce((s, g) => s + g.Count, 0);
            const chip = g => {
                const b = el("button.sw-tree-chip", { type: "button", attrs: { "aria-pressed": String(!g) } },
                    g && g.Icon ? Icon(g.Icon, "sw-tree-chip-icon") : null,
                    el("span", { text: g ? g.Text : _TF("All", "Chip of a tree dialog: show every group") }),
                    el("span.sw-tree-chip-count", { text: Sw.Format.Number(g ? g.Count : all) }));
                b.addEventListener("click", ev => {
                    if (Sw.BadClick(ev))
                        return;
                    chips.querySelectorAll("button").forEach(x => x.setAttribute("aria-pressed", String(x === b)));
                    tree.SetScope(g ? g.It : null);
                });
                return b;
            };
            chips.append(chip(null), ...groups.map(chip));
        }

        const one = new Sw.Toggle({
            Label: _TF("One branch open", "Switch of a tree dialog: opening a branch closes the other open branches"),
            Title: _TF("Opening a branch closes the other open branches at the same level", "Tool tip of the One branch open switch of a tree dialog"),
            Value: tree.One,
            OnChange: v => tree.SetOneBranch(v),
        });
        const collapse = new Sw.Button({
            Text: _TF("Collapse all", "Button of a tree dialog that closes every branch"), Icon: "collapseAll", Kind: "ghost", Small: true,
            OnClick: () => tree.CollapseAll(),
        });
        //  The view switch (only with pictures): the tree or the icon grid; the grid has no branches to fold
        const showView = (v, user) => {
            view = v;
            tree.E.hidden = v === "icons";
            icons.E.hidden = v !== "icons";
            one.E.hidden = v === "icons";
            collapse.E.hidden = v === "icons";
            if (v === "icons")
                icons.Draw();
            if (user)
                tree.Save("View", v);
        };
        const viewSwitch = hasPictures ? new Sw.Segmented({
            AriaLabel: _TF("View", "Accessible name of the view switch (list or icons) of a tree dialog"),
            Small: true,
            Value: view,
            Items: [
                { Value: "list", Icon: "list", Title: _TF("List", "Tool tip of the list view of a tree dialog: the items as a tree") },
                { Value: "icons", Icon: "grid", Title: _TF("Icons", "Tool tip of the icons view of a tree dialog: large pictures of the items") },
            ],
            OnChange: v => showView(v, true),
        }) : null;
        const content = el("div.sw-tree-pick", null,
            el("div.sw-tree-bar", null, search.E, el("div.sw-tree-tools", null, viewSwitch, one.E, collapse.E)),
            chips,
            tree.E,
            icons ? icons.E : null,
            statusE);
        if (hasPictures)
            showView(view, false);
        content.querySelectorAll("input").forEach(x => x.setAttribute("data-sw-nodirty", ""));

        const res = await Sw.Dialog.Show({
            Title: o.Title || _TF("Choose", "Default title of a tree dialog"),
            Id: o.Id || "sw.tree",
            Wide: true,
            Full: true,
            AutoDirty: false,
            Class: "sw-tree-dialog",
            Content: (body, c) => {
                close = c;
                return content;
            },
            OnShow: () => {
                if (tree.Current)
                    tree.Reveal(tree.Current.Value);
                if (view === "icons")
                    icons.ScrollToCurrent();
                search.Focus();
            },
            Buttons: [
                { Text: _TF("Cancel", "Button that closes a tree dialog without choosing"), Value: null, Dismiss: true },
            ],
        });
        return res ?? null;
    };

    /** The options of Sw.TreeSelect that are its own (the rest are Sw.Select's). */
    const TreeSelectOwn = ["Items", "ChooseBranches", "DialogTitle", "Key", "Id", "SearchPlaceholder", "SearchLabel", "Groups", "OneBranch", "Counts", "Status", "MaxMatches"];

    /**
     * A field that chooses a value from a tree (Sw.TreeSelect): it looks and works like a Sw.Select (label, hint, Required, Validate,
     * OnChange, Disabled, the page dirty state), but opens the tree dialog of Sw.Tree.Pick (search, group chips, remembered open
     * branches) instead of a list: for values that are found by browsing a hierarchy (ex: operator › agent › outlet).
     * Options: the Sw.Select options (Label, AriaLabel, Title, Hint, Value, Placeholder, Small, Width, Required, Validate, Disabled,
     *          Dirty, OnChange) except Options / Search, and Items (the Sw.Tree items: { Text, Value, Icon, Hint, Title, Keywords,
     *          Children }), ChooseBranches (a branch with a Value can be chosen too: it gets a first leaf "All of <branch>"; default false),
     *          DialogTitle (the dialog title; default the Label), Key, Id, SearchPlaceholder, SearchLabel (what the tree holds, for the
     *          accessible name of the search box), Groups, OneBranch, Counts, Status, MaxMatches (as Sw.Tree.Pick).
     * The field shows the text of the chosen item (a branch: its own text); Get() is its Value.
     * Methods: as Sw.Select, and SetItems(items, value) instead of SetOptions.
     */
    class TreeSelect extends Sw.Select {
        /**
         * @param {object} [o] Options (see the class description).
         */
        constructor(o) {
            o = o || {};
            checkOpts("TreeSelect", o);
            const sel = {};
            for (const k of Object.keys(o))
                if (!TreeSelectOwn.includes(k))
                    sel[k] = o[k];
            sel.Options = [];
            //  (the value is set with the tree below: the select's check would compare it with the still empty options)
            delete sel.Value;
            super(sel);
            /** @type {object} The tree options. */
            this.T = o;
            //  (the initial value is the clean one, as Sw.Select's Base)
            this.Base = o.Value;
            this.SetItems(o.Items || [], o.Value);
        }

        /**
         * Replace the tree (no OnChange).
         * @param {Array<object>} items The Sw.Tree items.
         * @param {*} [value] Optional new value.
         */
        SetItems(items, value) {
            const t = this;
            const branches = !!t.T.ChooseBranches;
            const opts = [];
            const walk = list => (list || []).map(it => {
                const kids = it.Children && it.Children.length ? it.Children : null;
                const hasValue = it.Value !== undefined && it.Value !== null;
                if (!kids || (branches && hasValue))
                    opts.push({ Value: it.Value, Label: it.Text, Icon: it.Icon, Hint: it.Hint });
                if (!kids)
                    return it;
                const c = walk(kids);
                if (branches && hasValue)
                    c.unshift({
                        Text: _T("All of {0}", it.Text, "The first leaf of a branch in a tree field: choosing it chooses the branch itself; {0} the branch"),
                        Value: it.Value, Icon: it.Icon, Hint: it.Hint, Title: it.Title, Keywords: it.Keywords,
                    });
                //  (the branch itself is not a leaf in the dialog: its value moves to the "All of" leaf)
                return Object.assign({}, it, { Value: undefined, Children: c, Keywords: [it.Keywords, hasValue ? String(it.Value) : ""].filter(Boolean).join(" ") || undefined });
            });
            /** @type {Array<object>} The tree of the dialog. */
            t.TreeItems = walk(items);
            t.SetOptions(opts, value);
        }

        /** Render the chosen item (a dialog opens: aria-haspopup="dialog"). */
        Render() {
            super.Render();
            this.Button.setAttribute("aria-haspopup", "dialog");
        }

        /** Open the tree dialog; the chosen value is picked as the user's change. */
        async Open() {
            const t = this;
            if (t.Popup)
                return;
            if (t.Disabled) {
                Sw.Disabled.Reject(t.Button);
                return;
            }
            if (Sw.Disabled.Is(t.Button))
                return;
            const o = t.T;
            t.Popup = { Close: () => null };
            t.Button.setAttribute("aria-expanded", "true");
            let v = null;
            try {
                const po = { Title: o.DialogTitle || o.Label || o.AriaLabel || _TF("Choose", "Default title of a tree dialog"), Items: t.TreeItems, Value: t.Value };
                //  (only the options that are given)
                for (const [k, n] of [["Key", "Key"], ["Id", "Id"], ["SearchLabel", "Label"], ["SearchPlaceholder", "Placeholder"], ["Groups", "Groups"], ["OneBranch", "OneBranch"], ["Counts", "Counts"], ["Status", "Status"], ["MaxMatches", "MaxMatches"]])
                    if (o[k] !== undefined)
                        po[n] = o[k];
                v = await Tree.Pick(po);
            }
            finally {
                t.Popup = null;
                t.Button.setAttribute("aria-expanded", "false");
                if (t.Button.isConnected)
                    t.Button.focus();
            }
            if (v !== null && v !== undefined)
                t.Pick(v);
        }
    }

    //  A component is not text (FD R4 F16: native append of a component showed "[object Object]"): "" and a developer warning
    for (const cls of [Tabs, Split, Pager, Columns, PageHeader, EmptyState, Tree])
        if (!Object.prototype.hasOwnProperty.call(cls.prototype, "toString"))
            Object.defineProperty(cls.prototype, "toString", {
                value() {
                    Sw.DevWarn("A Sw." + cls.name + " was turned into text (native append / innerHTML / a template string): it shows nothing. Append its element (x.E), or pass the component to Sw.el / a Sw container (they take components).", "comp-text:" + cls.name);
                    return "";
                },
                configurable: true, writable: true,
            });

    Object.assign(Sw, {
        Tree,
        TreeSelect,
        Tabs,
        Split,
        Pager,
        Columns,
        //  Callable with or without new (Sw.PageHeader({...}) and new Sw.PageHeader({...}) both return the component)
        PageHeader: function PageHeaderFactory(o) {
            return new PageHeader(o);
        },
        EmptyState: function EmptyStateFactory(o) {
            return new EmptyState(o);
        },
    });
})();
