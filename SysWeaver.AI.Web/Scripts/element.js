(function (ref, action, arg) {
    // Act on an element by its ref (from a snapshot): "point" scrolls it into view and answers where to click it (and what covers it),
    // "focus", "select" (its text, to replace it), "options" (select options by text or value), "scroll" (into view), "check" (exists).
    // No arrow functions: some browsers take a script with one for a function.
    var top = window;
    var map = top.__swRefMap;
    var el = map ? map.get(ref) : null;
    if (!el || !el.isConnected) {
        // A page that navigated (or rebuilt its content) has new elements: find it by its attribute
        el = document.querySelector("[data-sw-ref=\"" + ref + "\"]");
        if (!el)
            return JSON.stringify({ error: "No element " + ref + " (the page changed): take a new snapshot" });
    }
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
    function name(e) {
        var s = e.tagName.toLowerCase();
        if (e.id)
            s += "#" + e.id;
        var t = (e.innerText || "").replace(/\s+/g, " ").trim();
        if (t)
            s += " \"" + (t.length > 60 ? t.substring(0, 59) + "…" : t) + "\"";
        return s;
    }
    var res = { tag: el.tagName.toLowerCase(), type: (el.type || "").toLowerCase() };
    if (action === "point" || action === "scroll") {
        try {
            el.scrollIntoView({ block: "center", inline: "center", behavior: "instant" });
        } catch (e) {
            el.scrollIntoView();
        }
        if (action === "scroll")
            return JSON.stringify(res);
        var r = el.getBoundingClientRect();
        var o = frameOffset(el.ownerDocument);
        // A hidden input (a styled checkbox or file input): its label is what is clicked
        if ((r.width === 0 || r.height === 0) && el.labels && el.labels.length > 0)
            r = el.labels[0].getBoundingClientRect();
        res.x = r.left + r.width / 2 + o[0];
        res.y = r.top + r.height / 2 + o[1];
        res.w = r.width;
        res.h = r.height;
        if (el.ownerDocument === document) {
            var hit = document.elementFromPoint(res.x, res.y);
            if (hit && !(hit === el || el.contains(hit) || hit.contains(el) || (el.labels && Array.prototype.indexOf.call(el.labels, hit) >= 0)))
                res.covered = name(hit);
        }
        if (el.disabled)
            res.disabled = true;
        return JSON.stringify(res);
    }
    if (action === "focus") {
        el.focus();
        return JSON.stringify(res);
    }
    if (action === "select") {
        el.focus();
        if (typeof el.select === "function" && (el.tagName === "INPUT" || el.tagName === "TEXTAREA"))
            el.select();
        else {
            var range = el.ownerDocument.createRange();
            range.selectNodeContents(el);
            var sel = el.ownerDocument.defaultView.getSelection();
            sel.removeAllRanges();
            sel.addRange(range);
        }
        return JSON.stringify(res);
    }
    if (action === "options") {
        if (el.tagName !== "SELECT")
            return JSON.stringify({ error: ref + " is a " + res.tag + ", not a select element" });
        var want = arg || [];
        var found = [], missing = [];
        for (var i = 0; i < want.length; ++i) {
            var w = String(want[i]).trim().toLowerCase(), hit2 = null;
            for (var j = 0; j < el.options.length; ++j) {
                var op = el.options[j];
                if (op.value.toLowerCase() === w || op.text.trim().toLowerCase() === w) {
                    hit2 = op;
                    break;
                }
            }
            if (!hit2)
                for (var k = 0; k < el.options.length; ++k)
                    if (el.options[k].text.toLowerCase().indexOf(w) >= 0) {
                        hit2 = el.options[k];
                        break;
                    }
            if (hit2)
                found.push(hit2);
            else
                missing.push(want[i]);
        }
        if (found.length > 0) {
            for (var m = 0; m < el.options.length; ++m)
                el.options[m].selected = el.multiple ? found.indexOf(el.options[m]) >= 0 : el.options[m] === found[0];
            el.dispatchEvent(new Event("input", { bubbles: true }));
            el.dispatchEvent(new Event("change", { bubbles: true }));
        }
        res.selected = found.map(function (x) { return x.text.trim(); });
        if (missing.length)
            res.missing = missing;
        return JSON.stringify(res);
    }
    return JSON.stringify(res);
})
