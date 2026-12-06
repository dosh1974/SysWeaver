/**
 * @file relay/relay.js - Sw.Relay: this page makes http requests for the server (SysWeaver.BrowserRelay, BrowserRelayService).
 *
 * Purpose: the server reaches what this browser can reach (a local LLM on the user's computer, a server on the user's network) without
 * exposing it to the internet. Opt in: a page starts relaying with `Sw.Relay.Start({ Allow })` and only fetches the urls its Allow accepts
 * (the server can't make the page fetch anything else).
 *
 *  - `Start(opts)`: start relaying (logged in users only; once per page, a second call updates the options). opts:
 *      `Allow(url)` → boolean, required: the urls this page may fetch for the server (ex: the origins the user entered).
 *      `OnChange(state)`: called when the state changes, state = `Sw.Relay.State`.
 *  - `Stop()`: stop relaying (the requests in progress are aborted).
 *  - `State` → `{ Running, Active (requests in progress), Total (requests made), Error (the last error text, or null) }`.
 *  - `AllowOrigins(urls)` → an Allow function that accepts urls of the same origins (scheme, host, port) as the given urls.
 *
 * The protocol: the page asks for work (`Api/relay/Work`, a long poll, at least every 25 s: a page that stops asking is gone) and gets
 * requests ({ Id, Method, Url, Headers, Body (base64) }) and ids to abort. It fetches each request (credentials omitted) and sends the
 * response back in order (`Api/relay/Respond`: Seq 0 = status and headers, then the body in parts as it arrives, End or Error last), so
 * streamed responses (server sent events) stream. A part is sent when the one before was answered: the parts get larger while the
 * server is busy, and a Stop answer aborts the fetch.
 *
 * Browser notes (Chromium): the target must allow this site (CORS: Access-Control-Allow-Origin, -Headers). A public https page that
 * fetches a local / private address gets Chrome's "local network access" prompt; http to a private address (not localhost) is sent with
 * `targetAddressSpace: "local"`. A hidden page keeps working: the work is fetch loops (a timer only after a failure), and a Web Lock keeps
 * it from being frozen.
 *
 * Load order: after sw/core.js (or common.js). Globals defined: none (Sw.Relay).
 */
(function () {
    "use strict";
    const Sw = window.Sw || (window.Sw = {});
    const script = document.currentScript;
    const api = new URL("../Api/relay/", script ? script.src : location.href).href;

    /** POST json to the relay api, the parsed answer */
    async function call(method, arg, signal) {
        const res = await fetch(api + method, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify(arg),
            cache: "no-store",
            credentials: "same-origin",
            redirect: "manual",
            signal,
        });
        if (res.type === "opaqueredirect" || res.status === 401 || (res.status >= 300 && res.status < 400)) {
            const e = new Error("Not logged in");    //  SwWeb:no-tr (internal: stops the relay)
            e.SignIn = true;
            throw e;
        }
        const text = await res.text();
        if (!res.ok)
            throw new Error(text || (res.status + " " + res.statusText));
        return text ? JSON.parse(text) : null;
    }

    const toBase64 = bytes => {
        if (bytes.toBase64)
            return bytes.toBase64();
        let s = "";
        for (let i = 0; i < bytes.length; i += 0x8000)
            s += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
        return btoa(s);
    };

    const fromBase64 = text => {
        if (Uint8Array.fromBase64)
            return Uint8Array.fromBase64(text);
        const s = atob(text);
        const b = new Uint8Array(s.length);
        for (let i = 0; i < s.length; ++i)
            b[i] = s.charCodeAt(i);
        return b;
    };

    const concat = parts => {
        if (parts.length === 1)
            return parts[0];
        let n = 0;
        for (const p of parts)
            n += p.length;
        const b = new Uint8Array(n);
        n = 0;
        for (const p of parts) {
            b.set(p, n);
            n += p.length;
        }
        return b;
    };

    /** A private (not loopback) address: http to it from an https page needs targetAddressSpace "local" (Chromium's local network access) */
    const isPrivateHost = h => /^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|169\.254\.|100\.(6[4-9]|[7-9]\d|1[01]\d|12[0-7])\.)/.test(h) || /\.local$/i.test(h) || /^\[f[cd]/i.test(h);

    /** Why a fetch failed, for the server's caller (the message reaches the user through the server's error) */
    const fetchError = url => {
        let origin = url;
        try {
            origin = new URL(url).origin;
        }
        catch { }
        //  (no fetch error text: the browser doesn't tell why, it's "Failed to fetch" for every reason)
        return "The browser couldn't reach " + origin + " (not running, no CORS for " + location.origin + ", or local network access blocked)";     //  SwWeb:no-tr (an error for the server's caller, like a network error)
    };

    const R = {
        State: { Running: false, Active: 0, Total: 0, Error: null },
        Opts: null,
        Page: null,
        Stopper: null,
        Requests: new Map(),     // id → AbortController

        Start(opts) {
            const t = this;
            if (!opts || typeof opts.Allow !== "function")
                throw new Error("Sw.Relay.Start needs an Allow function");     //  SwWeb:no-tr (developer error)
            t.Opts = opts;
            if (t.State.Running)
                return;
            t.Page = "p" + Array.from(crypto.getRandomValues(new Uint8Array(9)), b => b.toString(16).padStart(2, "0")).join("");
            t.Stopper = new AbortController();
            t.Set({ Running: true, Error: null });
            t.Loop(t.Stopper.signal);
        },

        Stop() {
            const t = this;
            if (!t.State.Running)
                return;
            t.Stopper.abort();
            for (const a of t.Requests.values())
                a.abort();
            t.Requests.clear();
            t.Set({ Running: false, Active: 0 });
        },

        AllowOrigins(urls) {
            const origins = new Set();
            for (const u of urls || [])
                try {
                    origins.add(new URL(u).origin);
                }
                catch { }
            return url => {
                try {
                    return origins.has(new URL(url).origin);
                }
                catch {
                    return false;
                }
            };
        },

        Set(changes) {
            const t = this;
            Object.assign(t.State, changes);
            const f = t.Opts && t.Opts.OnChange;
            if (f)
                try {
                    f(Object.assign({}, t.State));
                }
                catch (e) {
                    console.error(e);
                }
        },

        async Loop(signal) {
            const t = this;
            let unlock = null;
            //  (held while relaying: keeps Chromium from freezing this page while it's in the background)
            if (navigator.locks)
                navigator.locks.request("sw-relay-" + t.Page, () => new Promise(r => unlock = r)).catch(() => { });
            let failed = 0;
            try {
                while (!signal.aborted) {
                    let w;
                    try {
                        w = await call("Work", { Page: t.Page, WaitMs: 20000, Active: [...t.Requests.keys()] }, signal);
                        failed = 0;
                    }
                    catch (e) {
                        if (signal.aborted)
                            break;
                        if (e.SignIn) {
                            t.Set({ Error: e.message });
                            break;
                        }
                        ++failed;
                        t.Set({ Error: e.message });
                        //  (only after a failure: a hidden page's timers may be slower, the work itself never waits on a timer)
                        await new Promise(r => setTimeout(r, Math.min(15000, 1000 * failed)));
                        continue;
                    }
                    if (!w)
                        continue;
                    for (const id of w.Cancel || []) {
                        const a = t.Requests.get(id);
                        a && a.abort();
                    }
                    for (const r of w.Requests || [])
                        t.Run(r);
                }
            }
            finally {
                unlock && unlock();
                if (t.Stopper && t.Stopper.signal === signal)
                    t.Stop();
            }
        },

        /** Make one request and send its response back */
        async Run(r) {
            const t = this;
            const abort = new AbortController();
            t.Requests.set(r.Id, abort);
            t.Set({ Active: t.Requests.size, Total: t.State.Total + 1 });
            let seq = 0, headSent = false;
            const send = async part => {
                const a = await call("Respond", Object.assign({ Id: r.Id, Page: t.Page, Seq: seq++ }, part));
                if (seq === 1)
                    headSent = true;
                return !(a && a.Stop);
            };
            try {
                if (!t.Opts.Allow(r.Url))
                    throw new Error("This page doesn't allow requests to " + r.Url);    //  SwWeb:no-tr (an error for the server's caller)
                const headers = new Headers();
                const hs = r.Headers || [];
                for (let i = 0; i + 1 < hs.length; i += 2)
                    try {
                        headers.append(hs[i], hs[i + 1]);
                    }
                    catch { }
                const init = { method: r.Method, headers, credentials: "omit", cache: "no-store", redirect: "follow", mode: "cors", signal: abort.signal };
                if (r.Body)
                    init.body = fromBase64(r.Body);
                const u = new URL(r.Url);
                if (location.protocol === "https:" && u.protocol === "http:" && isPrivateHost(u.hostname))
                    init.targetAddressSpace = "local";
                let res;
                try {
                    res = await fetch(r.Url, init);
                }
                catch (e) {
                    //  (a browser that doesn't know the address space value: try without it)
                    if (init.targetAddressSpace && e instanceof TypeError && /enum|targetAddressSpace/i.test(e.message)) {
                        delete init.targetAddressSpace;
                        res = await fetch(r.Url, init).catch(x => { throw new Error(fetchError(r.Url)); });
                    }
                    else if (abort.signal.aborted)
                        throw e;
                    else
                        throw new Error(fetchError(r.Url));
                }
                const rh = [];
                res.headers.forEach((v, k) => rh.push(k, v));
                if (!(await send({ Status: res.status, Headers: rh }))) {
                    abort.abort();
                    return;
                }
                if (!res.body) {
                    await send({ End: true });
                    return;
                }
                //  The body in parts: a part is sent when the previous one was answered (parts grow while the server is busy)
                const reader = res.body.getReader();
                let buf = [], sending = null, stopped = false, failure = null;
                const pump = async () => {
                    try {
                        while (buf.length && !stopped) {
                            const data = concat(buf);
                            buf = [];
                            if (!(await send({ Data: toBase64(data) }))) {
                                stopped = true;
                                abort.abort();
                            }
                        }
                    }
                    catch (e) {
                        stopped = true;
                        failure = e;
                        abort.abort();
                    }
                    finally {
                        sending = null;
                    }
                };
                for (; ;) {
                    let x;
                    try {
                        x = await reader.read();
                    }
                    catch (e) {
                        if (stopped)
                            break;
                        throw e;
                    }
                    if (x.done || stopped)
                        break;
                    if (x.value && x.value.length) {
                        buf.push(x.value);
                        if (!sending)
                            sending = pump();
                    }
                }
                while (sending)
                    await sending;
                if (failure)
                    throw failure;
                if (!stopped)
                    await send(buf.length ? { Data: toBase64(concat(buf)), End: true } : { End: true });
            }
            catch (e) {
                if (!abort.signal.aborted || !headSent)
                    try {
                        await send({ Error: (e && e.message) || String(e) });
                    }
                    catch { }
            }
            finally {
                t.Requests.delete(r.Id);
                t.Set({ Active: t.Requests.size });
            }
        },
    };

    Sw.Relay = {
        Start: opts => R.Start(opts),
        Stop: () => R.Stop(),
        AllowOrigins: urls => R.AllowOrigins(urls),
        get State() {
            return Object.assign({}, R.State);
        },
    };
})();
