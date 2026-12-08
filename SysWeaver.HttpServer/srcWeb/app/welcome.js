/**
 * @file Script of the Welcome page (app/Welcome.html), the first main-menu item when no user is signed in.
 * Loaded with a static `<script defer>` tag after ../sw/core.js and ../sw/ui.js; started by
 * `<body onload="welcomeMain()">`. The page shows the app logo (logo.svg) and the application name (the shell's
 * document title, else stand-alone the name in the templated app/manifest.json via `Sw.Page.AppName()`; Welcome.html is
 * not a server template; stand-alone the tab title is "<app name> - Welcome"); when signing in is possible a short lead text and a large
 * primary "Sign in" button are added, and the logo becomes clickable too. When the browser supports passkeys and the passkey service
 * runs, a "Sign in with passkey" button follows (welcomePasskey; ../auth/Auth.js and ../auth/Passkey.js are loaded on demand).
 * After that, a button for each external login (ex: Janus, Google; welcomeExternal, Api/auth/GetExternalLogins).
 *
 * Globals defined: `welcomeMain`, `welcomeSignIn`, `welcomePasskey`, `welcomeExternal`, `welcomeAppName`.
 * Dependencies: Sw core / ui (`Sw.Page`, `Sw.Net`, `Sw.Url`, `Sw.Fail`, `Sw.el`, `Sw.Button`, `Sw.BadClick`).
 * Navigation: `Sw.Page.Navigate("../auth/Login.html", "_self")`, so the shell gets `IframeNavigating` (history entry,
 * deep link hash) before the content frame navigates.
 */
"use strict";

/**
 * Open the sign in page in this frame (through the shell protocol).
 * @param {Event} [ev] - The click event (clicks with modifier keys are ignored).
 * @returns {void}
 */
function welcomeSignIn(ev) {
    if (Sw.BadClick(ev))
        return;
    Sw.Page.Navigate("../auth/Login.html", "_self");
}

/**
 * Add a large "Sign in with passkey" button after the sign in button when passkeys can be used: the browser supports them
 * (PublicKeyCredential) and the passkey service runs (`Api/HaveService "SysWeaver.MicroService.PassKeyService"`); then
 * ../auth/Auth.js and ../auth/Passkey.js (+ Passkey.css) are loaded on demand. The sign in challenge is fetched ahead, so the
 * browser's passkey prompt opens directly from the click (Safari); a challenge is single use, a new one is fetched after a
 * failure. Signed in: `Sw.Auth.StartPage` (the shell reloads, stand-alone the start page opens). A failure is shown in a line
 * under the buttons (a cancelled prompt shows nothing). Nothing is added when anything is missing.
 * @param {HTMLElement} after - The sign in button.
 * @returns {Promise<void>}
 */
async function welcomePasskey(after) {
    if (!window.PublicKeyCredential)
        return;
    let have = false;
    try {
        have = await Sw.Net.Send(Sw.Url.Root + "Api/HaveService", "SysWeaver.MicroService.PassKeyService", { NoNavigate: true });
    }
    catch {
        //  (no answer: the passkey button is not offered)
    }
    if (!have)
        return;
    const base = Sw.Url.Root + "auth/";
    const auth = await Sw.Net.IncludeJs(null, base + "Auth.js", true);
    if (!auth || !auth.loaded)
        return;
    const [, js] = await Promise.all([
        Sw.Net.IncludeCss(null, base + "Passkey.css", true),
        Sw.Net.IncludeJs(null, base + "Passkey.js", true),
    ]);
    const P = js && js.loaded ? Sw.PassKey : null;
    if (!P || (P.IsSupported && !P.IsSupported()) || (P.IsAvailable && !(await P.IsAvailable())))
        return;
    let challenge = P.SignIn();
    const first = await challenge.Fetch().catch(() => null);
    if (!first || first.error == P.Errors.NotSupported)
        return;
    const status = Sw.el("p.Status", { attrs: { role: "status", "aria-live": "polite" } });
    status.hidden = true;
    const b = new Sw.Button({
        Text: _TF("Sign in with passkey", "Text of the large button on the welcome page that signs in with a passkey (on this device, a phone or a security key)"),
        Title: _TF("Sign in with a passkey: on this device, a phone or a security key", "Tool tip of the button on the welcome page that signs in with a passkey"),
        Icon: "IconUsePasskey", Class: "SignIn SignInPasskey",
        OnClick: async () => {
            status.hidden = true;
            let res = null;
            try {
                res = await challenge.Run();
            }
            catch (e) {
                res = { Error: P.Errors.VerificationFailed, Message: e.message || String(e) };
            }
            if (res && res.Error == 0) {
                status.textContent = _TF("Signed in.", "Text on the welcome page after a passkey sign in succeeded, before the application opens");
                status.className = "Status Ok";
                status.hidden = false;
                await Sw.Auth.StartPage(300);
                return;
            }
            challenge = P.SignIn();
            challenge.Fetch().catch(() => { });
            if (res && res.Error == P.Errors.Cancelled)
                return;
            status.textContent = P.ErrorText(res);
            status.title = (res && res.Message) || "";
            status.className = "Status Error";
            status.hidden = false;
        },
    });
    if (after.isConnected)
        after.after(b.E, status);
}

/**
 * Add a large button for each external login (ex: Janus, Google; `Sw.Auth.ExternalLogins`, Api/auth/GetExternalLogins) in the
 * container `slot`, placed after the sign in button. ../auth/Auth.js is loaded on demand (before the buttons are shown: a pop up must
 * be opened directly from the click, before anything is awaited, or the browser may block it). Signed in: `Sw.Auth.StartPage`
 * (the shell reloads, stand-alone the start page opens); a login without a pop up navigates this window to the provider and the
 * server returns to this page. A failure is shown in a line under the buttons (a cancelled sign in shows nothing).
 * Nothing is added when there are no external logins (or the auth service doesn't run).
 * @param {HTMLElement} slot - The (empty) container to add the buttons to.
 * @returns {Promise<void>}
 */
async function welcomeExternal(slot) {
    const auth = await Sw.Net.IncludeJs(null, Sw.Url.Root + "auth/Auth.js", true);
    if (!auth || !auth.loaded || !Sw.Auth || !Sw.Auth.ExternalLogins)
        return;
    const A = Sw.Auth;
    const logins = await A.ExternalLogins();
    if (!logins.length || !slot.isConnected)
        return;
    const status = Sw.el("p.Status", { attrs: { role: "status", "aria-live": "polite" } });
    status.hidden = true;
    const show = (text, cls, title) => {
        status.textContent = text;
        status.title = title || "";
        status.className = "Status " + cls;
        status.hidden = !text;
    };
    let busy = false;
    for (const l of logins) {
        const b = new Sw.Button({
            Text: l.Text,
            Title: l.Title || l.Text,
            Icon: l.Icon || "login",
            Class: "SignIn SignInExternal",
            OnClick: async () => {
                if (busy)
                    return;
                //  (before anything is awaited: a pop up opened later may be blocked)
                const popup = A.OpenExternalPopup(l);
                busy = true;
                show(A.IsEmbeddedLogin && A.IsEmbeddedLogin(l) ? ""
                    : popup ? _TF("Complete the sign in in the other window ..", "Text on the welcome page while the user signs in using another site (ex: Google) in a pop up window")
                    : _TF("Going to the sign in page ..", "Text on the welcome page while the browser goes to another site (ex: Google) to sign in"), "");
                let r;
                try {
                    r = await A.ExternalLogin(l, popup);
                }
                catch (e) {
                    r = { Succeeded: false, Error: "failed", Message: e.message || String(e) };
                }
                finally {
                    busy = false;
                }
                if (r.Succeeded) {
                    show(_TF("Signed in.", "Text on the welcome page after a sign in using another site (ex: Google) succeeded, before the application opens"), "Ok");
                    await A.StartPage(300);
                    return;
                }
                show(A.ExternalLoginErrorText(r.Error), "Error", r.Message);
            },
        });
        slot.append(b.E);
    }
    slot.append(status);
}

/**
 * The application name: the title of the shell (the templated index.html title, kept as `SysWeaverAppTitle`) when
 * this page is shown in a same origin shell, else null.
 * @returns {string|null} The name.
 */
function welcomeAppName() {
    try {
        const t = window.top.SysWeaverAppTitle;
        return (typeof t === "string" && t.trim()) ? t.replace(/\s+/g, " ").trim() : null;
    }
    catch {
        return null;
    }
}

/**
 * Page entry point (body onload): shows the loader, shows the application name and probes
 * `Api/auth/GetUserSalt("dummy")` to detect whether signing in is available (a missing auth service, 404, means no
 * and is not an error). If it is: the logo gets a click handler, a lead text and a large primary "Sign in" button are
 * added below the name and the button is focused.
 * @returns {Promise<void>}
 */
async function welcomeMain() {
    const done = Sw.Page.Loading();
    let button = null;
    //  The shell title, else (stand-alone, or the shell not ready yet) the name in the templated app/manifest.json
    const name = welcomeAppName() || await Sw.Page.AppName();
    const h = document.querySelector("h1.AppName");
    if (h) {
        if (name)
            h.textContent = name;
        else
            h.remove();
    }
    //  Stand-alone (a bookmark, the PWA): the tab names the app too
    if (name && !Sw.Page.IsEmbedded)
        document.title = name + " - " + _TF("Welcome", "Title of the welcome page shown before signing in (browser tab, after the application name)");
    try {
        let canSignIn = false;
        try {
            canSignIn = !!await Sw.Net.Send(Sw.Url.Root + "Api/auth/GetUserSalt", "dummy");
        }
        catch (e) {
            if (e.Status !== 404)
                throw e;
        }
        if (!canSignIn)
            return;
        const tip = _TF("Sign in", "The tool tip description of a button that when clicked will open the login/sign in dialog");
        const logo = document.querySelector("img.Logo");
        logo.title = tip;
        logo.classList.add("Click");
        logo.addEventListener("click", welcomeSignIn);
        const lead = Sw.el("p.Lead", { text: _TF("Sign in to continue.", "Text on the welcome page above the sign in button") });
        const b = new Sw.Button({
            Text: _TF("Sign in", "Text of the large button on the welcome page that opens the sign in page"),
            Icon: "login", Kind: "primary", Title: tip, Class: "SignIn",
            OnClick: (x, ev) => welcomeSignIn(ev),
        });
        button = b.E;
        //  (external logins go in their own container, so they stay after the passkey button whichever answers first)
        const external = Sw.el("div.SignInExternals");
        (h && h.isConnected ? h : logo).after(lead, button, external);
        //  (not awaited: the passkey and external buttons follow when the services answer, the page is usable at once)
        welcomePasskey(button).catch(e => console.warn("Welcome: passkey sign in not offered: " + (e.message || e)));
        welcomeExternal(external).catch(e => console.warn("Welcome: external sign in not offered: " + (e.message || e)));
    }
    catch (e) {
        Sw.Fail(e.message || String(e));
    }
    finally {
        done();
    }
    //  Focus after the loader released the focus trap (Enter signs in; no focus ring until the keyboard is used: a ring on load looked like an error)
    if (button)
        button.focus({ focusVisible: false });
}