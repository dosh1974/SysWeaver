(function (maxChars, viewportOnly) {
    // The text of the page, one block a line, with the elements to act on as [ref] role "name".
    // Refs stay the same for an element (kept in window.__swRefMap of the top window), so a ref of an earlier snapshot still works.
    // No arrow functions: some browsers take a script with one for a function.
    var top = window;
    var map = top.__swRefMap || (top.__swRefMap = new Map());
    var lines = [];
    var len = 0;
    var cut = false;
    var cur = "";
    var vw = top.innerWidth, vh = top.innerHeight;

    function push(s) {
        if (cut)
            return;
        if (len + s.length > maxChars) {
            cut = true;
            return;
        }
        lines.push(s);
        len += s.length + 1;
    }
    function flush() {
        var t = cur.replace(/\s+/g, " ").trim();
        cur = "";
        if (t.length > 0)
            push(t);
    }
    function clip(s, n) {
        s = (s || "").replace(/\s+/g, " ").trim();
        return s.length > n ? s.substring(0, n - 1) + "…" : s;
    }
    function q(s) {
        return "\"" + clip(s, 100).replace(/"/g, "'") + "\"";
    }

    var skip = { SCRIPT: 1, STYLE: 1, NOSCRIPT: 1, TEMPLATE: 1, HEAD: 1, META: 1, LINK: 1, PATH: 1 };
    var inlineDisplay = { inline: 1, "inline-block": 1, contents: 1, "inline-flex": 1, "inline-grid": 1 };
    var roles = {
        button: 1, link: 1, checkbox: 1, radio: 1, tab: 1, menuitem: 1, menuitemcheckbox: 1, menuitemradio: 1, option: 1, "switch": 1,
        combobox: 1, textbox: 1, searchbox: 1, slider: 1, spinbutton: 1, treeitem: 1
    };

    function refOf(el) {
        var r = el.__swRef;
        if (!r) {
            top.__swRefN = (top.__swRefN || 0) + 1;
            r = "e" + top.__swRefN;
            el.__swRef = r;
            try {
                el.setAttribute("data-sw-ref", r);
            } catch (e) {
            }
        }
        map.set(r, el);
        return r;
    }

    // The offset of a frame's document in the top window
    function frameOffset(doc) {
        var x = 0, y = 0, w = doc.defaultView;
        while (w && w !== top && w.frameElement) {
            var fr = w.frameElement.getBoundingClientRect();
            x += fr.left + w.frameElement.clientLeft;
            y += fr.top + w.frameElement.clientTop;
            w = w.parent;
        }
        return [x, y];
    }

    function inView(el) {
        var r = el.getBoundingClientRect();
        var o = frameOffset(el.ownerDocument);
        var l = r.left + o[0], t = r.top + o[1];
        return (l + r.width > 0) && (t + r.height > 0) && (l < vw) && (t < vh);
    }

    function textOf(el) {
        return el.innerText || el.textContent || "";
    }

    function labelOf(el) {
        var a = el.getAttribute("aria-label");
        if (a && a.trim())
            return a;
        var lb = el.getAttribute("aria-labelledby");
        if (lb) {
            var parts = lb.split(/\s+/).map(function (id) {
                var x = el.ownerDocument.getElementById(id);
                return x ? textOf(x) : "";
            }).join(" ").trim();
            if (parts)
                return parts;
        }
        var tag = el.tagName;
        if (tag === "INPUT" || tag === "SELECT" || tag === "TEXTAREA") {
            if (el.labels && el.labels.length > 0)
                return textOf(el.labels[0]);
            if (el.placeholder)
                return el.placeholder;
            if (el.title)
                return el.title;
            if ((el.type === "submit" || el.type === "button" || el.type === "reset") && el.value)
                return el.value;
            return el.name || "";
        }
        var t = textOf(el).trim();
        if (t)
            return t;
        var img = el.querySelector && el.querySelector("img[alt]");
        if (img && img.alt)
            return img.alt;
        return el.title || el.getAttribute("name") || "";
    }

    function roleOf(el) {
        var r = el.getAttribute("role");
        if (r && roles[r])
            return r;
        var tag = el.tagName;
        if (tag === "A")
            return el.hasAttribute("href") ? "link" : null;
        if (tag === "BUTTON" || tag === "SUMMARY")
            return "button";
        if (tag === "SELECT")
            return "select";
        if (tag === "TEXTAREA")
            return "textbox";
        if (tag === "INPUT") {
            var t = (el.type || "text").toLowerCase();
            if (t === "hidden")
                return null;
            if (t === "checkbox" || t === "radio" || t === "file" || t === "range" || t === "color" || t === "date" || t === "time" || t === "number")
                return t === "range" ? "slider" : (t === "file" ? "file input" : t);
            if (t === "submit" || t === "button" || t === "reset" || t === "image")
                return "button";
            return t === "search" ? "searchbox" : (t === "password" ? "password" : "textbox");
        }
        if (el.isContentEditable && (el.parentElement == null || !el.parentElement.isContentEditable))
            return "textbox";
        if (el.hasAttribute("onclick") || (r === "button"))
            return "clickable";
        return null;
    }

    function hasInteractive(el) {
        return !!el.querySelector("a[href],button,input,select,textarea,[role=button],[role=link],[onclick]");
    }

    function describe(el, role) {
        var s = "[" + refOf(el) + "] " + role;
        var name = labelOf(el);
        if (name)
            s += " " + q(name);
        var tag = el.tagName;
        if (role === "link") {
            var h = el.getAttribute("href") || "";
            if (h && h.indexOf("javascript:") !== 0) {
                try {
                    var u = new URL(h, el.ownerDocument.baseURI);
                    h = (u.origin === top.location.origin) ? (u.pathname + u.search + u.hash) : u.href;
                } catch (e) {
                }
                s += " -> " + clip(h, 120);
            }
            if (el.target === "_blank")
                s += " (new window)";
        }
        else if (tag === "INPUT" || tag === "TEXTAREA") {
            var t = (el.type || "").toLowerCase();
            if (t === "checkbox" || t === "radio")
                s += el.checked ? " (checked)" : " (not checked)";
            else if (t === "password")
                s += el.value ? " = \"***\"" : "";
            else if (t === "file")
                s += el.files && el.files.length ? " (" + el.files.length + " files)" : "";
            else if (el.value && t !== "submit" && t !== "button")
                s += " = " + q(el.value);
        }
        else if (tag === "SELECT") {
            var sel = [], opts = [];
            for (var i = 0; i < el.options.length; ++i) {
                var o = el.options[i];
                if (o.selected)
                    sel.push(clip(o.text, 40));
                if (opts.length < 12)
                    opts.push(clip(o.text, 40));
            }
            s += " = " + q(sel.join(", ")) + " (options: " + opts.join(" | ") + (el.options.length > 12 ? " | …" + (el.options.length - 12) + " more" : "") + ")";
        }
        else if (role === "textbox" && el.isContentEditable) {
            var v = textOf(el);
            if (v)
                s += " = " + q(v);
        }
        var aria = [];
        if (el.disabled || el.getAttribute("aria-disabled") === "true")
            aria.push("disabled");
        if (el.getAttribute("aria-expanded"))
            aria.push(el.getAttribute("aria-expanded") === "true" ? "expanded" : "collapsed");
        if (el.getAttribute("aria-selected") === "true" || el.getAttribute("aria-current"))
            aria.push("selected");
        if (el.getAttribute("aria-checked"))
            aria.push(el.getAttribute("aria-checked") === "true" ? "checked" : "not checked");
        if (aria.length)
            s += " (" + aria.join(", ") + ")";
        return s;
    }

    function walk(node, depth) {
        if (cut || depth > 200)
            return;
        if (node.nodeType === 3) {
            cur += node.nodeValue;
            return;
        }
        if (node.nodeType !== 1 && node.nodeType !== 11)
            return;
        var el = node;
        if (node.nodeType === 1) {
            if (skip[el.tagName])
                return;
            var st = el.ownerDocument.defaultView.getComputedStyle(el);
            if (st.display === "none" || st.visibility === "hidden" || st.contentVisibility === "hidden")
                return;
            if (el.getAttribute("aria-hidden") === "true" && !el.querySelector("input,select,textarea"))
                return;
            var tag = el.tagName;
            if (tag === "svg") {
                var sl = el.getAttribute("aria-label");
                if (sl)
                    cur += " [" + clip(sl, 60) + "]";
                return;
            }
            var block = !inlineDisplay[st.display];
            var role = roleOf(el);
            if (role && (role !== "clickable" || !hasInteractive(el))) {
                var rects = el.getClientRects();
                if (rects.length === 0 || (rects[0].width === 0 && rects[0].height === 0)) {
                    // A hidden file input or checkbox behind a label is still useful
                    if (!(tag === "INPUT"))
                        return;
                }
                if (viewportOnly && !inView(el))
                    return;
                flush();
                push(describe(el, role));
                return;
            }
            if (tag === "IMG") {
                if (el.alt && el.alt.trim() && (!viewportOnly || inView(el)))
                    cur += " [image " + q(el.alt) + "]";
                return;
            }
            if (tag === "IFRAME" || tag === "FRAME") {
                flush();
                var doc = null;
                try {
                    doc = el.contentDocument;
                } catch (e) {
                }
                if (doc && doc.body) {
                    push("[frame " + q(el.title || el.name || el.src) + "]");
                    walk(doc.body, depth + 1);
                    flush();
                    push("[end of frame]");
                }
                else if (!viewportOnly || inView(el)) {
                    var r = el.getBoundingClientRect(), o = frameOffset(el.ownerDocument);
                    push("[frame " + q(el.title || el.src) + " from another site: act on it by coordinates, at " + Math.round(r.left + o[0]) + "," + Math.round(r.top + o[1]) + " size " + Math.round(r.width) + "x" + Math.round(r.height) + "]");
                }
                return;
            }
            if (block)
                flush();
            var prefix = "";
            if (/^H[1-6]$/.test(tag))
                prefix = "######".substring(0, +tag[1]) + " ";
            else if (tag === "LI")
                prefix = "- ";
            if (prefix)
                cur += prefix;
            if (viewportOnly && block && el.children.length === 0 && !inView(el))
                return;
            var kids = el.shadowRoot ? el.shadowRoot.childNodes : el.childNodes;
            for (var i = 0; i < kids.length; ++i)
                walk(kids[i], depth + 1);
            if (block || tag === "BR")
                flush();
            else
                cur += " ";
            return;
        }
        var ch = node.childNodes;
        for (var j = 0; j < ch.length; ++j)
            walk(ch[j], depth + 1);
    }

    walk(document.body || document.documentElement, 0);
    flush();
    var se = document.scrollingElement || document.documentElement;
    return JSON.stringify({
        content: lines.join("\n"),
        truncated: cut,
        layout: "viewport " + vw + "x" + vh + ", scrolled to " + Math.round(top.scrollX) + "," + Math.round(top.scrollY) + " of " + se.scrollWidth + "x" + se.scrollHeight
    });
})
