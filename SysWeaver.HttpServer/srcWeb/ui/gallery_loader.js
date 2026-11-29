//  (moved out of the page: the script policy allows no inline scripts)
    /*
     * Component gallery of the SysWeaver UI library (Sw): every component in every state, used for testing and reviews.
     * Loads the source files one by one (core/*.js, ui/*.js, ui/*.css); with ?bundle the bundles sw/core.js, sw/ui.js and sw/ui.css.
     * Scripts are added with async = false so they run in order. Url flags of the core work too (?settheme=dark, ?mobile=true ...).
     */
    (function () {
        "use strict";
        var bundle = /[?&]bundle\b/i.test(location.search);
        var css = bundle ? ["../sw/ui.css"] : ["tokens.css", "components.css", "overlays.css", "cells.css", "code.css", "icons.css", "page.css"];
        var js = bundle
            ? ["../sw/core.js", "../sw/ui.js", "code.js"]
            : ["../core/kernel.js", "../core/base.js", "../core/i18n.js", "../core/url.js", "../core/storage.js", "../core/include.js", "../core/format.js",
                "../core/net.js", "../core/interop.js", "../core/session.js", "../core/layout.js", "../core/session_start.js",
                "../core/theme.js", "../core/page.js", "../core/activity.js", "../core/draft.js",
                "../core/access.js", "../core/init.js",
                "base.js", "controls.js", "overlay.js", "layout.js", "editors.js", "cells.js", "code.js", "page.js"];
        js.push("gallery.js");
        css.forEach(function (h) {
            var l = document.createElement("link");
            l.rel = "stylesheet";
            l.href = h;
            document.head.appendChild(l);
        });
        js.forEach(function (s) {
            var e = document.createElement("script");
            e.src = s;
            e.async = false;
            document.head.appendChild(e);
        });
    })();
