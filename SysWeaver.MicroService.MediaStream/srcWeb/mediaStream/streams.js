/**
 * @file streams.js - Streams.html: the live streams that the user can watch.
 */
"use strict";
(() => {

    const StateTexts = {
        Idle: () => ({ Text: _TF("Ready", "State of a live stream in the list: starts when someone watches it") }),
        Connecting: () => ({ Text: _TF("Connecting", "State of a live stream in the list"), Kind: "warning" }),
        Live: () => ({ Text: _TF("Live", "State of a live stream in the list"), Kind: "success" }),
        Offline: () => ({ Text: _TF("Offline", "State of a live stream in the list: the camera doesn't answer"), Kind: "danger" }),
        Ended: () => ({ Text: _TF("Ended", "State of a live stream in the list") }),
    };

    Sw.Page.Main(async () => {
        const page = Sw.PageLayout({
            Type: "read",
            Title: _TF("Live streams", "Title of the page with the live video streams (cameras)"),
            Description: _TF("The live streams that you can watch.", "Description of the page with the live video streams (cameras)"),
        });
        document.body.append(page.E);
        const list = Sw.ListCard({
            Title: _TF("Streams", "Header of the list of live video streams"), Count: true,
            Empty: { Icon: "camera", Title: _TF("No streams", "Shown when there are no live video streams"), Text: _TF("There is no stream that you have access to.", "Shown when there are no live video streams") },
        });
        page.Add(list);
        const update = async () => {
            const all = await Sw.Net.Get("GetStreams");
            list.SetItems(all.map(x => ({
                Key: x.Id, Text: x.Name, Icon: "camera", Status: (StateTexts[x.State] || StateTexts.Idle)(),
                Href: "StreamView.html?id=" + encodeURIComponent(x.Id),
            })));
        };
        await update();
        setInterval(() => {
            if (!document.hidden)
                update().catch(() => { });
        }, 5000);
    }, { Loading: true });
})();
