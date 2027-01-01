/**
 * @file streamView.js - StreamView.html: a live stream in the window, with the controls of the media viewer (media.js, CreateChrome).
 * Url parameters: id (the guid of the stream), no_controls, no_stats, muted, keephud.
 */
"use strict";
(() => {

    /** The text for the viewer of a state (null = nothing to say). */
    function noteOf(p) {
        const T = {
            connecting: () => [_TF("Connecting...", "Shown by the live stream player while it waits for the first picture"), ""],
            reconnecting: () => [_TF("No connection to the server", "Shown by the live stream player when the network or the server is gone"), _TF("The stream continues as soon as the server answers.", "Shown by the live stream player when the network or the server is gone")],
            offline: () => [_TF("The camera is offline", "Shown by the live stream player when the server gets no picture from the camera"), p.StateText || _TF("The stream continues as soon as the camera is back.", "Shown by the live stream player when the server gets no picture from the camera")],
            ended: () => [_TF("The stream has ended", "Shown by the live stream player"), ""],
            signin: () => [_TF("Sign in to watch this stream", "Shown by the live stream player when nobody is signed in"), ""],
            denied: () => [_TF("You don't have access to this stream", "Shown by the live stream player when the user lacks the role"), ""],
            missing: () => [_TF("There is no such stream", "Shown by the live stream player when the address is wrong or the stream was removed"), ""],
            busy: () => [_TF("Too many viewers", "Shown by the live stream player when the server refuses more viewers"), _TF("Trying again in a moment.", "Shown by the live stream player when the server refuses more viewers")],
            unsupported: () => [_TF("This browser can't play the stream", "Shown by the live stream player when the video format isn't supported"), p.Format || ""],
        }[p.State];
        return T ? T() : null;
    }

    /** The statistics of the player (a Media-Stats element, shown by the statistics panel of the controls). */
    function createStats(p) {
        const root = document.createElement("Media-Stats");
        const num = (v, d) => Sw.Format.Number(v, d);
        const ms = v => Number.isFinite(v) ? _T("{0} ms", num(v, 0), "A media statistics value in milliseconds (ms is the unit), {0} is the number") : null;
        let bytes = 0;
        let at = performance.now();
        let speed = 0;
        let frames = 0;
        let fps = 0;
        const rows = [
            [_TF("Latency", "Name of a live stream statistics value"), _TF("The time from when the server received the picture until it was shown", "Description of a live stream statistics value"), () => ms(p.Latency)],
            [_TF("Buffer", "Name of a live stream statistics value"), _TF("The smallest amount of buffered media during the last second, and the amount the player aims for", "Description of a live stream statistics value"),
                () => Number.isFinite(p.Low) ? ms(p.Low * 1000) + " / " + ms(p.Target * 1000) : null],
            [_TF("Size", "Name of a live stream statistics value: the size of the picture"), _TF("The size of the video in pixels", "Description of a live stream statistics value"),
                () => p.Video.videoWidth ? _T("{0} × {1} px", p.Video.videoWidth, p.Video.videoHeight, "A media statistics value: a size in pixels, {0} the width, {1} the height") : null],
            [_TF("Frame rate", "Name of a live stream statistics value"), _TF("The number of pictures shown per second", "Description of a live stream statistics value"), () => num(fps, 0)],
            [_TF("Data rate", "Name of a live stream statistics value"), _TF("The amount of data received per second", "Description of a live stream statistics value"),
                () => _T("{0} Mbit/s", num(speed * 8 / 1e6, 2), "A live stream statistics value in megabits per second, {0} is the number")],
            [_TF("Format", "Name of a live stream statistics value: the codecs"), _TF("The format of the media", "Description of a live stream statistics value"), () => (/codecs="([^"]*)"/.exec(p.Format || "") || [])[1]],
            [_TF("Stalls", "Name of a live stream statistics value"), _TF("How many times the playback had to wait for data", "Description of a live stream statistics value"), () => num(p.Count.Stalls, 0)],
            [_TF("Reconnects", "Name of a live stream statistics value"), _TF("How many times the connection to the server was lost", "Description of a live stream statistics value"), () => num(p.Count.Reconnects, 0)],
        ].map(([name, title, get]) => {
            const e = document.createElement("Media-Stat");
            const n = document.createElement("Media-StatName");
            const v = document.createElement("Media-StatValue");
            n.textContent = name;
            e.title = title;
            e.append(n, v);
            root.append(e);
            return { E: v, Get: get };
        });
        setInterval(() => {
            const now = performance.now();
            const dt = (now - at) / 1000;
            at = now;
            speed = (p.Count.Bytes - bytes) / dt;
            bytes = p.Count.Bytes;
            fps = (p.Frames - frames) / dt;
            frames = p.Frames;
            if (!root.offsetParent)
                return;
            for (const r of rows)
                r.E.textContent = r.Get() ?? "-";
        }, 1000);
        return root;
    }

    async function main() {
        const U = Sw.Url;
        const el = Sw.el;
        const mv = Sw.MediaView;
        const view = document.createElement("Media-View");
        document.body.append(view);
        const note = el("div.sw-stream-note", { attrs: { role: "status" } });
        note.hidden = true;
        const pageTitle = document.title;
        let noteTimer = 0;
        let shown = "";
        const showNote = p => {
            const n = noteOf(p);
            const key = n ? n.join("\n") + p.State : "";
            if (key === shown)
                return;
            shown = key;
            clearTimeout(noteTimer);
            if (!n) {
                note.hidden = true;
                return;
            }
            //  (short waits aren't worth a text)
            noteTimer = setTimeout(() => {
                const actions = [];
                if (p.State === "signin" || p.State === "denied")
                    actions.push(new Sw.Button({ Text: _TF("Sign in", "Button of the live stream player that opens the sign in page"), Kind: "primary", OnClick: signIn }));
                note.replaceChildren(el("div", null, Sw.StateView({
                    Kind: p.State === "connecting" ? "loading" : "empty", Icon: "camera", Title: n[0], Text: n[1], Actions: actions, Small: true, Lines: 0,
                }).E));
                note.hidden = false;
            }, p.State === "connecting" ? 700 : 0);
        };
        //  An api that requires a user: the framework goes to the sign in page and back here
        const signIn = () => Sw.Net.Get("SignIn");
        const flag = n => U.Has(n) && !/^(false|0|no)$/i.test(U.Get(n) ?? "");
        const p = new Sw.StreamPlayer(view, {
            Id: U.Get("id") ?? "",
            Muted: flag("muted") || (mv ? mv.Prefs.Muted() : false),
            Volume: mv ? mv.Prefs.Volume() : 1,
            OnState: p => {
                if (p.Name)
                    document.title = p.Name;
                showNote(p);
            },
        });
        /** The player of the page (tests). */
        Sw.StreamPlayer.Current = p;
        view.append(note);
        showNote(p);
        if (!flag("no_controls")) {
            if (mv) {
                const stats = !flag("no_stats");
                if (stats)
                    p.Stats = createStats(p);
                mv.CreateChrome(view, () => p, {
                    Live: true,
                    Stats: stats,
                    Controls: false,
                    Links: false,
                    StartHidden: !flag("keephud"),
                    KeepHud: flag("keephud"),
                    Title: () => p.Name || pageTitle,
                    FullPage: () => { },
                });
            }
            else
                p.Video.controls = true;
        }
    }

    Sw.Page.Main(main, { Loading: true });
})();
