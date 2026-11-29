/**
 * @file userStorage/embed.js - the code of the pages served for stored links (srcData/embed.html and img.html, templates of
 * UserStorageService): a file, not inline, so the pages follow the script policy (no inline script, no onload attribute).
 *  - `usEmbedMain()` (embed.html): copies the title of the linked page (same origin) in the frame to this page, then the settings button.
 *  - `usImgMain()` (img.html): shows the image of `<body data-src>` scaled to fit, then the settings button.
 * The settings button (only at top level): full screen and the server's Theme menu (Sw.Shell.ToMenuItems from sw/shell.js).
 */
"use strict";

(function () {
    async function usSettings() {
        if (!Sw.Page.IsTop)
            return;
        const theme = (await Sw.Shell.GetMenu("Theme")).Items || [];
        const b = new Sw.Button({
            Icon: "IconSettings", Kind: "ghost", Title: _TF("Settings", "Tool tip of the settings button over a stored link (full screen, theme)"),
            OnClick: () => Sw.Menu.Show(b.E, [
                Sw.FullScreen.IsFull()
                    ? { Text: _TF("Exit full screen", "Menu item of a stored link page"), Icon: "IconFullScreenExit", OnClick: () => Sw.FullScreen.Exit() }
                    : { Text: _TF("Enter full screen", "Menu item of a stored link page"), Icon: "IconFullScreenEnter", OnClick: () => Sw.FullScreen.Enter() },
                "-",
                ...Sw.Shell.ToMenuItems(theme, {}, { Sections: true }),
            ], { Align: "end" }),
        });
        document.body.append(Sw.el("div.us-tools", null, b.E));
    }

    async function usEmbedMain() {
        const f = document.querySelector("iframe.us-frame");
        let delay = 100;
        let i = 0;
        const fn = () => {
            try {
                const t = f.contentDocument.title;
                if (t && (t !== document.title))
                    document.title = t;
                delay = 5000;
            }
            catch {
                ++i;
                if (i > 50)
                    delay = 5000;
            }
            setTimeout(fn, delay);
        };
        fn();
        await usSettings();
    }

    async function usImgMain() {
        const f = Sw.CreateImg();
        f.className = "us-img";
        f.alt = document.title;
        document.body.append(f);
        f.src = document.body.dataset.src || "";
        await usSettings();
    }

    window.usEmbedMain = usEmbedMain;
    window.usImgMain = usImgMain;
})();
