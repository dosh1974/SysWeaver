/**
 * @file shell/messages.js - SysWeaver app shell (Sw.Shell), part 3 of 4: the message center.
 *
 * The messages of the app and of its framed pages (Sw.Toast, Sw.Fail, Sw.Warn, Sw.Info: every page gives them to the outermost window)
 * stack at the top right, below the top bar, newest at the bottom. The last MaxMessages are kept in the memory of this page only (never
 * stored: a reload or a sign out forgets them) and listed by the messages button of the top bar:
 *  - the badge counts the messages of the last 15 minutes, in the colour of the worst of them; without messages the button is disabled;
 *  - the dialog lists the messages newest first, with a search box and a level filter; a click shows the message as it looked when it
 *    arrived, the bin deletes it. A pinned message (the background work of the app) is always first, whatever the filters; it changes with
 *    the work, is never shown in the stack and can't be deleted. While it is open new messages are only listed (and read out), not stacked over it.
 *
 * Classic script (IIFE, "use strict"), needs sw/core.js and sw/ui.js (bundle sw/shell.js).
 * Documentation: shell/README.md.
 */
(() => {
    "use strict";

    const Sw = window.Sw = window.Sw || {};
    const Shell = Sw.Shell = Sw.Shell || {};
    //  Load once: this file is part of sw/shell.js, app/application.js and sw/compat.js, a page may load more than one of them
    if (Shell.MessageCenter)
        return;

    /** The number of messages that are kept (the oldest ones are forgotten). */
    const MaxMessages = 100;

    /** The most messages shown at once in the stack. */
    const MaxShown = 5;

    /** The badge counts the messages of this time (ms). */
    const RecentMs = 15 * 60 * 1000;

    /** The levels, worst first (the badge takes the colour of the worst recent one). */
    const LevelOrder = ["error", "warning", "info", "ok", "debug"];

    /**
     * The message center of the app shell.
     */
    class MessageCenter {
        /**
         * @param {{Button: HTMLButtonElement, Top: function():number, Pinned: function():(object|null), OnPinned: function():void}} o
         * Button: the button of the top bar, Top: the y (css px) the stack of shown messages starts at, Pinned: the pinned message now
         * ({ Kind, Icon, Running, Text, Info, Counts }; Counts: it counts in the badge) or null, OnPinned: called when it is clicked.
         */
        constructor(o) {
            const t = this;
            /** @type {Array<{Text: string, Kind: string, Details: string, Time: Date, Count: number, Close: function():void}>} The kept messages, newest first. */
            t.Items = [];
            t.O = o;
            t.Button = o.Button;
            t.Badge = Sw.el("span.sw-shell-actbadge", { attrs: { "aria-hidden": "true" } });
            t.Button.append(t.Badge);
            t.Button.setAttribute("aria-haspopup", "dialog");
            /** @type {number} The timer that updates the badge when a message gets older than RecentMs. */
            t.Timer = 0;
            /** @type {function():void|null} Draws the list again while the dialog is open. */
            t.Render = null;
            /** @type {function():void|null} Draws the pinned message again while the dialog is open. */
            t.RenderPinned = null;
            /** @type {HTMLElement|null} The pinned message in the open dialog. */
            t.PinnedRow = null;
            /** @type {{Close: function(*):void}|null} The open dialog. */
            t.Dialog = null;
            t.Update();
            Sw.Toast.UseCenter({ Top: o.Top, Max: MaxShown, OnMessage: m => t.Add(m), IsOpen: () => t.IsOpen });
        }

        /** @type {boolean} The dialog is open. */
        get IsOpen() {
            return !!this.Render;
        }

        /** Close the dialog. */
        Close() {
            if (this.Dialog)
                this.Dialog.Close(null);
        }

        /** The pinned message changed: update the button and its row. */
        UpdatePinned() {
            this.UpdateButton();
            if (this.RenderPinned)
                this.RenderPinned();
        }

        /**
         * Keep a message (a message shown once more moves to the top).
         * @param {object} m The message.
         */
        Add(m) {
            const t = this;
            t.Items = [m].concat(t.Items.filter(x => x !== m)).slice(0, MaxMessages);
            t.Update();
        }

        /**
         * Delete a message (also from the screen, if it is still shown).
         * @param {object} m The message.
         */
        Delete(m) {
            const t = this;
            t.Items = t.Items.filter(x => x !== m);
            m.Close();
            t.Update();
        }

        /** Update the button and the open list. */
        Update() {
            this.UpdateButton();
            if (this.Render)
                this.Render();
        }

        /** Update the button: badge, name, disabled without messages. */
        UpdateButton() {
            const t = this;
            const from = Date.now() - RecentMs;
            const recent = t.Items.filter(m => m.Time.getTime() > from);
            const n = recent.length;
            const pinned = t.O.Pinned();
            const shown = n + (pinned && pinned.Counts ? 1 : 0);
            const b = t.Button;
            t.Badge.textContent = shown > 99 ? "99+" : shown ? String(shown) : "";
            t.Badge.classList.toggle("sw-shell-actbadge-on", shown > 0);
            t.Badge.dataset.level = LevelOrder.find(k => recent.some(m => m.Kind === k) || (pinned && pinned.Counts && pinned.Kind === k)) || "";
            //  (aria-disabled: the button keeps its tool tip and the focus that comes back from the dialog)
            b.setAttribute("aria-disabled", t.Items.length || pinned ? "false" : "true");
            let name = !t.Items.length && !pinned
                ? _TF("No messages", "Name and tool tip of the disabled messages button in the application header when there are no messages")
                : n
                    ? _T("Messages: {0} in the last 15 minutes", n, "Name and tool tip of the messages button in the application header. {0} is replaced with the number of recent messages, ex: 3")
                    : _TF("Messages", "Name and tool tip of the button in the application header that opens the list of the last messages");
            if (pinned)
                name += "\n" + pinned.Text;
            b.title = name;
            b.setAttribute("aria-label", name);
            clearTimeout(t.Timer);
            if (n)
                t.Timer = setTimeout(() => t.UpdateButton(), Math.max(1000, Math.min(...recent.map(m => m.Time.getTime())) - from + 50));
        }

        /**
         * Open the list of the kept messages (nothing without messages).
         * @returns {HTMLElement|null} The row of the pinned message (hidden without one), null when nothing opened.
         */
        Show() {
            const t = this;
            if (t.Render || (!t.Items.length && !t.O.Pinned()))
                return t.PinnedRow;
            const el = Sw.el;
            /** The rows of the shown messages (kept while the list is open, so the focus stays on them). @type {Map<object, HTMLElement>} */
            const rows = new Map();
            const listE = el("ul.sw-shell-msglist.sw-scroll", { attrs: { "aria-label": _TF("Messages, newest first", "Accessible name of the list in the messages dialog") } });
            const emptyE = el("li.sw-shell-msgempty", { attrs: { role: "status" } });
            const search = new Sw.TextBox({
                Type: "search", Icon: "search", Clear: true,
                Placeholder: _TF("Search messages", "Placeholder and name of the search box in the messages dialog"),
                OnInput: () => render(),
            });
            const level = new Sw.Segmented({
                Small: true, Value: "", Label: _TF("Level", "Accessible name of the filter in the messages dialog that chooses which levels of messages are listed"),
                Items: [
                    { Value: "", Text: _TF("All", "Filter of the messages dialog: messages of every level") },
                    { Value: "error", Text: _TF("Errors", "Filter of the messages dialog: only error messages") },
                    { Value: "warning", Text: _TF("Warnings", "Filter of the messages dialog: only warnings") },
                    { Value: "info", Text: _TF("Info", "Filter of the messages dialog: only neutral information and messages about things that succeeded. Short") },
                    { Value: "debug", Text: _TF("Debug", "Filter of the messages dialog: only messages with information for developers") },
                ],
                OnChange: () => render(),
            });
            search.E.classList.add("sw-shell-msgsearch");

            /**
             * Test if a message passes the filters (every word of the search, in the text or the details).
             * @param {object} m The message.
             * @returns {boolean} True when it is listed.
             */
            const isListed = m => {
                const k = level.Get();
                if (k && k !== (m.Kind === "ok" ? "info" : m.Kind))
                    return false;
                const text = (m.Text + "\n" + m.Details).toLowerCase();
                return search.Get().toLowerCase().split(/\s+/).every(w => text.includes(w));
            };

            /**
             * Delete a message and move the focus to the next one (else the previous one, else the search box).
             * @param {object} m The message.
             */
            const remove = m => {
                const li = rows.get(m);
                const next = li && (li.nextElementSibling || li.previousElementSibling);
                t.Delete(m);
                const to = next && next.isConnected ? next.querySelector(".sw-shell-msgopen") : null;
                if (to)
                    to.focus();
                else
                    search.Focus();
            };

            /**
             * Create the row of a message.
             * @param {object} m The message.
             * @returns {HTMLElement} The row (li).
             */
            const createRow = m => {
                const lv = Sw.Toast.Level(m.Kind);
                const open = el("div.sw-shell-msgopen", {
                    title: _TF("Show the message", "Tool tip of a message in the messages dialog: a click shows the whole message as a pop-up"),
                    attrs: { role: "button", "aria-haspopup": "dialog" },
                },
                    el("span.sw-shell-msgicon", { attrs: { role: "img", "aria-label": lv.Text } }, Sw.Icon(lv.Icon)),
                    el("div", null, el("div.sw-shell-msgtext", { text: m.Text }), el("div.sw-shell-msginfo")));
                Sw.KeyClick(open, ev => {
                    if (!Sw.HasSelectionIn(open) && !Sw.BadClick(ev))
                        t.ShowMessage(m, open);
                });
                open.addEventListener("keydown", ev => {
                    if (ev.key !== "Delete" || ev.ctrlKey || ev.altKey || ev.shiftKey || ev.metaKey)
                        return;
                    ev.preventDefault();
                    remove(m);
                });
                const del = new Sw.Button({
                    Icon: "trash", Kind: "ghost", Small: true,
                    Title: _TF("Delete the message", "Tool tip of the button that deletes a message in the messages dialog"),
                    OnClick: () => remove(m),
                });
                return el("li.sw-shell-msg", { attrs: { "data-level": lv.Kind } }, open, del.E);
            };

            //  The pinned message: outside the list's filters, always first
            const pinIcon = el("span.sw-shell-msgicon");
            const pinText = el("div.sw-shell-msgtext"), pinInfo = el("div.sw-shell-msginfo");
            const pinE = el("div.sw-shell-msgopen", {
                title: _TF("Show the background work", "Tool tip of the pinned message about the background work in the messages dialog: a click shows its jobs"),
                attrs: { role: "button", "aria-haspopup": "dialog" },
            }, pinIcon, el("div", null, pinText, pinInfo));
            Sw.KeyClick(pinE, ev => {
                if (!Sw.HasSelectionIn(pinE) && !Sw.BadClick(ev))
                    t.O.OnPinned();
            });
            const pinRow = el("li.sw-shell-msg.sw-shell-msgpinned", null, pinE);
            let pinLook = "";
            t.PinnedRow = pinE;
            t.RenderPinned = () => {
                const p = t.O.Pinned();
                if (!p) {
                    const had = pinRow.contains(document.activeElement);
                    pinRow.remove();
                    if (had)
                        search.Focus();
                    return;
                }
                pinRow.dataset.level = p.Kind;
                pinText.textContent = p.Text;
                pinInfo.textContent = p.Info;
                //  (the icon only when it changed: a new spinner would start its turn again)
                const look = p.Icon + p.Running;
                if (look !== pinLook) {
                    pinLook = look;
                    pinIcon.replaceChildren(p.Running && p.Kind !== "error" ? new Sw.Spinner({ Size: "1.1em" }).E : Sw.Icon(p.Icon));
                }
                if (listE.firstElementChild !== pinRow)
                    listE.prepend(pinRow);
            };

            /** Draw the list: rows are created once and moved only when their place changed. */
            const render = () => {
                t.RenderPinned();
                /** The place of the first message (after the pinned one). */
                const first = pinRow.parentNode ? 1 : 0;
                const shown = t.Items.filter(isListed);
                for (const [m, li] of rows)
                    if (!shown.includes(m)) {
                        li.remove();
                        rows.delete(m);
                    }
                shown.forEach((m, i) => {
                    let li = rows.get(m);
                    if (!li)
                        rows.set(m, li = createRow(m));
                    const stamp = Sw.Format.TimeStamp(m.Time);
                    const info = li.querySelector(".sw-shell-msginfo");
                    info.textContent = stamp[1] + (m.Count > 1 ? " · ×" + m.Count : "");
                    info.title = stamp[0];
                    const at = listE.children[i + first];
                    if (at !== li)
                        listE.insertBefore(li, at || null);
                });
                emptyE.textContent = t.Items.length
                    ? _TF("No message matches the search.", "Text in the messages dialog when the search or the level filter hides every message")
                    : _TF("No messages.", "Text in the messages dialog when every message was deleted");
                if (shown.length || (first && !t.Items.length))
                    emptyE.remove();
                else
                    listE.append(emptyE);
            };
            t.Render = render;
            render();
            Sw.Toast.CloseListed();
            t.Dialog = Sw.Dialog.Open({
                Title: _TF("Messages", "Title of the dialog that lists the last messages of the application"),
                Icon: "mail", Id: "sw.messages", Class: "sw-shell-messages",
                Content: el("div", null, el("div.sw-shell-msgbar", null, search.E, level.E), listE),
                Grow: listE, Focus: search.Input, AutoDirty: false,
                OnClose: () => t.Render = t.RenderPinned = t.PinnedRow = t.Dialog = null,
            });
            return pinE;
        }

        /**
         * Show a kept message as it looked when it arrived, as a pop-up at its row (its details open).
         * @param {object} m The message.
         * @param {HTMLElement} anchor The row.
         */
        ShowMessage(m, anchor) {
            const card = Sw.Toast.Card(m);
            const stamp = Sw.Format.TimeStamp(m.Time);
            if (card.DetailsE)
                card.DetailsE.open = true;
            card.TextE.append(Sw.el("div.sw-shell-msginfo", { text: stamp[1], title: stamp[0] }));
            const copy = new Sw.Button({
                Icon: "copy", Kind: "ghost", Small: true,
                Title: _TF("Copy the message", "Tool tip of the button that copies a message of the messages dialog to the clipboard"),
                OnClick: () => Sw.Clipboard.Copy(m.Details ? m.Text + "\n\n" + m.Details : m.Text, { Toast: false }),
            });
            card.E.append(copy.E);
            Sw.Popup.Show(anchor, card.E, {
                Class: "sw-shell-msgpop", Role: "dialog", Align: "start", Focus: true,
                Label: _TF("Message", "Accessible name of the pop-up that shows a message of the messages dialog"),
            });
        }
    }

    Shell.MessageCenter = MessageCenter;
})();
