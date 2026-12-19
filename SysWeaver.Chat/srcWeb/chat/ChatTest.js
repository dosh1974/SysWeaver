/**
 * @file ChatTest.js - the script of the chat test page (ChatTest.html): sends the clicked frame commands to the chat frame and logs its ViewProfile messages.
 */
//  (moved out of the page: the script policy allows no inline scripts)
    "use strict";
    /** Post the command of a clicked button to the chat frame; log ViewProfile messages from it. */
    (() => {
        const frame = document.querySelector("iframe");
        //  The chat frame gets this page's theme (usetheme / settheme url flags): set the url once the deferred core is loaded
        document.addEventListener("DOMContentLoaded", () => {
            const u = frame.dataset.src;
            frame.src = window.Sw && Sw.Url && Sw.Url.AppendTheme ? Sw.Url.AppendTheme(u) : u;
        });
        document.querySelector("nav").addEventListener("click", ev => {
            const b = ev.target.closest("button[data-cmd]");
            if (b)
                frame.contentWindow.postMessage({ Type: b.dataset.cmd }, "*");
        });
        window.addEventListener("message", ev => {
            if (ev.data && ev.data.Type === "ViewProfile")
                console.log("ViewProfile: " + JSON.stringify(ev.data));
        });
    })();
