/**
 * @file stream_player.js - Sw.StreamPlayer: plays a live stream of MediaStreamService ("streams/<guid>") with a low latency.
 *
 * The data (fragmented mp4, one frame per fragment) is read from a streamed response and played with Media Source Extensions.
 * The player continues after network problems, server restarts, a camera that goes away and decoder errors. It only gives up when the
 * browser can't play the format.
 * - The response is a sequence of records (see MediaStreamProtocol.cs). A new request continues after the last id it has.
 * - Every response has pings: a silent connection is dead and replaced. When nothing gets through (a proxy that collects the whole
 *   response) short requests are used instead (m=poll).
 * - The latency is kept low by playing slightly faster, or by a jump when far behind. How much is buffered adapts to the stalls.
 *
 * Needs only ../sw/core.js. The player has the members that the media viewer's controls use (Sw.MediaView.CreateChrome with the option Live).
 */
"use strict";
(() => {

    const HeaderSize = 40;
    /** The records (MediaStreamRecords, MediaStreamProtocol.cs). */
    const Rec = { Hello: 1, Init: 2, Media: 3, State: 4, Ping: 5, End: 6 };
    /** What the server says about the stream (MediaStreamStates). */
    const ServerStates = ["idle", "connecting", "live", "offline", "ended"];
    const FlagKey = 1;
    const FlagHeld = 4;
    const FlagJump = 2;
    const NewViewerId = () => Array.from(crypto.getRandomValues(new Uint8Array(12)), x => x.toString(16).padStart(2, "0")).join("");
    /** The largest payload that makes sense, more is a broken response. */
    const MaxPayload = 64 << 20;

    /** No bytes for this long: the connection is dead (the server sends something every second). */
    const SilentMs = 4000;
    /** The same for short requests (they wait up to 5 s for data). */
    const PollSilentMs = 9000;
    /** No answer to a request for this long: try again. */
    const ConnectMs = 5000;
    /** Short requests are used for this long before a streamed response is tried again (doubled every time, up to the last). */
    const PollRetryMs = [20000, 5 * 60 * 1000];
    /** Wait between failed attempts (the last is repeated). */
    const RetryMs = [100, 300, 700, 1500, 3000];
    /** Seconds of played media that is kept. */
    const KeepSeconds = 10;
    /** The limits of the buffered time (seconds) that the player aims for. */
    const MinTarget = 0.06;
    const MaxTarget = 2;
    /** Try with less buffered after this long without a problem (doubled when that causes a stall, up to the last). */
    const CalmMs = [3000, 40000];
    /** Without a stall for this long the connection is seen as good again. */
    const ForgetMs = 90000;

    const utf8 = new TextDecoder();

    /** Follows the time of the server: the sample with the shortest round trip wins. */
    class ServerClock {
        constructor() {
            this.Offset = null;
            this.Rtt = Infinity;
        }

        /** @param {number} server The time in a record: it can't be from the future. */
        Limit(server) {
            const min = server - performance.now();
            if (this.Offset !== null && min > this.Offset)
                this.Offset = min;
        }

        /**
         * @param {number} sent When the request was sent (performance.now()).
         * @param {number} server The time of the server.
         */
        Add(sent, server) {
            const now = performance.now();
            const rtt = now - sent;
            //  (slowly forget: clocks drift)
            this.Rtt *= 1.05;
            if (rtt > this.Rtt)
                return;
            this.Rtt = rtt;
            this.Offset = server - (sent + now) / 2;
        }

        /** @returns {number} The time of the server now (NaN if unknown). */
        Now() {
            return this.Offset === null ? NaN : performance.now() + this.Offset;
        }
    }

    /**
     * What the player is doing (State):
     * "connecting" (nothing shown yet), "live", "reconnecting" (no connection to the server), "offline" (the server has no picture from
     * the camera), "ended", "paused", "signin" (nobody is signed in), "denied", "missing" (no such stream), "busy" (too many viewers),
     * "unsupported" (the browser can't play the format).
     */
    class StreamPlayer {

        /**
         * @param {HTMLElement} parent Gets the player element (class sw-stream).
         * @param {object} o Options.
         * @param {string} o.Id The id of the stream (a guid).
         * @param {string} [o.Base] The folder of the streams (default "../streams/").
         * @param {boolean} [o.Muted] Start without sound.
         * @param {number} [o.Volume] The volume 0..1 (default 1).
         * @param {boolean} [o.AutoPlay] False: start paused (default true).
         * @param {string} [o.Fit] "contain" (default) or "cover".
         * @param {function(StreamPlayer):void} [o.OnState] Called when State, StateText or Name changes.
         */
        constructor(parent, o) {
            this.O = o;
            this.Url = (o.Base ?? "../streams/") + encodeURIComponent(o.Id);
            this.Source = this.Url;
            this.Params = {};
            this.Name = null;
            this.State = "connecting";
            /** A text from the server that explains the state. */
            this.StateText = null;
            this.HaveVisual = true;
            this.HaveAudio = false;
            this.CanPlay = true;
            this.Looping = false;
            this.Duration = 0;
            this.Paused = o.AutoPlay === false;
            this.Muted = !!o.Muted;
            /** True when the browser refused to start with sound (played muted until the user turns it on). */
            this.AutoMuted = false;
            this.Volume = o.Volume ?? 1;

            this.Viewer = NewViewerId();
            this.Clock = new ServerClock();
            this.Epoch = "";
            this.LastId = 0;
            this.InitIndex = 0;
            this.ServerState = "connecting";
            this.Disposed = false;
            this.Fails = 0;
            this.PollUntil = 0;

            /** Counters for the statistics and tests. */
            this.Count = { Connects: 0, Reconnects: 0, Stalls: 0, Jumps: 0, Rebuilds: 0, Bytes: 0, Chunks: 0, Seeks: 0 };

            const e = this.E = document.createElement("div");
            e.className = "sw-stream";
            const v = this.Video = document.createElement("video");
            v.playsInline = true;
            v.setAttribute("playsinline", "");
            //  (a ManagedMediaSource needs it)
            v.disableRemotePlayback = true;
            v.disablePictureInPicture = false;
            v.muted = this.Muted;
            v.volume = this.Volume;
            //  Shows the last picture while the video element is rebuilt
            const c = this.Still = document.createElement("canvas");
            c.className = "sw-stream-still";
            c.hidden = true;
            e.append(v, c);
            if (o.Fit === "cover")
                e.classList.add("is-cover");
            parent.append(e);

            this.Ac = new AbortController();
            const on = (t, name, fn) => t.addEventListener(name, fn, { signal: this.Ac.signal });
            on(v, "error", () => v.error && this.Ms && this.Rebuild("video: " + (v.error.message || v.error.code)));
            on(v, "waiting", () => this.OnWaiting());
            on(v, "playing", () => this.OnPlaying());
            //  (the browser pauses a video, ex: a silent one in a background tab, or the system's media keys)
            on(v, "pause", () => setTimeout(() => this.KeepPlaying(), 50));
            on(window, "online", () => this.Hurry());
            on(document, "visibilitychange", () => this.OnVisible());
            on(window, "pagehide", () => this.Leave("hidden"));
            on(window, "pageshow", ev => ev.persisted && this.Hurry());
            if (v.requestVideoFrameCallback) {
                const frame = (now, meta) => {
                    if (this.Disposed)
                        return;
                    this.FrameTime = meta.mediaTime;
                    this.FrameAt = meta.expectedDisplayTime ?? now;
                    ++this.Frames;
                    if (!this.Still.hidden)
                        this.Still.hidden = true;
                    v.requestVideoFrameCallback(frame);
                };
                v.requestVideoFrameCallback(frame);
            }
            this.FrameTime = NaN;
            this.Frames = 0;

            this.ResetTiming();
            this.CreateSource();
            this.Timer = setInterval(() => this.Tick(), 100);
            this.Loop1();
        }

        // ---------------------------------------------------------------- state

        SetState(state, text) {
            text = text || null;
            if (this.State === state && this.StateText === text)
                return;
            this.State = state;
            this.StateText = text;
            this.Changed();
        }

        Changed() {
            try {
                if (this.O.OnState)
                    this.O.OnState(this);
            }
            catch (e) {
                console.warn(e);
            }
        }

        // ---------------------------------------------------------------- connection

        /** Try now instead of after the wait. */
        Hurry() {
            this.Fails = 0;
            if (this.Wake)
                this.Wake();
        }

        /** Wait, or until Hurry. */
        Wait(ms) {
            return new Promise(r => {
                const done = () => {
                    clearTimeout(t);
                    this.Wake = null;
                    r();
                };
                const t = setTimeout(done, ms);
                this.Wake = done;
            });
        }

        /** End the current request and tell the server that nobody watches (it can't see that a connection was closed). */
        Leave(why) {
            if (!this.Request)
                return;
            this.Abort(why);
            fetch(this.Url + "?m=leave&v=" + this.Viewer, { keepalive: true, cache: "no-store", redirect: "manual", credentials: "same-origin" }).catch(() => { });
            //  (it may arrive after the next request)
            this.Viewer = NewViewerId();
        }

        /** End the current request. */
        Abort(why) {
            const c = this.Request;
            if (c) {
                c.Why = why;
                c.abort();
            }
        }

        /** Hidden and silent: nobody sees or hears it. */
        get Unused() {
            return this.Paused || (document.hidden && this.HiddenAt && performance.now() - this.HiddenAt > 10000 && (this.Muted || !this.HaveAudio));
        }

        /** Requests data as long as the player exists. */
        async Loop1() {
            while (!this.Disposed) {
                if (this.Unused || this.State === "unsupported") {
                    await this.Wait(1000);
                    continue;
                }
                let wait = 0;
                try {
                    wait = await this.Read();
                }
                catch (e) {
                    wait = -1;
                    if (!this.Disposed && e.name !== "AbortError")
                        console.warn("[Stream] " + (e.message || e));
                }
                if (this.Disposed)
                    return;
                if (wait < 0) {
                    //  A deliberate end isn't a failure
                    if (this.Restart) {
                        this.Restart = false;
                        continue;
                    }
                    if (this.Unused)
                        continue;
                    ++this.Count.Reconnects;
                    wait = RetryMs[Math.min(this.Fails++, RetryMs.length - 1)];
                    //  (many viewers of a server that restarts shouldn't come back at the same moment)
                    wait *= 0.75 + Math.random() * 0.5;
                    this.LostAt = this.LostAt || performance.now();
                }
                if (wait > 0)
                    await this.Wait(wait);
            }
        }

        /**
         * One request: reads it to the end.
         * @returns {Promise<number>} The wait until the next request in ms, negative after a failure.
         */
        async Read() {
            const poll = performance.now() < this.PollUntil;
            const q = new URLSearchParams({ v: this.Viewer });
            if (this.Epoch && this.LastId > 0) {
                q.set("e", this.Epoch);
                q.set("l", String(this.LastId));
                q.set("i", String(this.InitIndex));
            }
            if (poll)
                q.set("m", "poll");
            const ac = new AbortController();
            this.Request = ac;
            let timer = 0;
            const guard = (ms, why) => {
                clearTimeout(timer);
                timer = setTimeout(() => {
                    ac.Why = why;
                    ac.abort();
                }, ms);
            };
            let gotRecord = false;
            const sent = performance.now();
            try {
                ++this.Count.Connects;
                guard(ConnectMs, "timeout");
                const res = await fetch(this.Url + "?" + q, { signal: ac.signal, cache: "no-store", redirect: "manual", credentials: "same-origin" });
                //  (not signed in: the server redirects to the sign in page)
                if (res.type === "opaqueredirect" || res.status === 401)
                    return this.Refused("signin", 5000);
                if (res.status === 403)
                    return this.Refused("denied", 15000);
                if (res.status === 404)
                    return this.Refused("missing", 5000);
                if (res.status === 503)
                    return this.Refused("busy", 5000);
                if (!res.ok || !res.body)
                    throw new Error("The server answered " + res.status);
                const silent = poll ? PollSilentMs : SilentMs;
                const reader = res.body.getReader();
                let buf = new Uint8Array(1 << 16);
                let have = 0;
                let first = true;
                for (; ;) {
                    guard(silent, "silent");
                    const { done, value } = await reader.read();
                    if (done)
                        break;
                    this.Count.Bytes += value.length;
                    if (have + value.length > buf.length) {
                        const n = new Uint8Array(Math.max(buf.length * 2, have + value.length));
                        n.set(buf.subarray(0, have));
                        buf = n;
                    }
                    buf.set(value, have);
                    have += value.length;
                    let pos = 0;
                    const view = new DataView(buf.buffer);
                    while (have - pos >= HeaderSize) {
                        if (buf[pos] !== 0x53 || buf[pos + 1] !== 0x57)
                            throw new Error("Not a stream response");
                        const size = view.getUint32(pos + 4, true);
                        if (size > MaxPayload)
                            throw new Error("Not a valid stream response");
                        if (have - pos < HeaderSize + size)
                            break;
                        const r = {
                            Type: buf[pos + 2], Flags: buf[pos + 3], Id: view.getFloat64(pos + 8, true), Time: view.getFloat64(pos + 16, true),
                            MediaTime: view.getFloat64(pos + 24, true), Duration: view.getFloat64(pos + 32, true),
                            //  (a copy: the buffer is reused)
                            Data: buf.slice(pos + HeaderSize, pos + HeaderSize + size),
                        };
                        pos += HeaderSize + size;
                        gotRecord = true;
                        //  (a streamed response works)
                        if (!poll)
                            this.PollMs = 0;
                        if (first) {
                            first = false;
                            this.Clock.Add(sent, r.Time);
                        }
                        else
                            this.Clock.Limit(r.Time);
                        const next = this.OnRecord(r);
                        if (next !== undefined) {
                            //  (the server ends the response after this record)
                            ac.abort();
                            return next;
                        }
                        if (this.Disposed)
                            return 0;
                    }
                    if (pos > 0) {
                        buf.copyWithin(0, pos, have);
                        have -= pos;
                    }
                }
                throw new Error("The connection was closed");
            }
            catch (e) {
                if (e.name === "AbortError" && ac.Why && !this.Restart && !this.Disposed) {
                    //  Nothing got through although the server answers at once: something in between waits for the end of the response
                    if (!poll && !gotRecord && navigator.onLine !== false && (ac.Why === "silent" || ac.Why === "timeout")) {
                        this.PollMs = Math.min(PollRetryMs[1], this.PollMs ? this.PollMs * 2 : PollRetryMs[0]);
                        this.PollUntil = performance.now() + this.PollMs;
                    }
                    if (ac.Why === "silent" || ac.Why === "timeout")
                        console.warn("[Stream] No data from the server (" + ac.Why + ")");
                }
                throw e;
            }
            finally {
                clearTimeout(timer);
                if (this.Request === ac)
                    this.Request = null;
                //  (a response that isn't read to its end keeps the connection)
                ac.abort();
            }
        }

        /** The server refused the request: keep the state and ask again later (the user may sign in in another tab, the server may be starting). */
        Refused(state, wait) {
            //  The server just restarted: it answers before all of it is ready
            if ((state === "missing" || state === "busy") && this.LostAt && performance.now() - this.LostAt < 20000) {
                this.SetState("reconnecting");
                return 1000;
            }
            //  Nothing old may look like a live picture
            this.Epoch = "";
            this.LastId = 0;
            this.LostAt = 0;
            this.SetState(state);
            return wait;
        }

        /**
         * Handle a record.
         * @returns {number|undefined} The wait until the next request when the response is done.
         */
        OnRecord(r) {
            switch (r.Type) {
                case Rec.Hello: {
                    const [epoch, name] = utf8.decode(r.Data).split("\n");
                    if (this.Name !== name) {
                        this.Name = name;
                        this.Changed();
                    }
                    if (epoch !== this.Epoch) {
                        //  The server restarted: another time line that starts over (the first time there is nothing to replace)
                        if (this.Epoch || this.Appended)
                            this.CreateSource();
                        this.Epoch = epoch;
                        this.LastId = 0;
                        this.InitIndex = 0;
                    }
                    break;
                }
                case Rec.Init: {
                    const size = r.Data[0] | (r.Data[1] << 8);
                    this.InitIndex = r.Id;
                    this.OnInit(utf8.decode(r.Data.subarray(2, 2 + size)), r.Data.subarray(2 + size));
                    break;
                }
                case Rec.Media:
                    //  An empty media source can't start in the middle of a group of pictures
                    if (this.NeedKey) {
                        if (!(r.Flags & FlagKey)) {
                            this.LastId = r.Id;
                            break;
                        }
                        this.NeedKey = false;
                    }
                    this.LastId = r.Id;
                    if (r.Flags & FlagKey)
                        this.Keys.push(r.MediaTime);
                    if (r.Flags & FlagHeld)
                        this.OnHeld(r);
                    else
                        this.Held = null;
                    ++this.Count.Chunks;
                    this.Fails = 0;
                    this.LostAt = 0;
                    this.LastMediaAt = performance.now();
                    if (r.Flags & FlagJump)
                        ++this.Count.Jumps;
                    this.Times.push(r.MediaTime, r.Time);
                    if (this.Times.length > 2000)
                        this.Times.splice(0, 1000);
                    this.Queue.push(r.Data);
                    this.Pump();
                    break;
                case Rec.State:
                    this.ServerState = ServerStates[r.Id] || "connecting";
                    this.ServerText = r.Data.length ? utf8.decode(r.Data) : null;
                    //  (connected again, also when the camera has nothing to send)
                    this.Fails = 0;
                    this.LostAt = 0;
                    break;
                case Rec.End: {
                    const why = utf8.decode(r.Data);
                    if (why === "next")
                        return 0;
                    //  Closed: removed, or the server is stopping (it's soon back); the next request tells
                    if (why === "closed")
                        this.LostAt = performance.now();
                    return why === "auth" ? 0 : -1;
                }
            }
            return undefined;
        }

        // ---------------------------------------------------------------- media source

        ResetTiming() {
            this.Started = false;
            /** Seconds that should be buffered. */
            this.Target = this.Target ?? MinTarget;
            this.CalmAt = performance.now();
            /** The smallest buffered time of the last periods (100 ms each). */
            this.Margins = [];
            this.StuckAt = 0;
            this.Nudges = 0;
            /** Pairs of media time and the server time it was received (video and audio mixed). */
            this.Times = [];
        }

        /** Keep the last picture on the screen while the video has none. */
        Freeze() {
            const v = this.Video;
            if (!(v.videoWidth > 0) || v.readyState < 2)
                return;
            try {
                const c = this.Still;
                c.width = v.videoWidth;
                c.height = v.videoHeight;
                c.getContext("2d").drawImage(v, 0, 0);
                c.hidden = false;
            }
            catch {
                //  (only cosmetic)
            }
        }

        /** Start over with an empty media source. */
        CreateSource() {
            const Ms = window.ManagedMediaSource || window.MediaSource;
            this.CloseSource();
            this.ResetTiming();
            this.Queue = [];
            /** The times of the key frames. */
            this.Keys = [];
            this.Held = null;
            this.HeldMargin = undefined;
            this.Mime = null;
            this.Appended = false;
            this.NeedKey = false;
            if (!Ms) {
                this.SetState("unsupported", null);
                return;
            }
            const ms = new Ms();
            this.Ms = ms;
            this.Sb = null;
            this.ObjectUrl = URL.createObjectURL(ms);
            ms.addEventListener("sourceopen", () => this.Pump());
            this.Video.src = this.ObjectUrl;
        }

        CloseSource() {
            if (!this.Ms)
                return;
            this.Freeze();
            const sb = this.Sb;
            this.Ms = null;
            this.Sb = null;
            if (sb)
                sb.onupdateend = sb.onerror = null;
            this.Video.removeAttribute("src");
            this.Video.load();
            URL.revokeObjectURL(this.ObjectUrl);
        }

        /** The decoder or the media source failed: start over at the latest key frame. */
        Rebuild(why) {
            if (this.Disposed)
                return;
            console.warn("[Stream] Starting over: " + why);
            ++this.Count.Rebuilds;
            const now = performance.now();
            //  Fails again and again: not faster than every few seconds
            this.RebuildWait = this.RebuildAt && now - this.RebuildAt < 15000 ? Math.min(8000, (this.RebuildWait || 250) * 2) : 0;
            this.RebuildAt = now;
            this.CreateSource();
            this.Epoch = "";
            this.LastId = 0;
            this.InitIndex = 0;
            if (this.RebuildWait) {
                this.Fails = Math.max(this.Fails, 3);
            }
            else
                this.Restart = !!this.Request;
            this.Abort("rebuild");
        }

        OnInit(mime, data) {
            const Ms = window.ManagedMediaSource || window.MediaSource;
            if (!Ms)
                return;
            if (!Ms.isTypeSupported(mime)) {
                console.warn("[Stream] The browser can't play " + mime);
                this.Format = mime;
                this.SetState("unsupported");
                this.Leave("unsupported");
                return;
            }
            this.Format = mime;
            const audio = /mp4a|opus/i.test(mime);
            //  (a source buffer can't get or lose a track)
            if (this.Mime && audio !== this.HaveAudio) {
                this.CreateSource();
                this.NeedKey = true;
            }
            if (audio !== this.HaveAudio) {
                this.HaveAudio = audio;
                this.Changed();
            }
            this.Queue.push({ Mime: mime, Data: data });
            this.Pump();
        }

        /**
         * The last key frame before a time: when a part of the media is removed, the browser also removes everything up to the next key frame
         * (it can't be decoded any more), that can be all there is.
         * @param {number} t The time in seconds.
         * @returns {number} The time of the key frame, 0 if there is none.
         */
        KeyBefore(t) {
            const k = this.Keys;
            while (k.length > 1 && k[1] <= t)
                k.shift();
            return k.length && k[0] <= t ? k[0] : 0;
        }

        /** Give the queued data to the source buffer (one operation at a time). */
        Pump() {
            const ms = this.Ms;
            const q = this.Queue;
            if (!ms || ms.readyState !== "open")
                return;
            let sb = this.Sb;
            if (sb && sb.updating)
                return;
            try {
                const v = this.Video;
                //  Remove what has been played
                if (sb && sb.buffered.length) {
                    const to = this.KeyBefore(v.currentTime - KeepSeconds);
                    if (to - sb.buffered.start(0) > KeepSeconds) {
                        sb.remove(0, to);
                        return;
                    }
                }
                if (!q.length)
                    return;
                const init = q[0].Mime ? q.shift() : null;
                if (init) {
                    if (!sb) {
                        sb = this.Sb = ms.addSourceBuffer(init.Mime);
                        sb.onupdateend = () => this.Pump();
                        //  (the error of the video element follows with the reason, if there is one)
                        sb.onerror = () => setTimeout(() => this.Sb === sb && this.Rebuild("append failed"), 100);
                    }
                    else if (init.Mime !== this.Mime) {
                        if (!sb.changeType) {
                            this.Rebuild("new format");
                            return;
                        }
                        sb.changeType(init.Mime);
                    }
                    this.Mime = init.Mime;
                    this.Appended = true;
                    sb.appendBuffer(init.Data);
                    return;
                }
                if (!sb) {
                    //  (media without a description: can't happen with a working server)
                    q.length = 0;
                    this.Rebuild("no description");
                    return;
                }
                //  Everything that has arrived in one operation
                let n = 0;
                let size = 0;
                while (n < q.length && !q[n].Mime && (n === 0 || size + q[n].length < (4 << 20)))
                    size += q[n++].length;
                let d = q[0];
                if (n > 1) {
                    d = new Uint8Array(size);
                    let to = 0;
                    for (let i = 0; i < n; ++i) {
                        d.set(q[i], to);
                        to += q[i].length;
                    }
                }
                this.Pending = d;
                sb.appendBuffer(d);
                q.splice(0, n);
            }
            catch (e) {
                if (e.name === "QuotaExceededError" && this.Sb && !this.Sb.updating) {
                    //  Full: keep only what's needed, or start over when that is too much
                    const b = this.Sb.buffered;
                    const to = this.KeyBefore(this.Video.currentTime - 1);
                    if (b.length && to > b.start(0) + 0.5) {
                        this.Sb.remove(0, to);
                        return;
                    }
                }
                this.Rebuild(e.name + ": " + e.message);
            }
        }

        // ---------------------------------------------------------------- playback

        /** @returns {number} The end of the buffered time that is played (NaN if there is none). */
        BufferedEnd() {
            const b = this.Sb && this.Ms && this.Ms.readyState === "open" ? this.Sb.buffered : null;
            const end = b && b.length ? b.end(b.length - 1) : NaN;
            const h = this.Held;
            //  The last picture is shown until the next one, that begins where the server is now (not at the end of this one)
            return h ? Math.min(end, h.Time + (performance.now() - h.At) / 1000) : end;
        }

        /**
         * A picture that is shown until the next begins (its duration is only the longest possible).
         * @param {object} r The record.
         */
        OnHeld(r) {
            const now = performance.now();
            const h = this.Held;
            const server = this.Clock.Now();
            //  How much later it came than it should: how long ago it was sent if it's the first
            const age = server > 0 ? Math.max(0, server - r.Time) : 0;
            const at = now - age;
            if (h && this.Started && age < 500) {
                //  (came too late to be shown in time?)
                this.HeldMargin = Math.min(this.HeldMargin ?? Infinity, r.MediaTime - this.Video.currentTime);
            }
            this.Held = { Time: r.MediaTime, At: at };
        }

        OnPlaying() {
            this.WaitingAt = 0;
            if (!this.Video.requestVideoFrameCallback)
                this.Still.hidden = true;
        }

        OnWaiting() {
            if (!this.Started || this.Paused || document.hidden || this.Video.seeking)
                return;
            if (this.WaitingAt)
                return;
            this.WaitingAt = performance.now();
        }

        /** The buffer ran out for a moment although the connection works: buffer more. */
        OnStall(ms) {
            ++this.Count.Stalls;
            //  (a long one is a lost connection or camera: more buffer doesn't help)
            const now = performance.now();
            //  One is often a hiccup (ex: when the page or the camera starts), several are a bad connection
            const again = now - (this.StalledAt ?? -Infinity) < 10000;
            this.StalledAt = now;
            if (ms < 2000)
                this.Target = Math.min(MaxTarget, Math.max(this.Target * 1.25, this.Target + Math.min(again ? 0.5 : 0.1, ms / 1000)));
            if (this.LoweredAt && now - this.LoweredAt < 15000)
                this.Calm = Math.min(CalmMs[1], (this.Calm || CalmMs[0]) * 2);
            this.LoweredAt = 0;
            this.CalmAt = now;
            this.Margins = [];
        }

        SeekTo(t) {
            ++this.Count.Seeks;
            this.Margins = [];
            this.Video.currentTime = t;
        }

        async KeepPlaying() {
            const v = this.Video;
            if (this.Disposed || this.Paused || !v.paused || !this.Started || document.hidden || this.Starting)
                return;
            this.Starting = true;
            try {
                await v.play();
            }
            catch (e) {
                if (e.name === "NotAllowedError" && !v.muted) {
                    //  No sound before the user has done something on the page
                    this.AutoMuted = this.Muted = v.muted = true;
                    this.Changed();
                }
                else if (e.name === "NotAllowedError") {
                    //  (ex: an iPhone in low power mode: the user must start it)
                    this.Pause();
                }
            }
            finally {
                this.Starting = false;
            }
        }

        OnVisible() {
            this.HiddenAt = document.hidden ? performance.now() : 0;
            this.Margins = [];
            this.WaitingAt = 0;
            if (!document.hidden) {
                this.Hurry();
                this.KeepPlaying();
            }
        }

        /** Ten times a second: start, keep the latency, get over gaps and find out what the state is. */
        Tick() {
            if (this.Disposed)
                return;
            const now = performance.now();
            const v = this.Video;
            if (this.Unused && this.Request)
                this.Leave("unused");
            this.UpdateState(now);
            if (this.Paused)
                return;
            const end = this.BufferedEnd();
            //  Data arrives but nothing of it can be played (ex: damaged data makes the browser's parser wait forever)
            if (!Object.is(end, this.LastEnd) || !(now - (this.LastMediaAt || 0) < 500)) {
                this.LastEnd = end;
                this.EndMovedAt = now;
            }
            else if (now - this.EndMovedAt > 5000 && this.Ms && !document.hidden) {
                this.EndMovedAt = now;
                this.Rebuild("the data can't be played");
                return;
            }
            if (!(end >= 0))
                return;
            const b = this.Sb.buffered;
            if (!this.Started) {
                const from = b.start(b.length - 1);
                this.Started = true;
                this.SeekTo(Math.max(from, end - this.Target));
                this.KeepPlaying();
                return;
            }
            if (v.paused)
                this.KeepPlaying();
            const t = v.currentTime;
            const ahead = end - t;
            //  Outside the buffered data, or at the end of a part with more after it: go on in the next part
            //  (it may stop a frame before the end of the part)
            let inside = false;
            const waits = this.WaitingAt && now - this.WaitingAt > 100;
            for (let i = 0; i < b.length; ++i) {
                if (t >= b.start(i) - 0.001 && t < b.end(i) - (waits && i + 1 < b.length ? 0.25 : 0.001)) {
                    inside = true;
                    break;
                }
                if (b.start(i) > t) {
                    if (!v.seeking)
                        this.SeekTo(b.start(i) + 0.001);
                    return;
                }
            }
            if (ahead < -0.5 && !v.seeking) {
                this.SeekTo(Math.max(b.start(b.length - 1), end - this.Target));
                return;
            }
            //  Doesn't move although it has data
            if (inside && ahead > 0.3 && !v.paused && !document.hidden) {
                if (this.StuckTime !== t) {
                    this.StuckTime = t;
                    this.StuckAt = now;
                }
                else if (now - this.StuckAt > 2000) {
                    this.StuckAt = now;
                    //  (only repeated ones count)
                    if (now - (this.NudgedAt || 0) > 30000)
                        this.Nudges = 0;
                    this.NudgedAt = now;
                    if (++this.Nudges > 2) {
                        this.Rebuild("playback is stuck");
                        return;
                    }
                    this.SeekTo(Math.max(b.start(b.length - 1), end - this.Target));
                    return;
                }
            }
            else
                this.StuckAt = now;
            if (document.hidden)
                return;
            //  A stall ends when it plays again
            if (this.WaitingAt) {
                this.StallMs = now - this.WaitingAt;
            }
            else if (this.StallMs) {
                this.OnStall(this.StallMs);
                this.StallMs = 0;
            }
            if (v.seeking || v.readyState < 3)
                return;
            const m = this.Margins;
            m.push(Math.min(ahead, this.HeldMargin ?? ahead));
            this.HeldMargin = undefined;
            if (m.length > 10)
                m.shift();
            const low = Math.min(...m);
            this.Low = low;
            if (now - (this.StalledAt ?? now) > ForgetMs)
                this.Calm = 0;
            //  No problems for a while: try with less
            if (now - this.CalmAt > (this.Calm || CalmMs[0]) && this.Target > MinTarget) {
                this.CalmAt = this.LoweredAt = now;
                this.Target = Math.max(MinTarget, this.Target * 0.6);
            }
            if (m.length < 5)
                return;
            //  Always on the edge: some more buffer before it stalls
            if (low < 0.01 && m.length >= 10) {
                this.Target = Math.min(MaxTarget, this.Target + 0.04);
                this.CalmAt = now;
                this.Margins = [];
            }
            const over = low - this.Target;
            let rate = 1;
            //  Far behind: skip, but not all the time (playing faster is less visible, but takes 10 seconds per second)
            if (over > 1.5 || (over > 0.5 && now - (this.SkippedAt || 0) > 5000)) {
                this.SkippedAt = now;
                this.SeekTo(end - this.Target);
                rate = 1;
            }
            else if (over > 0.04 || (over > 0.015 && v.playbackRate > 1))
                rate = 1 + Math.min(0.1, Math.max(0.02, over * 0.25));
            else if (over < -0.5 * this.Target)
                rate = 0.96;
            rate = Math.round(rate * 100) / 100;
            if (v.playbackRate !== rate)
                v.playbackRate = rate;
        }

        UpdateState(now) {
            const s = this.State;
            if (s === "unsupported")
                return;
            if (this.Paused) {
                this.SetState("paused");
                return;
            }
            //  (kept until a request succeeds)
            if ((s === "signin" || s === "denied" || s === "missing" || s === "busy") && !this.Epoch)
                return;
            //  Something is still played: nothing to say
            const t = this.Video.currentTime;
            if (t !== this.MovedTime && !this.Video.seeking) {
                this.MovedTime = t;
                this.MovedAt = now;
            }
            const moving = this.Started && now - (this.MovedAt || 0) < 1500;
            if (moving && this.Frames > 0 || moving && !this.Video.requestVideoFrameCallback) {
                this.SetState("live");
                return;
            }
            if (document.hidden)
                return;
            if (this.LostAt)
                this.SetState("reconnecting");
            else if (this.ServerState === "offline" || this.ServerState === "ended")
                this.SetState(this.ServerState, this.ServerText);
            else
                this.SetState("connecting");
        }

        // ---------------------------------------------------------------- the player interface (see CreateChrome of media.js)

        async Play() {
            if (!this.Paused)
                return;
            this.Paused = false;
            //  Live means now: not where it was paused
            this.CreateSource();
            this.Epoch = "";
            this.LastId = 0;
            this.InitIndex = 0;
            this.MovedAt = 0;
            this.UpdateState(performance.now());
            this.Hurry();
        }

        async Pause() {
            if (this.Paused)
                return;
            this.Paused = true;
            this.Video.pause();
            this.Leave("paused");
            this.UpdateState(performance.now());
        }

        Stop() {
            return this.Pause();
        }

        /** Go to the live position. */
        async GoLive() {
            if (this.Paused)
                return this.Play();
            const end = this.BufferedEnd();
            if (this.Started && end >= 0)
                this.SeekTo(Math.max(this.Sb.buffered.start(this.Sb.buffered.length - 1), end - this.Target));
        }

        GetPos() {
            return this.Video.currentTime;
        }

        async Seek() {
        }

        async Loop() {
        }

        async Once() {
        }

        async SetVolume(v) {
            this.Volume = this.Video.volume = Math.max(0, Math.min(1, v));
        }

        async Mute() {
            this.Muted = this.Video.muted = true;
            this.AutoMuted = false;
            this.Changed();
        }

        async UnMute() {
            this.Muted = this.Video.muted = false;
            this.AutoMuted = false;
            this.Changed();
            this.KeepPlaying();
        }

        /**
         * The time in ms from when the server received the picture on the screen until it was shown (NaN if unknown).
         * The delay of the camera and its network isn't included (the server can't know it).
         * @returns {number}
         */
        get Latency() {
            const server = this.Clock.Now();
            const useFrame = Number.isFinite(this.FrameTime);
            const t = useFrame ? this.FrameTime : this.Video.currentTime;
            const a = this.Times;
            if (!(server > 0) || !this.Started || !a.length)
                return NaN;
            let best = NaN;
            for (let i = a.length - 2; i >= 0; i -= 2)
                if (a[i] <= t + 0.002) {
                    best = a[i + 1];
                    break;
                }
            return server - best + (useFrame ? this.FrameAt - performance.now() : 0);
        }

        /** Stop for good and remove the element. */
        Dispose() {
            if (this.Disposed)
                return;
            this.Disposed = true;
            clearInterval(this.Timer);
            this.Ac.abort();
            this.Leave("disposed");
            if (this.Wake)
                this.Wake();
            this.CloseSource();
            this.E.remove();
        }
    }

    Sw.StreamPlayer = StreamPlayer;
})();
