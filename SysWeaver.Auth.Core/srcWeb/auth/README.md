# auth

[⬆ srcWeb](../README.md)

> The web pages of `SimpleAuthorizer`: a generator for password verifiers (`$s1$...`), the *Accounts* page (users and API keys), the API keys page and the *My password* page, served under `auth/`.

| | |
|---|---|
| **Project** | [SysWeaver.Auth.Core](../../README.md) |
| **Kind** | Embedded web assets |

## Purpose

Three developer / operator pages built with the auth page framework (`Sw.AuthUi`) of [SysWeaver.MicroService.Auth](../../../SysWeaver.MicroService.Auth/srcWeb/auth/README.md), which is merged into the same `auth/` url folder at run time.

## Contents

| Item | Description |
|---|---|
| [`index.html`](index.html) | "Generate password hash" (menu Admin/GenPwd, role ops), calls `pwdGenMain()` |
| [`KeyMan.html`](KeyMan.html) | "API keys" (menu Admin/KeyMan "API keys", `CanManageKeys`: only for an API key manager that can't open the Accounts page, the others manage the keys there), calls `keyManMain()` |
| [`UserMan.html`](UserMan.html) | "Accounts" (menu Admin/UserMan "Accounts", `CanOpenAccounts`: role admin or ops, and a user manager (the "admin" or "debug" token, stored users allowed) or an API key manager (`ApiKeyManagementAuth`)), calls `userManMain()` |
| [`accept.html`](accept.html) | "Accept invitation" (no menu, opened from an invitation link `accept.html?t=<token>`), calls `acceptMain()` |
| [`MyPassword.html`](MyPassword.html) | "My password" (menu User/AddMyPassword "Add a password" for a stored user without a password, `CanAddOwnPassword`; User/MyPassword "Change password" for one with a password, `CanChangeOwnPassword`), calls `myPasswordMain()` |
| [`cards.html`](cards.html) | Not a page: the card templates `user` (`SimpleAuthorizer.UsersTable`, `[TableDataCard("+user@auth/cards")]`: the user picture, the name, on as many lines as it needs, then on its line the kind of the account with the icon and colour of the *Type* column and the actions menu, at the top right; `cards.css`) and `invite` (`SimpleAuthorizer.InvitesTable`) of the "Accounts" page, and `apikey` (`SimpleAuthorizer.ApiKeysTable`) of the "API keys" page |
| [`cards.css`](cards.css) | The styles of the card templates: an API key's card leaves out the user facts (accepted from, passkeys, password) |
| [`SimpleAuth.js`](SimpleAuth.js) | The five pages (`Sw.SimpleAuth`) |
| [`SimpleAuth.css`](SimpleAuth.css) | The hash generator form, the fill layout of the users and API key tables, the key value, the invite dialog and the accept page styles |

## Relationships

- **Part of:** [SysWeaver.Auth.Core](../../README.md)
- **Used by:** [`SimpleAuthorizer.cs`](../../SimpleAuthorizer.cs) (menu entries), [`SimpleAuthorizer_ApiKeys.cs`](../../SimpleAuthorizer_ApiKeys.cs) and [`SimpleAuthorizer_StoredUsers.cs`](../../SimpleAuthorizer_StoredUsers.cs) (web APIs)
- **Uses:** `Auth.js` (`Sw.Auth`), `AuthUi.js` (`Sw.AuthUi`), `Auth.css` of [SysWeaver.MicroService.Auth](../../../SysWeaver.MicroService.Auth/srcWeb/auth/README.md); `sw/core.js`, `sw/ui.js`, `sw/ui.css`, `common/theme.css` of SysWeaver.HttpServer

## Behavior

Includes: `../sw/core.js`, `../sw/ui.js`, `Auth.js`, `AuthUi.js`, `SimpleAuth.js`; `../common/theme.css`, `../sw/ui.css`, `Auth.css`, `SimpleAuth.css`.

### Password hash generator (`pwdGenMain`)

A form page (`Sw.PageLayout` type "form", `body.Top`) with two cards. The *User* card has *Username* and *Password* (`Sw.TextBox`, show / hide), the rules of the server's fixed policy (`Api/debug/simpleAuth/GetPasswordPolicy`) listed under the password, a *Generate password* button (fills in a random password that meets the policy and copies it to the clipboard) and the leak check as a badge next to it. `Sw.Form` shows the messages under the fields ("Enter a user name.", "Enter a password.", policy errors), only for fields the user touched. The *Configuration line* card (sub title "user : hash", a *Copy* action in its head) shows "Computing.." and then `user : $s1$iterations$salt$storedKey`, the line for the SimpleAuthorizer user configuration (and for *Add user* on the stored users page): a SCRAM verifier (see `ScramVerifier` in [`Scram.cs`](../../Scram.cs)) of `b64(sha256(password|salt))` with a random 16 byte salt, computed in the page (PBKDF2, `Sw.Auth.Pbkdf2`), which can't be used to sign in. The salt is fetched once per user name (`Api/debug/simpleAuth/GetAuthSalt`), the iteration count and binding string once (`Api/debug/simpleAuth/GetVerifierParams` -> `{Iterations, Binding}`, from `ScramIterations` / `AppHashString`); a failure shows a fail toast. While the input is invalid the line shows the "empty" token and *Copy* is disabled with the reason. The leak check runs for a valid password once a user name is entered, once per password. Newest computation wins. The page ignores user changes (`Sw.Session.IgnoreUserChanges`).

### API keys (`keyManMain`)

Includes also `../edit/Edit.js`, `../explore/table.js` and `../explore/table.css` (`Sw.Table`). `Api/simpleAuth/ApiKeysSupported` must return the tokens of a new key (null: fail toast "Can't manage API keys for this service!", exception: "Not authorized to manage API keys!"; refused: the shared "not allowed" state, naming the user and the role). A `Sw.PageLayout` "fill" page (as *Accounts*) whose description warns that anyone who has a key can call the service, with the header action *Create API key* and the data table `Api/simpleAuth/ApiKeysTable` (`ApiKeyManagementAuth`, not cached; table by default, the card `apikey` of [`cards.html`](cards.html)). A row never holds the key itself, only *Name*, *Auth* (the tokens), *Addresses* (the allowed client addresses or networks, empty = any address; the card says "Any address"), *Created*, *Created by*, *Created by ip* (the user that created the key and its client address, empty for keys created before this was recorded) and *Sessions* (signed in with the key right now). Row actions:

- *Copy key* (client action `!simpleAuthKeyCopy:<name>`: reads `name:key` with `GetApiKey` (audited, the key masked in the audit log) and copies it; the announcement is `The API key "name" copied` through `Sw.Clipboard.Copy` `What`, never the secret, with no toast; tool tips never contain the secret),
- *Copy basic authentication value* and *Copy authorization header* (client actions `!simpleAuthKeyCopyBasic:<name>` / `!simpleAuthKeyCopyHeader:<name>`: read the key the same way and copy `Basic [Base64(name:key)]` or `Authorization: Basic [Base64(name:key)]`, UTF-8 then base64: the key is the user and password of basic authentication; the same words as the key menu of the MCP debug page; announced the same way, never the secret),
- *Show key* (`!simpleAuthKeyShow:<name>`: a dialog with the `name:key` in clear text (monospace, select all) and the buttons *Download* (`<name>_<AppName>.txt` with `# API credentials for accessing the <AppDisplayName> service at <baseUrl>` and the key line; baseUrl = page url up to `/auth/`, names from `AppInfo`), *Copy* and *Close*),
- *Change tokens* (`!simpleAuthKeyTokens:<name>:<tokens>`, the "Tokens of "<name>"" dialog: comma separated, at least one, each `service` or `service_<scope>` with a scope of letters, digits, `_`, `-` and `.`, or `*`, at most 64 chars; checked while typing, the reason at the field and *Save* disabled with it; saved with `SetApiKeyTokens {Name, Tokens}`, a refusal is shown at the field),
- *Allowed addresses* (`!simpleAuthKeyAddresses:<name>:<addresses>`, the "Allowed addresses of "<name>"" dialog: a comma separated list of IP addresses or networks, ex: `10.0.0.5, 192.168.1.0/24`, empty = any address; saved with `SetApiKeyAddresses {Name, Addresses}`, a refusal is shown at the field),
- *Remove* (confirmed, final, `RemoveApiKeyRow` with the row's unguessable token).

The table refreshes after a changing action. *Create API key* opens a dialog with a *Name* field (max 64, filtered live to letters, digits, `_`, `-`; the dialog says so in a visible note, and left out characters are named at the field, ex: "Left out spaces, "!": a name may only have letters, digits, "_" and "-".") and a *Tokens* field (prefilled with the tokens of `ApiKeysSupported`, checked as in the tokens dialog). Enter or the button submits; the button is disabled with the reason while the name is empty or the tokens are invalid. `AddApiKey {Name, Tokens}` returns the new `name:key`, which is copied to the clipboard (toast `Key "name" created and copied to the clipboard.`); a refusal (ex: the name exists) is a fail toast with the server's reason; the table refreshes after it.

### Accounts (`userManMain`)

The users and the API keys of the service in one place. For a user manager (the "admin" or "debug" token) or an API key manager. Includes also `../edit/Edit.js`, `../explore/table.js` and `../explore/table.css` (`Sw.Table`, from SysWeaver.HttpServer.ExploreModule). `Api/simpleAuth/StoredUsersSupported` and `Api/simpleAuth/ApiKeysSupported` are asked without a toast: at least one must say yes (neither: the shared "not allowed" state when refused, else the fail toast "Can't manage users or API keys for this service!"). A `Sw.PageLayout` "fill" page (as the Users page of the user manager) with the header actions *Create API key* (an API key manager: the create dialog of the API keys page), *Add user* (a user manager) and *Invite user* (a user manager, only when invitations are enabled; the primary one) and the tabs:

- *Accounts*: the data table `Api/debug/simpleAuth/UsersTable` (role admin or ops, not cached): every user and API key of the simple authorizer with *Type* (`Config`: the service configuration, `File`: the user file, `Stored`: added in the app or by an invitation, `ApiKey`: an API key; a tag with the kind's icon and colour, `UserRow.TypeLooks`), *Auth*, *Domain*, *Created* (Config: the last write time of the `*.Services.json` file, File: the last write time of the user file, Stored and ApiKey: when it was added, empty for users and keys added before this was recorded), *Created by* and *Created by ip* (Stored and ApiKey: the user that added it and its client address; for an invited user the user that created the invitation and the address it was created from), *Accepted ip* (an invited user: the client address the invitation was accepted from), *Sessions* (signed in sessions right now), *Passkeys* and *Password* (false: a stored user that signs in with passkeys only; empty for API keys). Stored users have the row actions *Change tokens* (a client action of the page, `!simpleAuthTokens:<name>:<tokens>` handled by `Sw.Cells.ClientActions.simpleAuthTokens`: the "Tokens of "<name>"" dialog, `SetStoredUserTokens {Name, Tokens}`) and *Remove* (confirmed, final, `RemoveStoredUserRow` with the row's unguessable token); both are hidden for a user that has tokens the caller doesn't have, and for callers that may not manage users. API keys have *Copy key*, *Copy basic authentication value*, *Copy authorization header*, *Change tokens*, *Show key*, *Allowed addresses* (the client actions of the API keys page) and *Remove* (confirmed, final, `RemoveApiKeyRow` with the row's token) for callers that may manage API keys (`ApiKeyManagementAuth`), and then their allowed addresses (*Addresses*, hidden in the grid, a sub title of the card). The grid shows the first action of a row as a button (*Change tokens* for a user, *Copy key* for a key) and the others in the row's menu; the card (`user` of [`cards.html`](cards.html)) has the menu at the top right. The caller's own account (*Me*, hidden, `TableDataMarkRow`) is marked: an accent tint and edge in the grid, an accent outline around its card; its menu has *Show profile* (`&Profile.html`, the profile page of the auth manager service, in the same tab; the only action of an own account the caller can't change, ex: a user of the configuration).
- *Invitations* (only when invitations are enabled): the data table `Api/debug/simpleAuth/InvitesTable` (role admin; the creator and its client address, *Created by ip*, among the columns) with the row action *Remove* (`RemoveInvite`); made when the tab is shown and removed when another tab is, the number of active invitations is the tab badge. The selected tab is kept for Back / reload (`Sw.History` "SimpleAuthUsersTab"), `?tab=invitations` opens the invitations.

*Add user* opens a dialog with a *User line* field (paste `username : $s1$...` from the *Generate password hash* page, linked in the dialog text; checked for a name and a `$s1$` verifier while typing), a *Tokens* field and an optional *Domain* field; `AddStoredUser {Auth, Tokens, Domain}`, a refusal (ex: the name exists, the "debug" token given by a user without it) is a fail toast with the server's reason. The users table refreshes after it.

*Invite user* (only when `InvitesSupported` returns the minutes a link can be used, `SimpleAuthorizerParams.InviteExpirationMinutes`, default 240) opens a dialog with an optional *Forced user name*, *Tokens* and *Domain*. The tokens and the domain are remembered in the session storage (`SysWeaver.SimpleAuth.Invite`, this tab only) and fill the dialog the next time; a *Reset* icon button clears every field and the stored values. *Create link* calls `CreateInvite {ForcedName, Tokens, Domain}` (role admin, 10 calls per minute for the process, audited with only the SHA256 of the returned token), which returns a random token; the link `<site>/auth/accept.html?t=<token>` is copied to the clipboard (a toast says how long it works; when copying fails the link is shown once in a dialog). The invitations tab (and its badge) refreshes after it.

### Accept an invitation (`acceptMain`)

`accept.html?t=<token>` (a landing page, no dialog). Without a token: "This invitation link is incomplete". When a user is signed in: a warning with a *Sign out* button (the new user is signed in on this session). Else `GetInviteInfo` (open, 20 per minute, audited with the token's SHA256) returns `{ForcedName, Domain, Tokens, PasswordPolicy, Iterations, Binding}`; an unknown, used or expired token gets a made up answer of the same shape (only accepting fails). The page shows *User name* (read only when forced), *Domain* (read only, only when set), *Tokens* (read only `sw-tag` pills, only when set) and *Password* (generator, the policy "?" button, the rules checklist, leak check). *Create user* is disabled with the first problem; it gets the salt of the name (`Api/debug/simpleAuth/GetAuthSalt`), computes the SCRAM verifier in the page (as the hash generator) and calls `AcceptInvite {Token, Name, Verifier}` (open, 20 per minute, audited with the token's SHA256 and the verifier masked). The server checks the name, removes the invitation (only one caller can use it), adds the stored user with the invitation's tokens and domain, and signs it in; the page then opens the start page. A failure (ex: the name is taken, the invitation is gone) is shown in the status line.

`GetInviteInfo` also returns `Passkeys` (`SimpleAuthorizerParams.AllowPasskeys`). When it is true, the passkey service runs (`Sw.AuthUi.LoadPassKeys`) and the browser supports passkeys, a *Password* / *Passkey* choice (`Sw.AuthUi.Segments`) is shown above the password. *Passkey* hides the password and its rules, shows what the browser will ask, and the button becomes *Create user with passkey*: `CheckInvite {Token, Name}` (open, 20 per minute, audited; checks the invitation and that the name is free, nothing is used up) and then `Sw.PassKey.NewAccount("<token>:<name>")` (just the token when the name is forced). The passkey service creates the passkey, the server uses up the invitation, adds the stored user without a password and signs it in; the page opens the start page. Cancelling the browser prompt shows nothing, other failures show the passkey error text.

### My password (`myPasswordMain`)

`MyPassword.html` (an account page, menu User/AddMyPassword "Add a password" or User/MyPassword "Change password", only for a signed in stored user). `GetOwnPassword` (signed in, the caller's own stored user) returns `{Name, HasPassword, PassKeys, AuthSalt, Salt, CurrentIterations, Iterations, Binding, PasswordPolicy}`.

The page shows the new password (*New password*, or *Password* without one: generator, policy, rules, leak check) and the buttons:

- *Change password* (*Add password* without one): enabled once the new password follows the rules.
- *Remove password* (only with a password): enabled when the user has a passkey (else disabled with the reason); confirmed; the passkeys are then the only way to sign in.

Either button then confirms who the user is, so a user that forgot its password but has a passkey can still change or remove it:

- Without a password: the browser's passkey prompt at once (`Sw.PassKey.Verify`).
- With a password: the dialog *Confirm it is you* with *Current password* (Enter or the action button) and, when the user has a passkey and the browser can use it, *Use a passkey*.

The passkey check is the passkey service's verify ceremony (`Api/auth/passkey/GetVerifyChallenge`, `Verify`: only the user's own passkeys, the session is not changed; the challenge is fetched when the page opens, so the prompt opens right from the click). It returns a proof from the authorizer (`GetPassKeyProof`: single use, 2 minutes). The password never leaves the page: the proof of the current one is its SCRAM stored key (made with `Salt`, `CurrentIterations` and `Binding` of the current verifier), the new one is sent as a verifier (as on the accept page). `SetOwnPassword {Current | PassKeyProof, Verifier}` and `RemoveOwnPassword {Current | PassKeyProof}` are audited and rate limited; a wrong or expired proof is refused, and a user without a password must use a passkey. The user's other sessions are signed out, this one stays signed in, and the page reloads to show the new state.

## JavaScript reference (`SimpleAuth.js`)

| Member | Description |
|---|---|
| `pwdGenMain()` / `keyManMain()` / `userManMain()` / `acceptMain()` / `myPasswordMain()` | Page entry points (globals; also `Sw.SimpleAuth.*`). |
| `Sw.SimpleAuth.inviteStoredUser(minutes)` | The invite user dialog; true if an invitation was created (its link copied). |
| `Sw.SimpleAuth.isApiKeysSupported(onDenied)` | API key support / authorization gate: the tokens of a new key, or false (fail toasts; a refused request calls `onDenied(error)` instead when given: KeyMan shows the shared "not allowed" state, `Sw.Page.ShowNotAllowed`, naming the user and the role). |
| `Sw.SimpleAuth.isStoredUsersSupported(onDenied)` | The same gate for the stored users (true or false). |
| `Sw.SimpleAuth.removeApiKey(name)` | Confirm and remove an API key; true if removed. |
| `Sw.SimpleAuth.createApiKey(defaultTokens)` | The create key dialog; true if a key was created. |
| `Sw.SimpleAuth.addStoredUser()` | The add user dialog; true if a user was added. |

Server: `Api/debug/simpleAuth/{GetAuthSalt, GetVerifierParams, GetPasswordPolicy, UsersTable, InvitesTable, RemoveInvite}`, `Api/simpleAuth/{ApiKeysSupported, AppInfo, GetApiKeys, GetApiKey, ApiKeysTable, AddApiKey, RemoveApiKey, RemoveApiKeyRow, SetApiKeyAddresses, SetApiKeyTokens, StoredUsersSupported, AddStoredUser, RemoveStoredUserRow, SetStoredUserTokens, InvitesSupported, CreateInvite, GetInviteInfo, CheckInvite, AcceptInvite, GetOwnPassword, SetOwnPassword, RemoveOwnPassword}`; the passkey service (`auth/Passkey.js`) for a new user with a passkey.

## CSS reference (`SimpleAuth.css`)

| Selector | Description |
|---|---|
| `.auth-hashgen-form`, `.auth-hashgen-pwd`, `.auth-hashgen-rules`, `.auth-hashgen-tools`, `.auth-hashgen-leak` | The password hash generator form: field stack, policy rules under the password, generate button and leak badge row. |
| `.auth-hashgen-line` (`.auth-hashgen-empty`, `.auth-hashgen-busy`), `.auth-hashgen-note` | The configuration line (monospace, select all; the "empty" token, the computing state) and the note under it. |
| `.auth-users-table`, `.auth-users-tabs` | The fill layout of UserMan.html and KeyMan.html: the tabs and the table hosts fill the rest of the page. |
| `.auth-invite-head`, `.auth-invite-tools` | The invite user dialog: the text with the *Reset* icon button on its right. |
| `.auth-invite-tokens`, `.auth-invite-pills`, `.auth-invite-fixed` | The accept page: the read only tokens as `sw-tag` pills, the read only fields. |
| `.auth-key` | The API key in the *Show key* dialog of KeyMan.html (monospace, wraps anywhere, select all). |

Icon classes (`IconKey`, `IconUsers`, `IconLock`, `IconEdit`, `IconCopy`, `IconDownload`, `IconRemove`, `IconAdd`, `IconWarning`) come from `sw/ui.css`; the card, list and dialog styles from `Auth.css`.
