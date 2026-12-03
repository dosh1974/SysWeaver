/**
 * @file SimpleAuth.js - the SimpleAuthorizer pages of SysWeaver.Auth.Core (served as auth/SimpleAuth.js).
 *
 * Entry points (globals, body onload; also on `Sw.SimpleAuth`):
 *  - pwdGenMain (auth/index.html, menu Admin/GenPwd; a Sw.PageLayout form page with Sw.Card + Sw.TextBox + Sw.Form):
 *    enter a user name and a password (generator, the
 *    server's fixed policy, leak check) and get the configuration line "user : $s1$iterations$salt$storedKey" (a SCRAM verifier of
 *    b64(sha256(password|salt)), see ScramVerifier in Scram.cs, PBKDF2 parameters from Api/debug/simpleAuth/GetVerifierParams) with the
 *    per user salt of Api/debug/simpleAuth/GetAuthSalt; copy button.
 *  - keyManMain (auth/KeyMan.html, menu Admin/KeyMan "API keys", only for an API key manager that can't open the Accounts page; the others
 *    manage the keys on the Accounts page): a Sw.PageLayout "fill" page with the data table Api/simpleAuth/ApiKeysTable (the card
 *    "apikey" of auth/cards.html): every key with its tokens, allowed addresses, created time, creator and the creator's address, and sessions;
 *    never the key itself. Row actions: "Copy key", "Copy basic authentication value", "Copy authorization header" and "Show key" (client actions
 *    "!simpleAuthKeyCopy:<name>" / "!simpleAuthKeyCopyBasic:<name>" / "!simpleAuthKeyCopyHeader:<name>" / "!simpleAuthKeyShow:<name>",
 *    they read the "name:key" with GetApiKey; Show is a dialog with the key, Copy and Download a credentials file "<name>_<AppName>.txt"),
 *    "Change tokens" ("!simpleAuthKeyTokens:<name>:<tokens>", SetApiKeyTokens: at least one, each "service" or "service_<scope>"), "Allowed
 *    addresses" ("!simpleAuthKeyAddresses:<name>:<addresses>", SetApiKeyAddresses, empty = any address) and "Remove" (RemoveApiKeyRow with the
 *    row token, confirmed). Header action "Create API key" (dialog: name of letters, digits, '_', '-' and the tokens, prefilled with the
 *    default of ApiKeysSupported; the new key is copied to the clipboard). The copy announcement and tool tips never show the secret
 *    ('The API key "name"'; only a create shows a toast).
 *  - userManMain (auth/UserMan.html, menu Admin/UserMan "Accounts"; for a user manager or an API key manager, StoredUsersSupported /
 *    ApiKeysSupported): a Sw.PageLayout "fill" page with the tabs "Accounts" (the data table Api/debug/simpleAuth/UsersTable: every user and
 *    API key with its kind Config / File / Stored / ApiKey (a tag with the kind's icon and colour), created time, sessions and passkeys; the
 *    card "user" of auth/cards.html shows the user picture and the kind under the name; the stored users have the row actions "Change tokens"
 *    (the client action "!simpleAuthTokens:<name>:<tokens>", Sw.Cells.ClientActions: the tokens dialog, SetStoredUserTokens) and "Remove"
 *    (RemoveStoredUserRow with the row token), hidden when the user has tokens the caller doesn't have; the API keys have "Copy key", "Change
 *    tokens", "Show key", "Allowed addresses" (the client actions of keyManMain, registerKeyActions) and "Remove" (RemoveApiKeyRow with the
 *    row token) when the caller may manage API keys)
 *    and "Invitations" (Api/debug/simpleAuth/InvitesTable, row action Remove; only when InvitesSupported > 0, made when shown, the count as the
 *    tab badge). Header actions: "Create API key" (an API key manager: the create dialog of keyManMain), "Add user" (dialog: the user line "username : $s1$..." of the Generate password hash page, the tokens and an
 *    optional domain) and "Invite user" (a dialog with an optional forced user name, the tokens and the domain; the tokens and the domain are
 *    remembered in the session storage, a Reset icon button clears them; CreateInvite returns a token, the link
 *    "<site>/auth/accept.html?t=<token>" is copied to the clipboard).
 *  - acceptMain (auth/accept.html?t=<token>): accept an invitation (GetInviteInfo): a user name (read only when forced), the domain and the
 *    tokens (read only, when there are any) and a new password (policy, generator, leak check); AcceptInvite gets the SCRAM verifier (never
 *    the password) and signs the new user in. When the invitation allows passkeys (GetInviteInfo Passkeys), the passkey service runs
 *    (Sw.AuthUi.LoadPassKeys) and the browser supports them, a Password / Passkey choice is shown: with Passkey there is no password field,
 *    CheckInvite checks the invitation and the name, then Sw.PassKey.NewAccount("<token>:<name>") creates the passkey and the passkey service
 *    adds the user without a password and signs it in.
 *  - myPasswordMain (auth/MyPassword.html, menu User/AddMyPassword "Add a password" or User/MyPassword "Change password", only for a signed in built-in user): the new password with
 *    "Change password" ("Add password" without one; enabled once it follows the rules) and "Remove password" (with a password; enabled with a
 *    passkey; confirmed). Either button then confirms who the user is: with a passkey (Sw.PassKey.Verify, the proof of the passkey service;
 *    a user that forgot its password, or has none: then the browser prompt opens at once) or in a dialog with the current password (its SCRAM
 *    stored key, made with the salt and iterations of the current verifier) and "Use a passkey". GetOwnPassword gives the state and the SCRAM
 *    parameters, the new password is sent as a verifier (SetOwnPassword, RemoveOwnPassword). The other sessions of the user are signed out,
 *    this one stays signed in; the page then shows the new state.
 *
 * Loading: classic `defer` scripts ../sw/core.js, ../sw/ui.js, Auth.js, AuthUi.js (MicroService.Auth, same auth/
 * folder at runtime), SimpleAuth.js (UserMan.html and KeyMan.html also ../edit/Edit.js and ../explore/table.js for Sw.Table). Styles: Auth.css, SimpleAuth.css.
 * Server: Api/debug/simpleAuth/{GetAuthSalt, GetVerifierParams, GetPasswordPolicy, UsersTable, InvitesTable, RemoveInvite}, Api/simpleAuth/{ApiKeysSupported,
 * AppInfo, GetApiKeys, GetApiKey, ApiKeysTable, AddApiKey, RemoveApiKey, RemoveApiKeyRow, SetApiKeyAddresses, SetApiKeyTokens, StoredUsersSupported, AddStoredUser, RemoveStoredUserRow,
 * SetStoredUserTokens, InvitesSupported, CreateInvite, GetInviteInfo, CheckInvite, AcceptInvite, GetOwnPassword, SetOwnPassword, RemoveOwnPassword};
 * the passkey service (auth/Passkey.js) for a new user with a passkey.
 */
(function () {
    "use strict";

    const Sw = window.Sw;
    const A = Sw.Auth;
    const U = Sw.AuthUi;
    const el = Sw.el;

    /**
     * Api urls.
     * @param {string} name Method.
     * @returns {string} Url under Api/simpleAuth/.
     */
    const keyApi = name => Sw.Url.Root + "Api/simpleAuth/" + name;
    /**
     * Debug api urls.
     * @param {string} name Method.
     * @returns {string} Url under Api/debug/simpleAuth/.
     */
    const dbgApi = name => Sw.Url.Root + "Api/debug/simpleAuth/" + name;

    /**
     * Turn an auth card page into a Design v2 tool page (Design v2, PORTING.md B10): the page column (main.auth-page) becomes a form page
     * (.sw-page-form, class auth-tool) with a left aligned page header (Sw.PageHeader: title, one line description, actions) above
     * the card; the big centered page icon is hidden (the header names the page).
     * @param {object} page The AuthUi page.
     * @param {string} title The page title (h1).
     * @param {string} desc The one line description.
     * @param {Array<HTMLElement>} [actions] Header actions (buttons, right aligned; at most one primary).
     * @returns {object} The header (Sw.PageHeader).
     */
    function toolPage(page, title, desc, actions) {
        //  The shared form page layout of AuthUi (MicroService.Auth, AuthPage.SetHeader); the local version below when AuthUi.js has no SetHeader
        if (typeof page.SetHeader === "function")
            return page.SetHeader({ Title: title, Description: desc, Actions: actions || [] });
        page.E.classList.add("sw-page-form", "auth-tool");
        page.IconWrap.hidden = true;
        const h = Sw.PageHeader({ Title: title, Description: desc, Actions: actions || [] });
        page.E.prepend(h.E);
        return h;
    }
    const post = { Post: true, Reload: true };

    /**
     * The SCRAM verifier of a legacy hash: "$s1$" + iterations + "$" + b64(salt) + "$" + b64(SHA256(HMAC(PBKDF2(hash|binding), "Client Key"))),
     * with a random 16 byte salt (see ScramVerifier in Scram.cs). The verifier can't be used to sign in.
     * @param {string} hash The legacy hash (b64(sha256(password|salt))).
     * @param {{Iterations:number, Binding:string}} vp The parameters (GetVerifierParams, or the Iterations and Binding of GetInviteInfo).
     * @returns {Promise<string>} The verifier.
     */
    async function makeVerifier(hash, vp) {
        const s = new Uint8Array(16);
        crypto.getRandomValues(s);
        const it = vp.Iterations | 0;
        const salted = await A.Pbkdf2(Sw.Util.Utf8Encode(hash + "|" + (vp.Binding || "")), s, it);
        const storedKey = Sw.Util.Sha256Sync(A.Hmac256(salted, Sw.Util.Utf8Encode("Client Key")));
        return "$s1$" + it + "$" + Sw.Util.Base64Encode(s) + "$" + Sw.Util.Base64Encode(storedKey);
    }

    /** The maximum length of a user name (AuhorizationLimits.MaxUserNameLength). */
    const maxUserNameLength = 128;

    /** The maximum length of a domain (AuhorizationLimits.MaxDomainName). */
    const maxDomainLength = 256;

    /**
     * The problem with a user name (SimpleAuthorizer.ValidateName): no ':' or '|', may not start with '#' or "//", at most 128 chars.
     * @param {string} v The typed name.
     * @param {boolean} [required] An empty name is a problem.
     * @returns {string|null} The reason, null if valid.
     */
    function userNameError(v, required) {
        v = A.Trim(v || "");
        if (!v)
            return required ? _TF("Enter a user name.", "Message at the user name field when it is empty") : null;
        if (v.length > maxUserNameLength)
            return _T("A user name can have at most {0} characters.", maxUserNameLength, "Message at a user name field when the name is too long, {0} is the maximum number of characters");
        if (/[:|]/.test(v))
            return _TF("A user name may not have \":\" or \"|\".","Message at a user name field when the name has a character that isn't allowed");
        if (v.startsWith("#") || v.startsWith("//"))
            return _TF("A user name may not start with \"#\" or \"//\".","Message at a user name field when the name starts with characters that aren't allowed");
        return null;
    }

    /**
     * A domain field (optional, at most 256 chars).
     * @param {object} [o] { Value, OnInput (field) }.
     * @returns {object} The field (U.Field).
     */
    function domainField(o) {
        o = o || {};
        const f = new U.Field(null, {
            Label: _TF("Domain", "The label of a text field with the optional (application specific) domain of a user"),
            Placeholder: _TF("None", "The place holder text of the optional domain field of a user (empty means no domain)"),
            Hint: _TF("Optional, an application specific domain of the user.", "The tool tip description of the optional domain field of a user"),
            AutoComplete: "off", MaxLength: maxDomainLength,
            OnInput: o.OnInput,
        });
        f.Set(o.Value || "", true);
        return f;
    }

    // ------------------------------------------------------------------ password hash generator

    /**
     * auth/index.html: generate a SimpleAuthorizer user line. A Design v2 form page (Sw.PageLayout "form"): a "User" card (Sw.TextBox
     * user name and password with show / hide, the policy rules listed under the password, a "Generate password" button, the leak
     * check as a badge) checked by Sw.Form (messages under the fields, no toast), and a "Configuration line" card with the result in
     * code type and a Copy action in the card head (an "empty" token until the input is valid).
     * @returns {Promise<void>}
     */
    async function pwdGenMain() {
        Sw.Session.IgnoreUserChanges();
        document.body.classList.add("sw-root");
        const remover = Sw.Page.Loading();
        try {
            const page = Sw.PageLayout({
                Type: "form",
                Title: _TF("Generate password hash", "Title of the page that computes the configuration line (user name and password hash) of a SimpleAuthorizer user"),
                Description: _TF("Compute the line of a user for the SimpleAuthorizer configuration. The password itself is not stored.", "One line description below the title of the password hash generator page"),
                Class: "auth-hashgen",
            });
            const policy = await Sw.Net.Get(dbgApi("GetPasswordPolicy"));
            const touched = { user: false, pwd: false };
            const user = new Sw.TextBox({
                Label: _TF("Username", "The label of a user input field where the user should enter their user name"),
                Placeholder: _TF("User name, ex: anna", "The place holder text of the user name field of the password hash generator (an example, not an error)"),
                AutoComplete: "off", SpellCheck: false,
                OnInput: () => { touched.user = true; update(); },
            });
            const pwd = new Sw.TextBox({
                Label: _TF("Password", "The label of a user input field where the user should enter a new password"),
                Placeholder: _TF("Enter a password", "The tool tip and placeholder description of a user text input box where the user should eneter a new password"),
                Type: "password", Reveal: true, AutoComplete: "new-password",
                OnInput: () => { touched.pwd = true; update(); },
            });
            user.Input.name = "hash-user";
            pwd.Input.name = "hash-password";
            //  The policy rules stay visible under the password (a reminder, not hidden in a tool tip)
            const rules = String(A.PolicyText(policy) || "").split("\n- ").slice(1);
            const rulesE = el("ul.auth-hashgen-rules", { attrs: { "aria-label": _TF("Password policy", "The title of a section that describes requirements for a user defined password") } }, ...rules.map(r => el("li", { text: r })));
            const leakE = el("div.auth-hashgen-leak", { attrs: { role: "status", "aria-live": "polite" } });
            const gen = new Sw.Button({
                Text: _TF("Generate password", "Button of the password hash generator that fills in a new random password (and copies it to the clipboard)"),
                Icon: "wand", Kind: "secondary",
                Title: _TF("Generate a new random password and copy it to the clipboard", "Tool tip description of a button that when pressed will generated a random safe password in the input field and also copy it to the clipboard"),
                OnClick: async () => {
                    const v = A.GeneratePassword(policy || undefined);
                    pwd.Set(v);
                    touched.pwd = true;
                    update();
                    await Sw.Clipboard.Copy(v, { Generic: true });
                },
            });
            const form = Sw.Form({
                Fields: [
                    { Name: "user", Control: user, Required: _TF("Enter a user name.", "Message under the user name field of the password hash generator when it is empty") },
                    { Name: "pwd", Control: pwd, Required: _TF("Enter a password.", "Message under the password field of the password hash generator when it is empty"), Validate: v => A.CheckPolicy(A.Trim(v), policy) || null },
                ],
            });
            page.Add(Sw.Card({
                Title: _TF("User", "Title of the card with the user name and password inputs of the password hash generator"),
                Body: el("div.auth-hashgen-form", null, user.E, el("div.auth-hashgen-pwd", null, pwd.E, rulesE), el("div.auth-hashgen-tools", null, gen.E, leakE)),
            }));
            const lineE = el("code.auth-hashgen-line", { attrs: { "data-empty": _TF("empty", "Token shown instead of the configuration line of the password hash generator while the input is not valid") } });
            const copy = new Sw.Button({
                Text: _TF("Copy", "Button in the head of the configuration line card of the password hash generator that copies the line"),
                Icon: "copy", Kind: "secondary",
                Title: _TF("Copy the password hash to the clipboard", "Tool tip description of a button placed inside a text input box that when clicked will copy the text to the clipboard"),
                OnClick: () => Sw.Clipboard.Copy(lineE.textContent),
            });
            page.Add(Sw.Card({
                Title: _TF("Configuration line", "Title of the card with the result of the password hash generator: the line for the SimpleAuthorizer configuration"),
                Sub: _TF("user : hash", "Sub title of the result card of the password hash generator: the format of the line"),
                Actions: [copy],
                Body: [lineE, el("p.auth-hashgen-note", { text: _TF("Add this line to the Users of the SimpleAuthorizer configuration.", "Note under the result of the password hash generator") })],
            }));
            /**
             * Show the result line (empty: the "empty" token, the copy button disabled).
             * @param {string} v The line.
             * @param {boolean} [busy] Still computing.
             */
            const show = (v, busy) => {
                lineE.textContent = v || "";
                lineE.classList.toggle("auth-hashgen-empty", !v);
                lineE.classList.toggle("auth-hashgen-busy", !!busy);
                copy.SetDisabled(!v || !!busy, busy
                    ? _TF("The hash is still being computed", "Reason of the disabled Copy button of the password hash generator while the hash is computed")
                    : _TF("Enter a user name and a valid password first", "Reason of the disabled Copy button of the password hash generator while there is no result"));
            };
            let salt = null;
            let saltUser = null;
            //  GetVerifierParams: {Iterations, Binding}
            let vparams = null;
            let seq = 0;
            let leakSeq = 0;
            /** @type {string|null} The password whose leak check is running or shown (no new request for it). */
            let leakLast = null;
            /**
             * The leak check of a valid password as a badge next to the generate button, at once on every change of the password (the
             * the same password as the shown or running check makes no new request; newest wins).
             * @param {string} p The password.
             * @returns {Promise<void>}
             */
            const leak = async p => {
                if (p === leakLast)
                    return;
                leakLast = p;
                const my = ++leakSeq;
                const wait = A.LeakText(null);
                leakE.replaceChildren(Sw.Badge(wait.Text, "info", wait.Title));
                const r = await A.CheckLeak(p);
                if (my !== leakSeq)
                    return;
                const lt = A.LeakText(r);
                leakE.replaceChildren(...(lt.Text ? [Sw.Badge(lt.Text, lt.Kind || null, lt.Title)] : []));
            };
            /**
             * Validate (messages only under the fields the user touched) and compute the hash line (newest call wins).
             * @returns {Promise<void>}
             */
            async function update() {
                const my = ++seq;
                const u = A.Trim(user.Get());
                const p = A.Trim(pwd.Get());
                const uErr = u ? null : _TF("Enter a user name.", "Message under the user name field of the password hash generator when it is empty");
                const pErr = p ? A.CheckPolicy(p, policy) : _TF("Enter a password.", "Message under the password field of the password hash generator when it is empty");
                form.SetError("user", touched.user ? uErr : null);
                form.SetError("pwd", touched.pwd && p ? pErr : null);
                //  The leak check runs for a valid password once a user name is entered
                if (u && p && !pErr && !(A.LeakCheckIsOff && A.LeakCheckIsOff()))
                    leak(p);
                else {
                    ++leakSeq;
                    leakLast = null;
                    leakE.replaceChildren();
                }
                if (uErr || pErr) {
                    show("");
                    return;
                }
                show(_TF("Computing..", "A message shown to the user while a new password hash is computed"), true);
                if (u !== saltUser) {
                    try {
                        salt = await Sw.Net.Send(dbgApi("GetAuthSalt"), u, post);
                        saltUser = u;
                    }
                    catch (e) {
                        if (my === seq) {
                            show("");
                            Sw.Fail(_TF("Failed to get user salt.", "An error message that is displayed when the backend failed to provide a salt") + "\n" + Sw.ErrorMessage(e));
                        }
                        return;
                    }
                }
                if (!vparams) {
                    try {
                        vparams = await Sw.Net.Send(dbgApi("GetVerifierParams"), null, post);
                    }
                    catch (e) {
                        if (my === seq) {
                            show("");
                            Sw.Fail(_TF("Failed to get the password hashing parameters.", "An error message that is displayed when the backend failed to provide the password hashing parameters") + "\n" + Sw.ErrorMessage(e));
                        }
                        return;
                    }
                }
                const hash = await A.PasswordHash(p, salt);
                const line = await makeVerifier(hash, vparams);
                if (my === seq)
                    show(u + " : " + line);
            }
            await update();
            user.Focus();
        }
        catch (e) {
            console.error(e);
            Sw.Fail(Sw.ErrorMessage(e));
        }
        finally {
            remover();
        }
    }

    // ------------------------------------------------------------------ api keys

    /**
     * True if API keys can be managed here (else a fail toast: not supported / not authorized).
     * @param {function(*):void} [onDenied] Called instead of the fail toast when the user's role doesn't allow it (a refused
     * request, Sw.Access.IsDenied), ex: to show the shared "not allowed" state.
     * @returns {Promise<string|false>} The tokens of a new key when none are given (ex: "service", truthy), false if API keys can't be managed.
     */
    async function isApiKeysSupported(onDenied) {
        try {
            const def = await Sw.Net.Get(keyApi("ApiKeysSupported"));
            if (def)
                return String(def);
            Sw.Fail(_TF("Can't manage API keys for this service!", "An error message that is displayed if the back end service doesn't allow API key management"), 20000);
        }
        catch (e) {
            if ((typeof onDenied === "function") && Sw.Access && Sw.Access.IsDenied(e)) {
                onDenied(e);
                return false;
            }
            Sw.Fail(_TF("Not authorized to manage API keys!", "An error message that is displayed if the current session isn't authorized to manage API keys") + "\n" + Sw.ErrorMessage(e), 20000);
        }
        return false;
    }

    /**
     * Ask and remove an API key.
     * @param {string} name Key name.
     * @returns {Promise<boolean>} True if removed.
     */
    async function removeApiKey(name) {
        //  Cancel ("No, keep it!") has the focus, so Enter or Escape never removes the key.
        //  The text is three translatable sentences joined by line breaks (one literal with both quote kinds and \n is not
        //  translated after minification)
        //  SwWeb:allow-design (the wording of this confirmation is the owner's choice)
        if (!await Sw.Dialog.Confirm(
            _TF("Remove key", "The title of a confirmation dialog that is shown when a user wants to remove an API key"),
            _T("The key \"{0}\" will be removed!", name, "First line of the text of a confirmation dialog that is shown when a user wants to remove an API key. {0} is replaced with the name (identifier) of the API key") + "\n" +
            _TF("Services and scripts that use it stop working at once, and a removed key can't be restored.", "Second line of the text of a confirmation dialog that is shown when a user wants to remove an API key: the consequence (a key is not a password)") + "\n\n" +
            _TF("Are you sure?", "Last line of the text of a confirmation dialog that is shown when a user wants to remove an API key"),
            _TF("Yes, remove it!", "The text of a button on a confirmation dialog that when pressed will remove an API key"),
            {
                CancelText: _TF("No, keep it!", "The text of a button on a confirmation dialog that when pressed will close the dialog without any action"),
                Danger: true, OkIcon: "IconCancel", CancelIcon: "IconOk",
                OkTitle: _TF("Remove the API key forever!", "The tool tip description of a button on a confirmation dialog that when pressed will remove an API key"),
                CancelTitle: _TF("I'm not ready to take the blame for this", "The tool tip description of a button on a confirmation dialog that when pressed will close the dialog without any action"),
            }))
            return false;
        try {
            const ok = !!(await Sw.Net.Send(keyApi("RemoveApiKey"), name, post));
            if (ok)
                closeCopyToast(name);
            return ok;
        }
        catch (e) {
            Sw.Fail(e.message || String(e));
            return false;
        }
    }

    /**
     * Keep only letters, digits, '_' and '-'.
     * @param {string} v Typed text.
     * @returns {string} The valid key name.
     */
    function cleanKeyName(v) {
        let o = "";
        for (const c of v)
            if (Sw.Format.IsLetter(c) || (c >= "0" && c <= "9") || c === "_" || c === "-")
                o += c;
        return o;
    }

    /** @type {Map<string, {Close: function():void}>} Key name -> the visible "Key copied" toast (closed when the key is removed). */
    const copyToasts = new Map();

    /**
     * Copy a "name:key" to the clipboard. The announcement names the key, never the secret; a toast (msg) only after a create, closed when the key is removed.
     * @param {string} kv "name:key".
     * @param {string} [msg] A toast text (none by default: the copy button confirms in place).
     * @returns {Promise<boolean>} True when copied.
     */
    async function copyKey(kv, msg) {
        const name = kv.substring(0, kv.indexOf(":"));
        //  What: the announcement names the key, never its value (UX guide SEC-1); the copy button confirms in place (INP-31), so a
        //  row copy shows no toast; only the create dialog (closed by then) says it in a toast
        const ok = await Sw.Clipboard.Copy(kv, { Toast: false, What: _T('The API key "{0}"', name, "What was copied, in the announcement after an API key was copied (the key itself is never read out). {0} is the name of the key") });
        if (!ok) {
            Sw.Fail(_TF("Failed to copy the key to the clipboard.", "Error message when an API key could not be copied to the clipboard"), null, true);
            return false;
        }
        copyToasts.get(name)?.Close();
        if (msg)
            copyToasts.set(name, Sw.Info(msg, null, true));
        return true;
    }

    /**
     * The value of a basic authorization header made from a key: the key is "name:key", the user and password of basic authentication.
     * @param {string} kv "name:key".
     * @returns {string} "Basic [Base64(name:key)]" (UTF-8 then base64).
     */
    const basicValue = kv => "Basic " + btoa(Array.from(new TextEncoder().encode(kv), b => String.fromCharCode(b)).join(""));

    /**
     * Copy a value made from a key to the clipboard: the basic authentication value or the authorization header (as on the MCP debug page).
     * The announcement names the key, never the secret (the copy button confirms in place).
     * @param {string} kv "name:key".
     * @param {boolean} header True: the http header "Authorization: Basic ...", else the value "Basic ...".
     * @returns {Promise<boolean>} True when copied.
     */
    async function copyKeyAuth(kv, header) {
        const name = kv.substring(0, kv.indexOf(":"));
        const value = basicValue(kv);
        const ok = await Sw.Clipboard.Copy(header ? "Authorization: " + value : value, {
            Toast: false,
            What: header
                ? _T('The authorization header of the API key "{0}"', name, "What was copied, in the announcement after the http authorization header of an API key was copied (the key itself is never read out). {0} is the name of the key")
                : _T('The basic authentication value of the API key "{0}"', name, "What was copied, in the announcement after the basic authentication value (Basic and the base64 encoded key) of an API key was copied (the key itself is never read out). {0} is the name of the key"),
        });
        if (!ok)
            Sw.Fail(_TF("Failed to copy to the clipboard.", "Error message when a value made from an API key could not be copied to the clipboard"), null, true);
        return ok;
    }

    /**
     * The reason of the disabled Create key button.
     * @returns {string} The text.
     */
    const noKeyName = () => _TF("Enter the name of the service first", "Reason of the disabled Create key button of the create API key dialog while the name is empty");

    /**
     * Close the "Key copied" toast of a (removed) key.
     * @param {string} name Key name.
     */
    function closeCopyToast(name) {
        copyToasts.get(name)?.Close();
        copyToasts.delete(name);
    }

    /** The maximum length of a token (SimpleAuthorizer.MaxApiKeyTokenLength). */
    const maxTokenLength = 64;

    /**
     * Normalize a comma separated token list as the server does: trimmed, lower case, no empty entries or duplicates, sorted.
     * @param {string} v The typed list.
     * @returns {string[]} The tokens.
     */
    function normTokens(v) {
        const t = [...new Set(String(v || "").split(",").map(x => x.trim().toLowerCase()).filter(x => x))];
        t.sort();
        return t;
    }

    /**
     * A token list for display: "a, b", or "none" for an empty list.
     * @param {string} v The stored list ("a,b").
     * @returns {string} The text.
     */
    const tokensText = v => normTokens(v).join(", ") || _TF("none", "Shown instead of the tokens of a stored user that has no tokens (any signed in user pages only)");

    /**
     * The problem with the tokens of an API key (SimpleAuthorizer.NormalizeApiKeyTokens): at least one, each "service", "service_<scope>"
     * (scope: letters, digits, '_', '-', '.') or "*" (any signed in user), at most 64 chars.
     * @param {string} v The typed list.
     * @returns {string|null} The reason, null if valid.
     */
    function apiKeyTokensError(v) {
        const t = normTokens(v);
        if (!t.length)
            return _TF("An API key needs at least one token: \"service\", \"service_\" followed by a scope, or \"*\".", "Message at the tokens field of an API key when it is empty (service, service_ and * are literal token names, not translated)");
        for (const x of t)
            if ((x.length > maxTokenLength) || !/^(\*|service(_[a-z0-9_.-]+)?)$/.test(x))
                return _T("\"{0}\" isn't allowed: a token is \"service\", \"service_\" followed by letters, digits, \"_\", \"-\" or \".\", or \"*\" (any signed in user).", x, "Message at the tokens field of an API key when a token is invalid, {0} is the invalid token (service, service_ and * are literal token names, not translated)");
        return null;
    }

    /**
     * The problem with the tokens of a stored user (SimpleAuthorizer.NormalizeUserTokens): no ':', '|' or spaces in a token, at most 64 chars.
     * @param {string} v The typed list.
     * @returns {string|null} The reason, null if valid.
     */
    function userTokensError(v) {
        for (const x of normTokens(v))
            if ((x.length > maxTokenLength) || /[:|\s]/.test(x))
                return _T("\"{0}\" isn't allowed: a token can't have spaces, \":\" or \"|\".", x, "Message at the tokens field of a stored user when a token is invalid, {0} is the invalid token");
        return null;
    }

    /**
     * A tokens field (comma separated) that shows the problem of the typed list at the field.
     * @param {object} o { Label, Placeholder, Hint, Value, Check (list => reason or null), OnState (reason or null) }.
     * @returns {object} The field (U.Field).
     */
    function tokensField(o) {
        const f = new U.Field(null, {
            Label: o.Label || _TF("Tokens", "The label of a text field with the comma separated tokens (roles) of an API key or a user"),
            Placeholder: o.Placeholder,
            Hint: o.Hint,
            AutoComplete: "off", MaxLength: 2000,
            OnInput: x => {
                const err = o.Check(x.Get());
                x.Box.SetError(err);
                o.OnState && o.OnState(err);
            },
        });
        f.Set(o.Value || "", true);
        return f;
    }

    /**
     * A dialog that edits a token list and saves it (the server's refusal is shown at the field).
     * @param {object} o { Title, Text, Label, Hint, Value (current "a,b"), Check (list => reason or null), Save (async tokens => void) }.
     * @returns {Promise<boolean>} True if saved.
     */
    async function editTokens(o) {
        let changed = false;
        /** @type {Sw.Button|null} */
        let ok = null;
        const field = tokensField({
            Label: o.Label, Hint: o.Hint, Value: normTokens(o.Value).join(", "), Check: o.Check,
            OnState: err => ok && ok.SetDisabled(!!err, err),
        });
        const save = async () => {
            if (o.Check(field.Get()))
                return false;
            field.SetReadOnly(true);
            try {
                await o.Save(normTokens(field.Get()).join(","));
                changed = true;
                d.Close(true);
                return;
            }
            catch (e) {
                field.Box.SetError(e.message || String(e));
            }
            field.SetReadOnly(false);
            return false;
        };
        field.Input.addEventListener("keydown", e => {
            if (e.key === "Enter" && Sw.IsPureEvent(e)) {
                e.preventDefault();
                ok.Click();
            }
        });
        const buttons = [
            { Text: _TF("Cancel", "The text of a button on a dialog that when pressed will close the dialog without performing the action"), Value: false },
            {
                Text: _TF("Save", "The text of a button that saves the tokens of an API key or a user"),
                Icon: "IconOk", Kind: "primary", Close: false,
                OnClick: () => save(),
            },
        ];
        const d = Sw.Dialog.Open({
            Title: o.Title,
            Content: el("div.auth-dialog", null, el("p.sw-dialog-text", { text: o.Text }), field.E),
            Buttons: buttons,
            Focus: field.Input,
        });
        ok = buttons[1].Button;
        const err = o.Check(field.Get());
        if (err)
            ok.SetDisabled(true, err);
        await d.Result;
        return changed;
    }

    /**
     * The tokens dialog of an API key (SetApiKeyTokens).
     * @param {string} keyName The name of the key.
     * @param {string} current The current tokens ("service,service_x").
     * @returns {Promise<boolean>} True if changed.
     */
    const editApiKeyTokens = (keyName, current) => editTokens({
        Title: _T("Tokens of \"{0}\"", keyName, "Title of the dialog where the tokens of an API key are edited, {0} is the name of the key"),
        Text: _TF("The key only reaches what requires one of its tokens. \"service\" reaches the service APIs, \"service_<scope>\" only the APIs of that scope.", "Text of the tokens dialog of an API key (service and service_<scope> are literal token names, not translated)"),
        Hint: _TF("Comma separated, ex: service, service_translate", "The tool tip description of the tokens field of an API key (the example tokens are literal, not translated)"),
        Value: current,
        Check: apiKeyTokensError,
        Save: t => Sw.Net.Send(keyApi("SetApiKeyTokens"), { Name: keyName, Tokens: t }, post),
    });

    /**
     * The "allowed addresses" dialog of an API key (SetApiKeyAddresses): a comma separated list of addresses / networks, empty = any address.
     * @param {string} keyName The name of the key.
     * @param {string} current The current list ("" = any address).
     * @returns {Promise<boolean>} True if changed.
     */
    async function editApiKeyAddresses(keyName, current) {
        let changed = false;
        const addr = new U.Field(null, {
            Label: _TF("Allowed addresses", "The label of a text field with the client addresses (IP addresses or networks) that may use an API key"),
            Placeholder: _TF("Any address", "The place holder text of the allowed addresses field of an API key (empty means any address)"),
            Hint: _TF("Comma separated IP addresses or networks, ex: 10.0.0.5, 192.168.1.0/24. Empty allows any address.", "The tool tip description of the allowed addresses field of an API key"),
            AutoComplete: "off", MaxLength: 2000,
        });
        addr.Set(current || "", true);
        const save = async () => {
            addr.SetReadOnly(true);
            try {
                await Sw.Net.Send(keyApi("SetApiKeyAddresses"), { Name: keyName, Addresses: addr.Get() || "" }, post);
                changed = true;
                d.Close(true);
                return;
            }
            catch (e) {
                addr.Box.SetError(e.message || String(e));
            }
            addr.SetReadOnly(false);
            return false;
        };
        const buttons = [
            { Text: _TF("Cancel", "The text of a button on a dialog that when pressed will close the dialog without performing the action"), Value: false },
            {
                Text: _TF("Save", "The text of a button that saves the allowed addresses of an API key"),
                Icon: "IconOk", Kind: "primary", Close: false,
                OnClick: () => save(),
            },
        ];
        const d = Sw.Dialog.Open({
            Title: _T("Allowed addresses of \"{0}\"", keyName, "Title of the dialog where the allowed client addresses of an API key are edited, {0} is the name of the key"),
            Content: el("div.auth-dialog", null,
                el("p.sw-dialog-text", { text: _TF("The key only works from these addresses (also when the session it signed in is used).", "Text of the allowed addresses dialog of an API key") }),
                addr.E),
            Buttons: buttons,
            Focus: addr.Input,
        });
        await d.Result;
        return changed;
    }

    /**
     * The "create API key" dialog (a name and the tokens): on success the new "name:key" is copied to the clipboard.
     * @param {string} [defaultTokens] The tokens the field starts with (the server's default for a new key, from ApiKeysSupported).
     * @returns {Promise<boolean>} True if a key was created.
     */
    async function createApiKey(defaultTokens) {
        let created = false;
        /** @type {string|null} The problem with the typed tokens. */
        let tokensErr = null;
        /** @type {Sw.Button|null} The dialog's Create button (set when the dialog is open). */
        let ok = null;
        /** @type {Set<string>} The characters removed from the typed name (shown at the field, never removed silently). */
        const removed = new Set();
        const name = new U.Field(null, {
            Label: _TF("Name", "The label of a user text input field where the user should enter the name (identifier) of a new API key"),
            Placeholder: _TF("Service name", "The place holder text of a user text input field where the user should enter the name (identifier) of a new API key"),
            Hint: _TF("Enter the name of the service that will use this API key.", "The tool tip description of a user text input field where the user should enter the name (identifier) of a new API key") + "\n" + _TF("Only alpha numericals, '_' and '-' is allowed.", "Part of the tool tip description of a user text input field where the user should enter the name (identifier) of a new API key"),
            AutoComplete: "off", MaxLength: 64,
            OnInput: f => {
                const v = f.Get();
                const c = cleanKeyName(v);
                //  the message is about the last input only, it goes away with the next input that leaves nothing out
                //  (a valid name typed, the field emptied), before it stayed for the life of the dialog
                removed.clear();
                if (c !== v) {
                    for (const ch of v)
                        if (cleanKeyName(ch) !== ch)
                            removed.add(ch);
                    f.Set(c, true);
                }
                //  Say which characters were left out and which are allowed (the name that is created is the one in the field)
                if (!removed.size)
                    f.Box.SetError(null);
                else
                    f.Box.SetError(_T("Left out {0}: a name may only have letters, digits, \"_\" and \"-\".",
                        [...removed].map(ch => ch === " " ? _TF("spaces", "Name of the space character in the message about characters left out of an API key name") : "\"" + ch + "\"").join(", "),
                        "Message at the name field of the create API key dialog when typed characters were left out, {0} is the list of left out characters"));
                updateOk();
            },
        });
        const tokens = tokensField({
            Value: normTokens(defaultTokens || "service").join(", "),
            Hint: _TF("Comma separated, ex: service, service_translate", "The tool tip description of the tokens field of an API key (the example tokens are literal, not translated)"),
            Check: apiKeyTokensError,
            OnState: err => {
                tokensErr = err;
                updateOk();
            },
        });
        /** Enable the Create button when the name and the tokens are valid (else disabled with the reason). */
        function updateOk() {
            const c = cleanKeyName(name.Get());
            ok && ok.SetDisabled(!c || !!tokensErr, !c ? noKeyName() : tokensErr);
        }
        /** Create the key (the dialog's primary button and Enter in the field). @returns {Promise<false|undefined>} false keeps the dialog open. */
        const create = async () => {
            if (!cleanKeyName(name.Get()) || apiKeyTokensError(tokens.Get()))
                return false;
            name.SetReadOnly(true);
            tokens.SetReadOnly(true);
            try {
                const res = await Sw.Net.Send(keyApi("AddApiKey"), { Name: name.Get(), Tokens: normTokens(tokens.Get()).join(",") }, post);
                if (res != null) {
                    created = true;
                    d.Close(true);
                    copyKey(String(res), _T('Key "{0}" created and copied to the clipboard.', name.Get(), "Message displayed when a new API key was created and copied to the clipboard (the key itself is never shown). {0} is the name of the key"));
                    return;
                }
                Sw.Fail(_TF("Could not create the API key.", "An error message that is displayed when the back end service failed to create a new API key"));
            }
            catch (e) {
                Sw.Fail(e.message || String(e));
            }
            name.SetReadOnly(false);
            tokens.SetReadOnly(false);
            return false;
        };
        for (const f of [name, tokens])
            f.Input.addEventListener("keydown", e => {
                if (e.key === "Enter" && Sw.IsPureEvent(e)) {
                    e.preventDefault();
                    ok.Click();
                }
            });
        //  the one dialog anatomy (title, left aligned text, the field, a footer with Cancel and the verb on the right)
        const buttons = [
            { Text: _TF("Cancel", "The text of a button on a dialog that when pressed will close the dialog without performing the action"), Value: false },
            {
                Text: _TF("Create key", "The text of a button that when pressed will create a new API key"),
                Title: _TF("Create the new API key for the given service", "The tool tip description of a button that when pressed will create a new API key"),
                Icon: "IconAdd", Kind: "primary", Disabled: noKeyName(), Close: false,
                OnClick: () => create(),
            },
        ];
        const d = Sw.Dialog.Open({
            Title: _TF("Create API key", "Title of the dialog where the user enters the name of a new API key"),
            Content: el("div.auth-dialog", null,
                el("p.sw-dialog-text", { text: _TF("Enter the name of the service that will use the key. Letters, digits, \"_\" and \"-\" only.", "Text of the create API key dialog, above the name field") }),
                name.E,
                el("p.sw-dialog-text", { text: _TF("The key only reaches what requires one of its tokens: \"service\" for the service APIs, \"service_<scope>\" only for the APIs of that scope.", "Text of the create API key dialog, above the tokens field (service and service_<scope> are literal token names, not translated)") }),
                tokens.E),
            Buttons: buttons,
            Focus: name.Input,
        });
        ok = buttons[1].Button;
        tokensErr = apiKeyTokensError(tokens.Get());
        await d.Result;
        return created;
    }

    /**
     * The "name:key" of an API key (GetApiKey: the API keys table never has the keys).
     * @param {string} name The name of the key.
     * @returns {Promise<string|null>} "name:key", null if it could not be read (a fail toast says why).
     */
    async function getApiKey(name) {
        try {
            const kv = await Sw.Net.Send(keyApi("GetApiKey"), name, post);
            if (kv)
                return String(kv);
        }
        catch (e) {
            Sw.Fail(e.message || String(e));
        }
        return null;
    }

    /** @type {Promise<string[]>|null} [EnvInfo.AppName, EnvInfo.AppDisplayName] (AppInfo, read once). */
    let appInfo = null;

    /**
     * Download a credentials file "<name>_<AppName>.txt" of an API key.
     * @param {string} kv "name:key".
     * @returns {Promise<void>}
     */
    async function downloadKey(kv) {
        appInfo = appInfo || Sw.Net.Get(keyApi("AppInfo")).then(x => x || ["", ""], () => ["", ""]);
        const app = await appInfo;
        const href = window.location.href;
        const i = href.indexOf("/auth/");
        const baseUrl = i < 0 ? Sw.Url.Root : href.substring(0, i);
        const name = kv.substring(0, kv.indexOf(":"));
        Sw.Net.DownloadText(name + "_" + app[0] + ".txt", "# API credentials for accessing the " + app[1] + " service at " + baseUrl + "\n\n" + kv + "\n");
    }

    /**
     * The "Show key" dialog of an API key: the key in clear text, with Copy and Download (a credentials file).
     * @param {string} kv "name:key".
     * @returns {Promise<void>}
     */
    async function showApiKey(kv) {
        const name = kv.substring(0, kv.indexOf(":"));
        const d = Sw.Dialog.Open({
            Title: _T("Key of \"{0}\"", name, "Title of the dialog that shows an API key in clear text, {0} is the name of the key"),
            Content: el("div.auth-dialog", null,
                el("p.sw-dialog-text", { text: _TF("Anyone who has the key can call this service with it: keep it as safe as a password.", "Text of the dialog that shows an API key in clear text") }),
                el("div.auth-item-line.sw-mono.auth-key", { text: kv })),
            Buttons: [
                {
                    Text: _TF("Download", "The text of a button that downloads a credentials file with an API key"),
                    Title: _TF("Download a credentials file, ready to use (it holds the key as plain text: keep the file as safe as a password)", "The tool tip description of a button that when pressed will download an API-key in a text file"),
                    Icon: "IconDownload", Close: false,
                    OnClick: () => downloadKey(kv),
                },
                {
                    Text: _TF("Copy", "The text of a button that copies an API key to the clipboard"),
                    Title: _T("Copy the key of \"{0}\" to the clipboard", name, "The tool tip description of a button that when pressed will copy an API-key to the clipboard. {0} is replaced with the name of the API-key (the key itself is never shown in the tool tip)"),
                    Icon: "IconCopy", Close: false,
                    OnClick: () => copyKey(kv),
                },
                { Text: _TF("Close", "The text of a button that closes the dialog that shows an API key"), Kind: "primary", Value: false },
            ],
        });
        await d.Result;
    }

    /**
     * The client actions of the API key rows (KeyMan.html and the Accounts page): "!simpleAuthKeyCopy:<name>", "!simpleAuthKeyCopyBasic:<name>", "!simpleAuthKeyCopyHeader:<name>", "!simpleAuthKeyShow:<name>"
     * (they read the key with GetApiKey), "!simpleAuthKeyTokens:<name>:<tokens>" and "!simpleAuthKeyAddresses:<name>:<addresses>".
     */
    function registerKeyActions() {
        //  The kinds of the accounts in the Type column (C# SimpleAuthorizer TypeLooks labels): the same words as the cards (cards.html)
        Object.assign(Sw.Cells.TagWords, {
            "Configuration": _TF("Configuration", "Kind of an account, on its card and in the Type column of the accounts table: a user of the service configuration"),
            "User file": _TF("User file", "Kind of an account, on its card and in the Type column of the accounts table: a user of the user file"),
            "User": _TF("User", "Kind of an account, on its card and in the Type column of the accounts table: a user added on this page or by an invitation"),
            "API key": _TF("API key", "Kind of an account, on its card and in the Type column of the accounts table: an API key"),
        });
        const keyAction = run => async arg => {
            let name = arg;
            try {
                name = decodeURIComponent(arg);
            }
            catch {
            }
            const kv = await getApiKey(name);
            if (kv)
                await run(kv);
            return false;
        };
        Sw.Cells.ClientActions.simpleAuthKeyCopy = keyAction(kv => copyKey(kv));
        Sw.Cells.ClientActions.simpleAuthKeyCopyBasic = keyAction(kv => copyKeyAuth(kv, false));
        Sw.Cells.ClientActions.simpleAuthKeyCopyHeader = keyAction(kv => copyKeyAuth(kv, true));
        Sw.Cells.ClientActions.simpleAuthKeyShow = keyAction(showApiKey);
        Sw.Cells.ClientActions.simpleAuthKeyTokens = tokensAction(editApiKeyTokens);
        Sw.Cells.ClientActions.simpleAuthKeyAddresses = tokensAction(editApiKeyAddresses);
    }

    /**
     * auth/KeyMan.html: the API keys in a data table (ApiKeysTable, the card "apikey" of auth/cards.html) with the row actions Copy key, Show key
     * (dialog with Copy and Download), Change tokens, Allowed addresses (client actions of this page, they read the key with GetApiKey) and
     * Remove (RemoveApiKeyRow); the page header has Create API key.
     * @returns {Promise<void>}
     */
    function keyManMain() {
        registerKeyActions();
        return Sw.Page.Main(async () => {
            //  Not allowed for this role: the shared "not allowed" state (names the user and the role), not a toast
            let denied = false;
            const notAllowed = e => {
                denied = true;
                Sw.Page.ShowNotAllowed({ Error: e });
            };
            const defaultTokens = await isApiKeysSupported(notAllowed);
            if (!defaultTokens || denied)
                return;
            const page = Sw.PageLayout({
                Main: "main.auth-users",
                Type: "fill",
                Compact: false,
                Title: _TF("API keys", "The title of a table containing all API keys available on a server"),
                Description: _TF("Keys that let services and scripts call this service. Anyone who has a key can call it, so keep keys as safe as passwords.", "One line description below the title of the API key management page"),
            });
            let table = null;
            page.Header.AddAction(new Sw.Button({
                Text: _TF("Create API key", "The text of a button that when pressed will show a dialog where the user can enter information about a new API key"),
                Title: _TF("Enter a service name and create a new API key", "The tool tip description of a button that when pressed will show a dialog where the user can enter information about a new API key"),
                Icon: "plus", Kind: "primary",
                OnClick: async () => {
                    if (!await createApiKey(defaultTokens))
                        return;
                    if (table && table.Changed)
                        table.Changed(true);
                    else if (table && table.UpdateNow)
                        table.UpdateNow();
                },
            }));
            const host = el("div.sw-fill.auth-users-table");
            page.Add(host);
            table = await Sw.Table.Create({
                Url: "../Api/simpleAuth/ApiKeysTable",
                Element: host,
                Page: true,
                Header: false,
                CardTitle: "Name",
                Name: _TF("API keys", "The title of a table containing all API keys available on a server"),
                EmptyTitle: _TF("No API keys", "Text shown when there are no API keys"),
                EmptyText: _TF("Create a key for each service or script that calls this service.", "Text below \"No API keys\" on the API key management page"),
            });
            return table;
        }, { Loading: true });
    }

    // ------------------------------------------------------------------ stored users

    /**
     * True if the stored users can be managed here (else a fail toast: not supported / not authorized).
     * @param {function(*):void} [onDenied] Called instead of the fail toast when the user's role doesn't allow it (a refused request, Sw.Access.IsDenied).
     * @returns {Promise<boolean>}
     */
    async function isStoredUsersSupported(onDenied) {
        try {
            if (await Sw.Net.Get(keyApi("StoredUsersSupported")))
                return true;
            Sw.Fail(_TF("Can't manage users for this service!", "An error message that is displayed if the back end service doesn't allow adding and removing users"), 20000);
        }
        catch (e) {
            if ((typeof onDenied === "function") && Sw.Access && Sw.Access.IsDenied(e)) {
                onDenied(e);
                return false;
            }
            Sw.Fail(_TF("Not authorized to manage users!", "An error message that is displayed if the current session isn't authorized to add and remove users") + "\n" + Sw.ErrorMessage(e), 20000);
        }
        return false;
    }

    /**
     * The problem with a user line ("username : $s1$iterations$salt$storedKey", from the Generate password hash page).
     * @param {string} v The typed line.
     * @returns {string|null} The reason, null if it looks valid (the server checks it).
     */
    function userLineError(v) {
        v = String(v || "").trim();
        const i = v.indexOf(":");
        const name = i > 0 ? v.substring(0, i).trim() : "";
        const verifier = i > 0 ? v.substring(i + 1).trim() : "";
        if (!name || name.includes("|") || name.startsWith("#") || name.startsWith("//") || !/^\$s1\$\d+\$[A-Za-z0-9+/=]+\$[A-Za-z0-9+/=]+$/.test(verifier))
            return _TF("Paste the line of the Generate password hash page: \"username : $s1$...\".", "Message at the user line field of the add user dialog when the text isn't a user name followed by a password verifier ($s1$... is literal, not translated)");
        return null;
    }

    /**
     * The "add user" dialog: the user line of the Generate password hash page and the tokens (AddStoredUser).
     * @returns {Promise<boolean>} True if a user was added.
     */
    async function addStoredUser() {
        let added = false;
        /** @type {Sw.Button|null} */
        let ok = null;
        let tokensErr = null;
        const update = () => {
            const le = userLineError(line.Get());
            ok && ok.SetDisabled(!!le || !!tokensErr, le || tokensErr);
        };
        const line = new U.Field(null, {
            Label: _TF("User line", "The label of a text field where an administrator pastes the line \"username : password verifier\" of the Generate password hash page"),
            Placeholder: _TF("username : $s1$...", "The place holder text of the user line field of the add user dialog ($s1$ is literal, not translated)"),
            Hint: _TF("Make the line on the Generate password hash page: it holds the user name and a verifier of the password, never the password.", "The tool tip description of the user line field of the add user dialog"),
            AutoComplete: "off", MaxLength: 1000, Copy: false,
            OnInput: f => {
                const v = f.Get();
                f.Box.SetError(v ? userLineError(v) : null);
                update();
            },
        });
        const tokens = tokensField({
            Hint: _TF("Comma separated, ex: admin, ops. Empty: pages for any signed in user only.", "The tool tip description of the tokens field of a stored user (the example tokens are literal, not translated)"),
            Check: userTokensError,
            OnState: err => {
                tokensErr = err;
                update();
            },
        });
        const domain = domainField();
        const add = async () => {
            if (userLineError(line.Get()) || userTokensError(tokens.Get()))
                return false;
            const fields = [line, tokens, domain];
            fields.forEach(f => f.SetReadOnly(true));
            try {
                await Sw.Net.Send(keyApi("AddStoredUser"), { Auth: String(line.Get()).trim(), Tokens: normTokens(tokens.Get()).join(","), Domain: A.Trim(domain.Get() || "") }, post);
                added = true;
                d.Close(true);
                return;
            }
            catch (e) {
                Sw.Fail(e.message || String(e));
            }
            fields.forEach(f => f.SetReadOnly(false));
            return false;
        };
        for (const f of [line, tokens, domain])
            f.Input.addEventListener("keydown", e => {
                if (e.key === "Enter" && Sw.IsPureEvent(e)) {
                    e.preventDefault();
                    ok.Click();
                }
            });
        const genLink = el("a.sw-link", { text: _TF("Generate password hash", "Link from the add user dialog to the page that makes the user line (the page title)"), attrs: { href: "index.html", target: "_blank", rel: "noopener" } });
        const buttons = [
            { Text: _TF("Cancel", "The text of a button on a dialog that when pressed will close the dialog without performing the action"), Value: false },
            {
                Text: _TF("Add user", "The text of a button that adds a stored user"),
                Icon: "IconAdd", Kind: "primary", Close: false,
                Disabled: userLineError(""),
                OnClick: () => add(),
            },
        ];
        const d = Sw.Dialog.Open({
            Title: _TF("Add user", "Title of the dialog where an administrator adds a stored user"),
            Content: el("div.auth-dialog", null,
                el("p.sw-dialog-text", null, _TF("Paste the line made on the page", "Start of the text of the add user dialog, followed by a link to the Generate password hash page") + " ", genLink,
                    ". " + _TF("The password itself is never sent here.", "End of the text of the add user dialog (after the link)")),
                line.E,
                el("p.sw-dialog-text", { text: _TF("The tokens decide what the user may do. You can only give tokens that you have yourself.", "Text of the add user dialog, above the tokens field") }),
                tokens.E,
                domain.E),
            Buttons: buttons,
            Focus: line.Input,
        });
        ok = buttons[1].Button;
        await d.Result;
        return added;
    }

    /** The session storage key of the last used tokens and domain of the invite user dialog ({Tokens, Domain}). */
    const inviteStoreKey = "SysWeaver.SimpleAuth.Invite";

    /**
     * The tokens and domain the invite user dialog used last (this tab only).
     * @returns {{Tokens:string, Domain:string}} The values (empty strings when none are stored, or storage isn't available).
     */
    function loadInviteDefaults() {
        try {
            const v = JSON.parse(sessionStorage.getItem(inviteStoreKey) || "null");
            if (v && typeof v === "object")
                return { Tokens: String(v.Tokens || ""), Domain: String(v.Domain || "") };
        }
        catch {
        }
        return { Tokens: "", Domain: "" };
    }

    /**
     * Remember the tokens and domain of the invite user dialog (this tab only), nothing is stored when both are empty.
     * @param {{Tokens:string, Domain:string}} v The values.
     */
    function saveInviteDefaults(v) {
        try {
            if (v && (v.Tokens || v.Domain))
                sessionStorage.setItem(inviteStoreKey, JSON.stringify({ Tokens: v.Tokens || "", Domain: v.Domain || "" }));
            else
                sessionStorage.removeItem(inviteStoreKey);
        }
        catch {
        }
    }

    /**
     * The absolute url of an invitation link: "<site>/auth/accept.html?t=<token>" (the site is the page url up to "/auth/").
     * @param {string} token The token (CreateInvite).
     * @returns {string} The link.
     */
    function inviteLink(token) {
        const href = window.location.href;
        const i = href.indexOf("/auth/");
        const base = i >= 0 ? href.substring(0, i) : new URL("..", href).href.replace(/\/$/, "");
        return base + "/auth/accept.html?t=" + encodeURIComponent(token);
    }

    /**
     * How long an invitation can be used, for the messages ("4 hours", "90 minutes").
     * @param {number} minutes Minutes.
     * @returns {string} The text.
     */
    function inviteDuration(minutes) {
        const m = minutes | 0;
        if ((m >= 60) && ((m % 60) === 0))
            return m === 60
                ? _TF("1 hour", "How long an invitation link can be used: one hour")
                : _T("{0} hours", m / 60, "How long an invitation link can be used, {0} is the number of hours");
        return _T("{0} minutes", m, "How long an invitation link can be used, {0} is the number of minutes");
    }

    /**
     * Show an invitation link that couldn't be copied (a dialog with the link in a field that has a copy button).
     * @param {string} link The link.
     * @returns {Promise<void>}
     */
    async function showInviteLink(link) {
        const f = new U.Field(null, {
            Label: _TF("Invitation link", "The label of the field with an invitation link (to send to the invited person)"),
            AutoComplete: "off", MaxLength: 2000,
        });
        f.Set(link, true);
        f.SetReadOnly(true);
        const d = Sw.Dialog.Open({
            Title: _TF("Invitation created", "Title of the dialog that shows a new invitation link when it couldn't be copied to the clipboard"),
            Content: el("div.auth-dialog", null,
                el("p.sw-dialog-text", { text: _TF("The link couldn't be copied to the clipboard, copy it here. It is shown only this once.", "Text of the dialog that shows a new invitation link when it couldn't be copied to the clipboard") }),
                f.E),
            Buttons: [{ Text: _TF("Close", "The text of a button that closes a dialog"), Value: true, Kind: "primary" }],
            Focus: f.Input,
        });
        f.Input.select();
        await d.Result;
    }

    /**
     * The "invite user" dialog: an optional forced user name, the tokens and the domain of the new user (CreateInvite). The tokens and the
     * domain are remembered in the session storage (Reset clears every field and the stored values). On success the link
     * "auth/accept.html?t=<token>" is copied to the clipboard (shown in a dialog when copying fails).
     * @param {number} minutes How long an invitation can be used (InvitesSupported).
     * @returns {Promise<boolean>} True if an invitation was created.
     */
    async function inviteStoredUser(minutes) {
        let created = false;
        /** @type {Sw.Button|null} */
        let ok = null;
        let nameErr = null;
        let tokensErr = null;
        const stored = loadInviteDefaults();
        const update = () => ok && ok.SetDisabled(!!(nameErr || tokensErr), nameErr || tokensErr || undefined);
        const save = () => saveInviteDefaults({ Tokens: normTokens(tokens.Get()).join(","), Domain: A.Trim(domain.Get() || "") });
        const name = new U.Field(null, {
            Label: _TF("Forced user name", "The label of the optional field of the invite user dialog with the user name the invited person must use"),
            Placeholder: _TF("Optional, the invited person chooses", "The place holder text of the optional forced user name field of the invite user dialog"),
            Hint: _TF("Optional: the invited person must use this user name. Empty: the invited person chooses a user name.", "The tool tip description of the forced user name field of the invite user dialog"),
            AutoComplete: "off", MaxLength: maxUserNameLength,
            OnInput: f => {
                nameErr = userNameError(f.Get(), false);
                f.Box.SetError(nameErr);
                update();
            },
        });
        const tokens = tokensField({
            Value: normTokens(stored.Tokens).join(", "),
            Hint: _TF("Comma separated, ex: admin, ops. Empty: pages for any signed in user only.", "The tool tip description of the tokens field of a stored user (the example tokens are literal, not translated)"),
            Check: userTokensError,
            OnState: err => {
                tokensErr = err;
                update();
                if (!err)
                    save();
            },
        });
        const domain = domainField({ Value: stored.Domain, OnInput: () => save() });
        tokensErr = userTokensError(tokens.Get());
        const fields = [name, tokens, domain];
        const toolRow = el("div.auth-invite-tools");
        const reset = U.Button(toolRow, {
            Icon: "IconReset", Small: true,
            Title: _TF("Clear all fields (also the remembered tokens and domain)", "The tool tip description of the reset button of the invite user dialog"),
            OnClick: () => {
                fields.forEach(f => {
                    f.Set("", true);
                    f.Box.SetError(null);
                });
                nameErr = null;
                tokensErr = null;
                saveInviteDefaults(null);
                update();
                name.Focus();
            },
        });
        reset.E.setAttribute("aria-label", _TF("Reset", "Accessible name of the button of the invite user dialog that clears all fields"));
        const create = async () => {
            if (nameErr || tokensErr)
                return false;
            fields.forEach(f => f.SetReadOnly(true));
            try {
                const token = await Sw.Net.Send(keyApi("CreateInvite"), {
                    ForcedName: A.Trim(name.Get() || "") || null,
                    Tokens: normTokens(tokens.Get()).join(","),
                    Domain: A.Trim(domain.Get() || ""),
                }, post);
                if (token) {
                    save();
                    created = true;
                    d.Close(true);
                    const link = inviteLink(String(token));
                    //  (the link is a secret: the announcement names it, never reads it out)
                    const copied = await Sw.Clipboard.Copy(link, { Toast: false, What: _TF("The invitation link", "What was copied, in the announcement after an invitation link was copied (the link itself is never read out)") });
                    if (copied)
                        Sw.Info(_T("Invitation link copied to the clipboard. It can be used once, within {0}.", inviteDuration(minutes), "Message displayed when a new invitation link was created and copied to the clipboard, {0} is how long it can be used, ex: 4 hours"), null, true);
                    else
                        await showInviteLink(link);
                    return;
                }
                Sw.Fail(_TF("Could not create the invitation.", "An error message that is displayed when the back end service failed to create an invitation"));
            }
            catch (e) {
                Sw.Fail(e.message || String(e));
            }
            fields.forEach(f => f.SetReadOnly(false));
            return false;
        };
        for (const f of fields)
            f.Input.addEventListener("keydown", e => {
                if (e.key === "Enter" && Sw.IsPureEvent(e)) {
                    e.preventDefault();
                    ok.Click();
                }
            });
        const buttons = [
            { Text: _TF("Cancel", "The text of a button on a dialog that when pressed will close the dialog without performing the action"), Value: false },
            {
                Text: _TF("Create link", "The text of a button that creates an invitation link (and copies it to the clipboard)"),
                Title: _TF("Create an invitation link and copy it to the clipboard", "The tool tip description of the button that creates an invitation link"),
                Icon: "IconAdd", Kind: "primary", Close: false,
                OnClick: () => create(),
            },
        ];
        const d = Sw.Dialog.Open({
            Title: _TF("Invite user", "Title of the dialog where an administrator creates an invitation link for a new stored user"),
            Content: el("div.auth-dialog", null,
                el("div.auth-invite-head", null,
                    el("p.sw-dialog-text", { text: _T("Create a link that lets someone add themselves as a user, with a password they choose. The link can be used once, within {0}.", inviteDuration(minutes), "Text of the invite user dialog, {0} is how long the link can be used, ex: 4 hours") }),
                    toolRow),
                name.E,
                el("p.sw-dialog-text", { text: _TF("The tokens decide what the user may do. You can only give tokens that you have yourself.", "Text of the add user dialog, above the tokens field") }),
                tokens.E,
                domain.E),
            Buttons: buttons,
            Focus: name.Input,
        });
        ok = buttons[1].Button;
        update();
        await d.Result;
        return created;
    }

    /**
     * The tokens dialog of a stored user (SetStoredUserTokens).
     * @param {string} name The user name.
     * @param {string} current The current tokens.
     * @returns {Promise<boolean>} True if changed.
     */
    const editStoredUserTokens = (name, current) => editTokens({
        Title: _T("Tokens of \"{0}\"", name, "Title of the dialog where the tokens of a stored user are edited, {0} is the user name"),
        Text: _TF("The tokens decide what the user may do, the user is signed out when they change. You can only give tokens that you have yourself.", "Text of the tokens dialog of a stored user"),
        Hint: _TF("Comma separated, ex: admin, ops. Empty: pages for any signed in user only.", "The tool tip description of the tokens field of a stored user (the example tokens are literal, not translated)"),
        Value: current,
        Check: userTokensError,
        Save: t => Sw.Net.Send(keyApi("SetStoredUserTokens"), { Name: name, Tokens: t }, post),
    });

    /**
     * A client action "Change tokens" of the users table (the link "!<action>:<name>:<tokens>", both escaped by the server, see
     * SimpleAuthorizer.EscapeActionPart): "simpleAuthTokens" is the tokens dialog of a stored user (SetStoredUserTokens), "simpleAuthKeyTokens"
     * the tokens dialog of an API key (SetApiKeyTokens).
     * @param {function(string, string): Promise<boolean>} edit The dialog (name, current tokens).
     * @returns {function(string): Promise<boolean>} The action (arg "<name>:<tokens>"; true if changed, the table refreshes).
     */
    const tokensAction = edit => async arg => {
        const i = arg.indexOf(":");
        const dec = s => {
            try {
                return decodeURIComponent(s);
            }
            catch {
                return s;
            }
        };
        return await edit(dec(i < 0 ? arg : arg.substring(0, i)), dec(i < 0 ? "" : arg.substring(i + 1)));
    };

    /**
     * The number of active invitations (for the tab badge).
     * @returns {Promise<number|null>} The count, null if it could not be read.
     */
    async function invitationCount() {
        try {
            const d = await Sw.Net.Send(dbgApi("InvitesTable"), { Row: 0, MaxRowCount: 1, LookAheadCount: 999 }, { NoNavigate: true, Post: true, Reload: true });
            return d ? (d.RowCount || 0) : null;
        }
        catch {
            return null;
        }
    }

    /**
     * A quiet support check of the Accounts page (no toast): the answer, or the error.
     * @param {string} name The method (Api/simpleAuth/<name>).
     * @returns {Promise<{Value: *, Error: *}>}
     */
    async function supportOf(name) {
        try {
            return { Value: await Sw.Net.Get(keyApi(name)), Error: null };
        }
        catch (e) {
            return { Value: null, Error: e };
        }
    }

    /**
     * auth/UserMan.html ("Accounts"): the users and API keys of the simple authorizer (UsersTable: the users of the configuration, the user file,
     * the stored users and the API keys, with their type, created time, sessions and passkeys; the stored users have the row actions Change tokens
     * and Remove, the API keys Copy key, Change tokens, Show key, Allowed addresses and Remove) and, when invitations are enabled, the active
     * invitations (InvitesTable, with the row action Remove) on a second tab. The page header has Create API key (an API key manager), Add user
     * and Invite user (a user manager). Opens for a user manager or an API key manager (StoredUsersSupported / ApiKeysSupported).
     * @returns {Promise<void>}
     */
    function userManMain() {
        Sw.Cells.ClientActions.simpleAuthTokens = tokensAction(editStoredUserTokens);
        registerKeyActions();
        return Sw.Page.Main(async () => {
            const [usersOk, keysOk] = await Promise.all([supportOf("StoredUsersSupported"), supportOf("ApiKeysSupported")]);
            const canUsers = !!usersOk.Value;
            const keyTokens = keysOk.Value ? String(keysOk.Value) : "";
            if (!canUsers && !keyTokens) {
                //  Not allowed for this role: the shared "not allowed" state (names the user and the role), not a toast
                const err = usersOk.Error || keysOk.Error;
                if (err && Sw.Access && Sw.Access.IsDenied(err))
                    Sw.Page.ShowNotAllowed({ Error: err });
                else
                    Sw.Fail(_TF("Can't manage users or API keys for this service!", "An error message that is displayed if the back end service doesn't allow managing users or API keys") + (err ? "\n" + Sw.ErrorMessage(err) : ""), 20000);
                return;
            }
            //  Invitations (InvitesSupported: the minutes a link can be used, 0 = disabled)
            let inviteMinutes = 0;
            if (canUsers)
                try {
                    inviteMinutes = (await Sw.Net.Get(keyApi("InvitesSupported"))) | 0;
                }
                catch {
                }
            const keptTab = Sw.History ? Sw.History.Get("SimpleAuthUsersTab", null) : null;
            const startTab = keptTab === "invitations" || keptTab === "users" ? keptTab
                : (new URLSearchParams(location.search).get("tab") === "invitations" ? "invitations" : "users");
            const page = Sw.PageLayout({
                Main: "main.auth-users",
                Type: "fill",
                Compact: false,
                Title: _TF("Accounts", "Title of the page with the accounts of the service: its users (configuration, user file, stored users) and its API keys"),
                Description: _TF("The users and API keys of the service. Users added here or by an invitation, and API keys, can be changed and removed; the users of the configuration and the user file can't.", "Description of the accounts page"),
            });
            let usersTable = null;
            const refreshUsers = () => {
                if (usersTable && usersTable.Changed)
                    usersTable.Changed(true);
                else if (usersTable && usersTable.UpdateNow)
                    usersTable.UpdateNow();
            };
            /** @type {function():void} Refresh the invitations (the table when shown, and the tab badge). */
            let refreshInvites = () => { };
            if (keyTokens)
                page.Header.AddAction(new Sw.Button({
                    Text: _TF("Create API key", "The text of a button on the accounts page that shows a dialog where the user enters a service name and creates a new API key"),
                    Title: _TF("Enter a service name and create a new API key", "The tool tip description of a button that when pressed will show a dialog where the user can enter information about a new API key"),
                    Icon: "key", Kind: canUsers ? "secondary" : "primary",
                    OnClick: async () => {
                        if (await createApiKey(keyTokens))
                            refreshUsers();
                    },
                }));
            if (canUsers)
                page.Header.AddAction(new Sw.Button({
                    Text: _TF("Add user", "The text of a button that when pressed will show a dialog where an administrator adds a stored user"),
                    Title: _TF("Add a user with a line from the Generate password hash page", "The tool tip description of the button that opens the add user dialog"),
                    Icon: "plus", Kind: inviteMinutes > 0 ? "secondary" : "primary",
                    OnClick: async () => {
                        if (await addStoredUser())
                            refreshUsers();
                    },
                }));
            if (inviteMinutes > 0)
                page.Header.AddAction(new Sw.Button({
                    Text: _TF("Invite user", "The text of a button that when pressed will show a dialog where an administrator creates an invitation link for a new user"),
                    Title: _TF("Create a link that lets someone add themselves as a user", "The tool tip description of the button that opens the invite user dialog"),
                    Icon: "mail", Kind: "primary",
                    OnClick: async () => {
                        if (await inviteStoredUser(inviteMinutes))
                            refreshInvites();
                    },
                }));
            const usersHost = el("div.sw-fill.auth-users-table");
            const users = () => Sw.Table.Create({
                Url: "../Api/debug/simpleAuth/UsersTable",
                Element: usersHost,
                Page: true,
                Header: false,
                CardTitle: "Name",
                Name: _TF("Accounts", "Tab of the accounts page with the users and API keys"),
                EmptyTitle: _TF("No accounts", "Title of the empty accounts table of the accounts page"),
                EmptyText: canUsers ? _TF("Add a user, or invite one.", "Text of the empty users table of the Accounts page (the users and API keys of the service)")
                    : _TF("Create a key for each service or script that calls this service.", "Text below \"No API keys\" on the API key management page"),
            });
            if (inviteMinutes <= 0) {
                page.Add(usersHost);
                usersTable = await users();
                return usersTable;
            }
            const invHost = el("div.sw-fill.auth-users-table");
            let invTable = null;
            /** Counts the shows of the invitations tab: a table made for an older show (the tab was left meanwhile) is dropped. */
            let invShow = 0;
            const tabs = new Sw.Tabs({
                Class: "auth-users-tabs sw-fill",
                Label: _TF("Accounts and invitations", "Accessible name of the tabs of the accounts page"),
                OnSelect: async tab => {
                    if (Sw.History)
                        Sw.History.Set("SimpleAuthUsersTab", tab.Id);
                    //  A hidden invitations table doesn't poll: it is made when its tab is shown and removed when another tab is
                    if (tab.Id !== "invitations") {
                        ++invShow;
                        if (invTable) {
                            const old = invTable;
                            invTable = null;
                            old.Destroy();
                            invHost.replaceChildren();
                        }
                        return;
                    }
                    if (invTable)
                        return;
                    const show = ++invShow;
                    const made = await Sw.Table.Create({
                        Url: "../Api/debug/simpleAuth/InvitesTable",
                        Element: invHost,
                        Page: true,
                        Header: false,
                        CardTitle: "ForcedName",
                        Name: _TF("Invitations", "Tab of the Accounts page (the users and API keys of the service) with the active invitations"),
                        EmptyTitle: _TF("No active invitations", "Title of the empty invitations table of the Accounts page (the users and API keys of the service)"),
                        EmptyText: _T("Invitations show up here until they are used, removed or expire (after {0}).", inviteDuration(inviteMinutes), "Text of the empty invitations table of the Accounts page (the users and API keys of the service), {0} is how long an invitation can be used, ex: 4 hours"),
                    });
                    if (show !== invShow || invTable) {
                        made?.Destroy?.();
                        if (!invTable)
                            invHost.replaceChildren();
                        return;
                    }
                    invTable = made;
                },
            });
            const usersTab = tabs.Add({ Id: "users", Title: _TF("Accounts", "Tab of the accounts page with the users and API keys"), Icon: "users", Content: usersHost });
            const invTab = tabs.Add({
                Id: "invitations", Title: _TF("Invitations", "Tab of the Accounts page (the users and API keys of the service) with the active invitations"), Icon: "mail",
                Tip: _TF("Invitation links that were not used yet: remove one to make its link stop working", "Tool tip of the invitations tab of the Accounts page (the users and API keys of the service)"),
                Content: invHost, Select: false,
            });
            page.Add(tabs.E);
            usersTable = await users();
            const updateBadge = () => invitationCount().then(n => {
                if (n !== null)
                    invTab.SetBadge(n ? String(n) : "");
            });
            refreshInvites = () => {
                if (invTable && invTable.Changed)
                    invTable.Changed(true);
                else if (invTable && invTable.UpdateNow)
                    invTable.UpdateNow();
                updateBadge();
            };
            updateBadge();
            //  The badge follows the invitations table (ex: after Remove) and an accepted invitation adds a user
            if (window.MutationObserver) {
                let lastCount = null;
                new MutationObserver(() => {
                    const n = invTable && invTable.Data ? invTable.Data.RowCount : null;
                    if (n === null || n === undefined || n === lastCount)
                        return;
                    lastCount = n;
                    invTab.SetBadge(n ? String(n) : "");
                }).observe(invHost, { childList: true, subtree: true, characterData: true });
            }
            document.addEventListener("visibilitychange", () => {
                if (document.visibilityState === "visible")
                    updateBadge();
            });
            tabs.Select(startTab === "invitations" ? invTab : usersTab);
            return usersTable;
        }, { Loading: true });
    }

    // ------------------------------------------------------------------ accept an invitation

    /**
     * A read only field (not part of the page's busy state, so it stays read only).
     * @param {object} page The AuthPage.
     * @param {object} o U.Field options.
     * @param {string} value The value.
     * @returns {object} The field.
     */
    function readOnlyField(page, o, value) {
        const c = el("div.auth-invite-fixed");
        page.Box.append(c);
        const f = new U.Field(c, Object.assign({ AutoComplete: "off", Copy: false }, o));
        f.Set(value, true);
        f.SetReadOnly(true);
        return f;
    }

    /**
     * auth/accept.html?t=<token>: accept an invitation of the simple authorizer (GetInviteInfo, AcceptInvite). The invited person enters a user
     * name (read only when the invitation forces one) and a password (generator, the policy rules, leak check); the domain and the tokens of the
     * invitation are shown read only (when there are any). The password never leaves the page: its SCRAM verifier is sent (the salt of the name
     * from GetAuthSalt, the PBKDF2 parameters from GetInviteInfo). The new user is signed in, then the start page opens.
     * @returns {Promise<void>}
     */
    async function acceptMain() {
        await U.Page("IconUsers", async page => {
            let token = null;
            try {
                token = new URLSearchParams(window.location.search).get("t");
            }
            catch {
            }
            token = A.Trim(token || "");
            if (!token) {
                page.SetIcon("IconWarning");
                new U.Status(page).Set(_TF("This invitation link is incomplete. Open the whole link that you were sent.", "Message on the accept invitation page when the link has no invitation token"), "warning");
                return;
            }
            //  Someone signed in can't accept (the new user is signed in on this session)
            if (!A.MaybeSignedIn || A.MaybeSignedIn()) {
                const me = await A.GetUser().catch(() => null);
                if (me && me.Username) {
                    page.SetIcon("IconWarning");
                    new U.Status(page).Set(_T("You are signed in as {0}. Sign out first, then open the invitation link again.", me.Username, "Message on the accept invitation page when a user is signed in, {0} is the user name"), "warning");
                    const r = U.Buttons(page);
                    U.Button(r, {
                        Text: _TF("Sign out", "Text of a button that signs out the current user"),
                        Icon: "IconAuthLogout",
                        OnClick: () => Sw.Page.Navigate("Logout.html", "_self"),
                    });
                    return;
                }
            }
            /** @type {{ForcedName:string, Domain:string, Tokens:string, PasswordPolicy:object, Iterations:number, Binding:string}} */
            const info = await Sw.Net.Send(keyApi("GetInviteInfo"), token, post);
            const policy = info.PasswordPolicy || null;
            const forced = A.Trim(info.ForcedName || "");
            U.Text(page, info.Passkeys
                ? _TF("You are invited to create a user. Choose a user name, and a password or a passkey to finish.", "Text at the top of the accept invitation page when the new user may sign in with a passkey instead of a password")
                : _TF("You are invited to create a user. Choose a user name and a password to finish.", "Text at the top of the accept invitation page"), { NoCopy: true });
            const nameOpts = {
                Label: _TF("User name", "The label of the user name field of the accept invitation page"),
                Placeholder: _TF("Choose a user name", "The place holder text of the user name field of the accept invitation page"),
                AutoComplete: "username", Name: "username", MaxLength: maxUserNameLength,
            };
            const name = forced
                ? readOnlyField(page, Object.assign(nameOpts, { Hint: _TF("The invitation decides the user name", "Tool tip of the read only user name field of the accept invitation page") }), forced)
                : new U.Field(page, Object.assign(nameOpts, { OnInput: () => update(name) }));
            if (info.Domain)
                readOnlyField(page, {
                    Label: _TF("Domain", "The label of a text field with the optional (application specific) domain of a user"),
                    Hint: _TF("The domain the new user gets", "Tool tip of the read only domain field of the accept invitation page"),
                }, String(info.Domain));
            const tokens = normTokens(info.Tokens);
            if (tokens.length > 0) {
                const label = el("span.sw-text-label", { id: "auth-invite-tokens-label", text: _TF("Tokens", "The label of a text field with the comma separated tokens (roles) of an API key or a user") });
                page.Box.append(el("div.auth-field.auth-invite-tokens", { title: _TF("The tokens (roles) the new user gets", "Tool tip of the tokens of the accept invitation page") },
                    label,
                    el("div.auth-invite-pills", { attrs: { role: "list", "aria-labelledby": "auth-invite-tokens-label" } },
                        ...tokens.map(t => el("span.sw-tag", { text: t, attrs: { role: "listitem" } })))));
            }
            //  A passkey instead of a password: the invitation allows it, the passkey service runs and the browser supports passkeys
            let P = null;
            if (info.Passkeys && U.LoadPassKeys && await U.LoadPassKeys()) {
                P = U.PassKeys();
                if (P && ((P.IsSupported && !P.IsSupported()) || (P.IsAvailable && !(await P.IsAvailable()))))
                    P = null;
            }
            /** @type {boolean} The user signs in with a passkey (no password). */
            let usePasskey = false;
            const seg = P ? new U.Segments(page, {
                Label: _TF("How the new user signs in", "Accessible name of the choice between a password and a passkey on the accept invitation page"),
                OnChange: i => setMode(i === 1),
            }) : null;
            if (seg) {
                seg.Add(_TF("Password", "Text of the choice on the accept invitation page: the new user signs in with a password"), "IconLock",
                    _TF("Choose a password to sign in with", "Tool tip of the password choice on the accept invitation page"));
                seg.Add(_TF("Passkey", "Text of the choice on the accept invitation page: the new user signs in with a passkey instead of a password"), "IconUsePasskey",
                    _TF("Sign in with a passkey on this device, a phone or a security key, no password (you can add one later on the My password page)", "Tool tip of the passkey choice on the accept invitation page"));
            }
            const pwd = new U.Field(page, {
                Label: _TF("Password", "The label of a user input field where the user should enter a new password"),
                Placeholder: _TF("Enter a new password", "Placeholder text for an input box where the user should enter a new password"),
                Type: "password", AutoComplete: "new-password", Name: "new-password",
                Generate: policy || true,
                MinLength: A.Limits(policy).Min,
                LabelExtra: U.InfoButton(A.PolicyText(policy)).E,
                OnInput: () => update(pwd),
            });
            const rules = U.Rules ? new U.Rules(page, policy, pwd) : null;
            const keyNote = P ? U.Text(page, _TF("Your browser asks you to create a passkey for the new user: on this device, a phone or a security key. You sign in with it, no password is needed.", "Text of the accept invitation page when the new user signs in with a passkey"), { NoCopy: true }) : null;
            if (keyNote)
                keyNote.hidden = true;
            const status = new U.Status(page);
            const row = U.Buttons(page);
            const pwdText = _TF("Create user", "Text of the button of the accept invitation page that creates the user (and signs in)");
            const button = U.Button(row, {
                Text: pwdText,
                Title: _TF("Create the user and sign in", "Tool tip of the button of the accept invitation page"),
                Icon: "IconAdd", Submit: true,
            }, page);
            /**
             * Switch between a password and a passkey: the password field and its rules show only for a password.
             * @param {boolean} key True for a passkey.
             */
            function setMode(key) {
                usePasskey = !!key;
                pwd.E.hidden = usePasskey;
                if (rules && (rules.Slot || rules.E))
                    (rules.Slot || rules.E).hidden = usePasskey;
                if (keyNote)
                    keyNote.hidden = !usePasskey;
                button.SetText(usePasskey ? _TF("Create user with passkey", "Text of the button of the accept invitation page that creates the user with a passkey (and signs in)") : pwdText);
                button.SetIcon(usePasskey ? "IconUsePasskey" : "IconAdd");
                status.Set("");
                update();
            }
            /** Fields the user has typed in (their problems show). */
            const touched = new Set();
            let done = false;
            /**
             * The first problem (null when the form is valid).
             * @returns {{Error:string, Field:object}|null}
             */
            const problem = () => {
                const p = A.Trim(pwd.Get() || "");
                rules?.Update(p);
                const ne = forced ? null : userNameError(name.Get(), true);
                if (ne)
                    return { Error: ne, Field: name };
                if (usePasskey)
                    return null;
                if (!p)
                    return { Error: _TF("Enter a password that follows the rules below.", "Reason of the disabled button of the accept invitation page while no password is entered"), Field: pwd };
                const pe = A.CheckPolicy(p, policy);
                return pe ? { Error: pe, Field: pwd } : null;
            };
            /**
             * Validate: the button is disabled with the first problem, which shows once its field was typed in.
             * @param {object} [f] The field that changed.
             */
            function update(f) {
                if (done)
                    return;
                if (f)
                    touched.add(f);
                const r = problem();
                button.SetDisabled(!!r, r ? r.Error : undefined);
                name.SetInvalid && name.SetInvalid(!!r && r.Field === name && touched.has(name));
                pwd.SetInvalid && pwd.SetInvalid(!!r && r.Field === pwd && touched.has(pwd));
                if (r && touched.has(r.Field))
                    status.Set(r.Error, r.Field === pwd && !A.Trim(pwd.Get() || "") ? null : "error");
                else if (!r && !usePasskey)
                    status.Leak(A.Trim(pwd.Get() || ""));
                else
                    status.Set("");
            }
            /**
             * Create the user with a passkey: the name and the invitation are checked first (CheckInvite: the passkey ceremony can't say why it
             * failed), then the browser creates the passkey and the passkey service adds the user without a password and signs it in.
             * The passkey token is the invitation token, followed by ':' and the chosen name (SimpleAuthorizer.CreateUserWithPassKey).
             * @param {string} user The chosen (or forced) name.
             * @returns {Promise<void>}
             */
            async function createWithPasskey(user) {
                const failed = _TF("Failed to create the user.", "Error message of the accept invitation page when the user couldn't be created");
                try {
                    user = await Sw.Net.Send(keyApi("CheckInvite"), { Token: token, Name: forced ? null : user }, post) || user;
                }
                catch (e) {
                    status.Set(typeof Sw.Net.Message === "function" ? String(Sw.Net.Message(failed, e)) : failed + " " + Sw.ErrorMessage(e), "error");
                    return;
                }
                status.Set(_TF("Create your passkey ..", "Message on the accept invitation page while the browser asks the user to create a passkey"), "info");
                let res = null;
                try {
                    res = await P.NewAccount(forced ? token : token + ":" + user).Run();
                }
                catch (e) {
                    res = { Error: P.Errors.VerificationFailed, Message: Sw.ErrorMessage(e) };
                }
                if (res && res.Error == 0) {
                    done = true;
                    button.SetDisabled(true, _TF("The user was created", "Reason of the disabled button of the accept invitation page after the user was created"));
                    status.Set(_T("Welcome {0}, your user was created and you are signed in.", user, "Message on the accept invitation page when the user was created and signed in, {0} is the user name"), "ok");
                    page.SetBusy(true);
                    await A.StartPage();
                    return;
                }
                if (res && res.Error == P.Errors.Cancelled) {
                    status.Set("");
                    return;
                }
                status.Set(P.ErrorText(res), "error", { Title: res?.Message || "" });
            }
            page.OnSubmit = async () => {
                touched.add(name);
                touched.add(pwd);
                update();
                if (problem())
                    return;
                const user = forced || A.Trim(name.Get());
                if (usePasskey) {
                    await createWithPasskey(user);
                    return;
                }
                status.Set(_TF("Creating the user..", "Message on the accept invitation page while the user is created"), "info");
                try {
                    const salt = await Sw.Net.Send(dbgApi("GetAuthSalt"), user, post);
                    const verifier = await makeVerifier(await A.PasswordHash(A.Trim(pwd.Get()), salt), info);
                    const signedIn = await Sw.Net.Send(keyApi("AcceptInvite"), { Token: token, Name: forced ? null : user, Verifier: verifier }, post);
                    done = true;
                    button.SetDisabled(true, _TF("The user was created", "Reason of the disabled button of the accept invitation page after the user was created"));
                    if (signedIn) {
                        status.Set(_T("Welcome {0}, your user was created and you are signed in.", user, "Message on the accept invitation page when the user was created and signed in, {0} is the user name"), "ok");
                        page.SetBusy(true);
                        await A.StartPage();
                        return;
                    }
                    status.Set(_T("The user {0} was created. Sign in with your password.", user, "Message on the accept invitation page when the user was created but not signed in, {0} is the user name"), "ok");
                    const r = U.Buttons(page);
                    U.Button(r, {
                        Text: _TF("Sign in", "Text of a button that opens the sign in page"),
                        Icon: "IconAuthLogin",
                        OnClick: () => Sw.Page.Navigate("Login.html", "_self"),
                    });
                }
                catch (e) {
                    const failed = _TF("Failed to create the user.", "Error message of the accept invitation page when the user couldn't be created");
                    status.Set(typeof Sw.Net.Message === "function" ? String(Sw.Net.Message(failed, e)) : failed + " " + Sw.ErrorMessage(e), "error");
                }
            };
            update();
            page.Focus(forced ? pwd : name);
        }, { Dialog: false });
    }

    // ------------------------------------------------------------------ my password

    /**
     * The proof of the current password for SetOwnPassword / RemoveOwnPassword: its SCRAM stored key, made with the salt and the iterations of
     * the current verifier (GetOwnPassword); the server compares it with the stored verifier. The password never leaves the page.
     * @param {string} password The current password (trimmed).
     * @param {{AuthSalt:string, Salt:string, CurrentIterations:number, Binding:string}} info GetOwnPassword.
     * @returns {Promise<string>} The base64 stored key.
     */
    async function currentProof(password, info) {
        const hash = await A.PasswordHash(password, info.AuthSalt);
        const salted = await A.Pbkdf2(Sw.Util.Utf8Encode(hash + "|" + (info.Binding || "")), Sw.Util.Base64Decode(info.Salt), info.CurrentIterations | 0);
        return Sw.Util.Base64Encode(Sw.Util.Sha256Sync(A.Hmac256(salted, Sw.Util.Utf8Encode("Client Key"))));
    }

    /**
     * auth/MyPassword.html (menu User/AddMyPassword "Add a password" or User/MyPassword "Change password", only for a signed in built-in (stored) user): the new password, and the buttons
     * "Change password" (or "Add password" without one; enabled once the new password follows the rules) and "Remove password" (only with a
     * password, enabled when the user has a passkey). Either button first confirms who the user is (confirmIdentity): with one of its passkeys
     * (a user that forgot its password, or has none) or with its current password. Only SCRAM values are sent (the current one's stored key or
     * the passkey proof, the new one's verifier). The other sessions of the user are signed out, this one stays signed in; the page then shows
     * the new state.
     * @returns {Promise<void>}
     */
    async function myPasswordMain() {
        await U.Page("IconLock", async page => {
            /** @type {{Name:string, HasPassword:boolean, PassKeys:number, AuthSalt:string, Salt:string, CurrentIterations:number, Iterations:number, Binding:string, PasswordPolicy:object}} */
            const info = await Sw.Net.Send(keyApi("GetOwnPassword"), null, post);
            const policy = info.PasswordPolicy || null;
            const has = !!info.HasPassword;
            const keys = info.PassKeys | 0;
            //  The passkey check: the service runs and the browser can use passkeys (the challenge is fetched now, so the browser prompt
            //  opens right from the click, as Safari requires)
            let P = null;
            if (keys > 0 && U.LoadPassKeys && await U.LoadPassKeys()) {
                P = U.PassKeys();
                if (P && ((P.IsSupported && !P.IsSupported()) || (P.IsAvailable && !(await P.IsAvailable())) || !P.Verify))
                    P = null;
            }
            let verify = P ? P.Verify() : null;
            verify?.Fetch().catch(() => { });
            U.Text(page, has
                ? (keys > 0
                    ? _T("You sign in with your password or one of your passkeys ({0}). Forgot your password? Choose a new one and confirm with a passkey.", keys, "Text of the My password page of a user with a password and passkeys, {0} is the number of passkeys")
                    : _TF("You sign in with your password.", "Text of the My password page of a user with a password and no passkeys"))
                : _T("You have no password: you sign in with your passkeys ({0}). Add a password to sign in without a passkey too.", keys, "Text of the My password page of a user without a password, {0} is the number of passkeys"), { NoCopy: true });
            const pwd = new U.Field(page, {
                Label: has ? _TF("New password", "The label of the field of the My password page where the user enters the new password")
                    : _TF("Password", "The label of a user input field where the user should enter a new password"),
                Placeholder: _TF("Enter a new password", "Placeholder text for an input box where the user should enter a new password"),
                Type: "password", AutoComplete: "new-password", Name: "new-password",
                Generate: policy || true,
                MinLength: A.Limits(policy).Min,
                LabelExtra: U.InfoButton(A.PolicyText(policy)).E,
                OnInput: () => update(pwd),
            });
            const rules = U.Rules ? new U.Rules(page, policy, pwd) : null;
            const status = new U.Status(page);
            const row = U.Buttons(page);
            const button = U.Button(row, {
                Text: has ? _TF("Change password", "Text of the button of the My password page that changes the password")
                    : _TF("Add password", "Text of the button of the My password page that adds a password to a user that signs in with passkeys"),
                Icon: "IconLock", Submit: true,
            }, page);
            const remove = has ? U.Button(row, {
                Text: _TF("Remove password", "Text of the button of the My password page that removes the password (the user then signs in with passkeys only)"),
                Title: _TF("Remove your password: you sign in with your passkeys only", "Tool tip of the Remove password button of the My password page"),
                Icon: "IconRemove", Kind: "ghost",
                OnClick: () => page.Run(removePassword, remove),
            }) : null;
            /** Fields the user has typed in (their problems show). */
            const touched = new Set();
            let done = false;
            /**
             * The problem of the new password (null when it is valid).
             * @returns {string|null}
             */
            const problem = () => {
                const p = A.Trim(pwd.Get() || "");
                rules?.Update(p);
                if (!p)
                    return _TF("Enter a password that follows the rules below.", "Reason of the disabled button of the accept invitation page while no password is entered");
                return A.CheckPolicy(p, policy) || null;
            };
            /**
             * Validate: the buttons are disabled with their reason, the problem shows once the field was typed in.
             * @param {object} [f] The field that changed.
             */
            function update(f) {
                if (done)
                    return;
                if (f)
                    touched.add(f);
                const r = problem();
                button.SetDisabled(!!r, r || undefined);
                remove?.SetDisabled(keys <= 0, keys <= 0 ? _TF("Add a passkey first: without a password and a passkey you couldn't sign in", "Reason of the disabled Remove password button of the My password page when the user has no passkey") : undefined);
                pwd.SetInvalid && pwd.SetInvalid(!!r && touched.has(pwd));
                if (r && touched.has(pwd))
                    status.Set(r, A.Trim(pwd.Get() || "") ? "error" : null);
                else if (!r)
                    status.Leak(A.Trim(pwd.Get() || ""));
                else
                    status.Set("");
            }
            /**
             * Confirm who the user is: with a passkey (the passkey service's verify ceremony) or the current password (its SCRAM stored key).
             * Without a password it is the passkey prompt at once; else a dialog with the current password and (with a usable passkey) "Use a passkey".
             * @param {string} action The verb of the action, the text of the dialog's button (ex: "Change password").
             * @returns {Promise<{Current?:string, PassKeyProof?:string}|null>} The proof, null when cancelled or failed (the reason is shown).
             */
            async function confirmIdentity(action) {
                /**
                 * The passkey check.
                 * @returns {Promise<{PassKeyProof:string}|string|null>} The proof, the reason of a failure, or null when cancelled.
                 */
                const byPasskey = async () => {
                    let res;
                    try {
                        res = await verify.Run();
                    }
                    catch (e) {
                        res = { Error: P.Errors.VerificationFailed, Message: Sw.ErrorMessage(e) };
                    }
                    //  a challenge is used once: the next try gets a new one
                    verify = P.Verify();
                    verify.Fetch().catch(() => { });
                    if (res && res.Error == 0 && res.Proof)
                        return { PassKeyProof: res.Proof };
                    if (res && res.Error == P.Errors.Cancelled)
                        return null;
                    return P.ErrorText(res) || _TF("The passkey check failed.", "Error of the My password page when the passkey check failed");
                };
                if (!has) {
                    if (!P) {
                        status.Set(_TF("Passkeys can't be used in this browser: sign in to this page on a device with your passkey.", "Error of the My password page when a user without a password can't use a passkey in this browser"), "error");
                        return null;
                    }
                    status.Set(_TF("Confirm it is you with your passkey..", "Message of the My password page while the browser asks for a passkey"), "info");
                    const r = await byPasskey();
                    if (r && typeof r === "object")
                        return r;
                    status.Set(r || "", r ? "error" : null);
                    return null;
                }
                const cur = new Sw.TextBox({
                    Label: _TF("Current password", "The label of the field of the confirm identity dialog of the My password page where the user enters the current password"),
                    Type: "password", AutoComplete: "current-password",
                });
                const err = el("p.sw-dialog-error", { attrs: { role: "alert" } });
                const content = el("div", {},
                    el("p.sw-dialog-text", {
                        text: P
                            ? _TF("Confirm it is you: enter your current password, or use one of your passkeys if you forgot it.", "Text of the confirm identity dialog of the My password page when the user has a passkey")
                            : _TF("Confirm it is you: enter your current password.", "Text of the confirm identity dialog of the My password page"),
                    }),
                    cur.E, err);
                const buttons = [];
                if (P)
                    buttons.push({
                        Text: _TF("Use a passkey", "Button of the confirm identity dialog of the My password page: confirm with a passkey instead of the password"),
                        Icon: "IconUsePasskey", Kind: "ghost",
                        OnClick: async close => {
                            err.textContent = "";
                            const r = await byPasskey();
                            if (r && typeof r === "object") {
                                close(r);
                                return true;
                            }
                            //  a failure shows its reason in the error line; a cancelled browser prompt keeps the dialog open as it was
                            err.textContent = r || "";
                            //  SwWeb:allow ux-fbk-5 (the reason is in the error line above, a cancel needs none)
                            return false;
                        },
                    });
                /**
                 * Is a current password entered (else the reason shows).
                 * @returns {boolean}
                 */
                const entered = () => {
                    if (A.Trim(cur.Get() || ""))
                        return true;
                    err.textContent = _TF("Enter your current password.", "Reason on the My password page while the current password is empty");
                    cur.Focus();
                    return false;
                };
                buttons.push({ Text: _TF("Cancel", "The text of a button on a dialog that when pressed will close the dialog without performing the action"), Value: null });
                buttons.push({ Text: action, Kind: "primary", Icon: "IconLock", Value: "pwd", OnClick: () => entered() });
                const v = await Sw.Dialog.Show({
                    Title: _TF("Confirm it is you", "Title of the confirm identity dialog of the My password page"),
                    Icon: "IconLock", Content: content, Buttons: buttons, Focus: cur.Input,
                    EnterValue: () => entered() ? "pwd" : undefined,
                });
                if (v === "pwd")
                    return { Current: await currentProof(A.Trim(cur.Get() || ""), info) };
                return v && typeof v === "object" ? v : null;
            }
            /**
             * Done: the form is locked, the result shows, then the page shows the new state.
             * @param {string} text The result.
             */
            function finished(text) {
                done = true;
                const why = _TF("Done, the page shows the new state in a moment", "Reason of the disabled buttons of the My password page after a change");
                button.SetDisabled(true, why);
                remove?.SetDisabled(true, why);
                status.Set(text, "ok");
                setTimeout(() => window.location.reload(), 2500);
            }
            /**
             * Show why a request failed.
             * @param {Error} e The error.
             */
            function failed(e) {
                const t = _TF("The password was not changed.", "Error message of the My password page when the change failed");
                status.Set(typeof Sw.Net.Message === "function" ? String(Sw.Net.Message(t, e)) : t + " " + Sw.ErrorMessage(e), "error");
            }
            /** Remove the password (confirmed, then who the user is): the user signs in with its passkeys only. */
            async function removePassword() {
                //  SwWeb:allow-design (the wording of this confirmation is the owner's choice)
                if (!await Sw.Dialog.Confirm(
                    _TF("Remove password", "The title of the confirmation dialog of the My password page that removes the password"),
                    _T("You sign in with your passkeys ({0}) only, until you add a password again.", keys, "Text of the confirmation dialog that removes the password of the user, {0} is the number of passkeys") + "\n" +
                    _TF("Your other sessions are signed out.", "Second line of the confirmation dialog that removes the password of the user"),
                    _TF("Remove password", "The text of the button of the confirmation dialog that removes the password of the user"),
                    { Danger: true }))
                    return;
                const proof = await confirmIdentity(_TF("Remove password", "The text of the button of the confirmation dialog that removes the password of the user"));
                if (!proof)
                    return;
                try {
                    await Sw.Net.Send(keyApi("RemoveOwnPassword"), proof, post);
                    finished(_TF("Your password was removed: you sign in with your passkeys. Your other sessions were signed out.", "Message of the My password page after the password was removed"));
                }
                catch (e) {
                    failed(e);
                }
            }
            page.OnSubmit = async () => {
                touched.add(pwd);
                update();
                if (problem())
                    return;
                const proof = await confirmIdentity(has ? _TF("Change password", "Text of the button of the My password page that changes the password")
                    : _TF("Add password", "Text of the button of the My password page that adds a password to a user that signs in with passkeys"));
                if (!proof)
                    return;
                status.Set(has ? _TF("Changing the password..", "Message on the My password page while the password is changed")
                    : _TF("Adding the password..", "Message on the My password page while the password is added"), "info");
                try {
                    const verifier = await makeVerifier(await A.PasswordHash(A.Trim(pwd.Get()), info.AuthSalt), info);
                    await Sw.Net.Send(keyApi("SetOwnPassword"), Object.assign({ Verifier: verifier }, proof), post);
                    finished(has
                        ? _TF("Your password was changed. Your other sessions were signed out.", "Message of the My password page after the password was changed")
                        : _TF("Your password was added: you can sign in with it or with your passkeys. Your other sessions were signed out.", "Message of the My password page after a password was added"));
                }
                catch (e) {
                    failed(e);
                }
            };
            update();
            page.Focus(pwd);
        }, { Account: true, Description: _TF("Add, change or remove the password you sign in with.", "One line description of the My password page") });
    }

    /** @namespace Sw.SimpleAuth - the SimpleAuthorizer pages. */
    Sw.SimpleAuth = { pwdGenMain, keyManMain, userManMain, acceptMain, myPasswordMain, isApiKeysSupported, isStoredUsersSupported, removeApiKey, createApiKey, addStoredUser, inviteStoredUser };
    window.pwdGenMain = pwdGenMain;
    window.keyManMain = keyManMain;
    window.userManMain = userManMain;
    window.acceptMain = acceptMain;
    window.myPasswordMain = myPasswordMain;
})();