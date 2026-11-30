# auth

[⬆ srcWeb](../README.md)

> The web pages of `SimpleAuthorizer`: a generator for password verifiers (`$s1$...`), the API key management page and the stored users page, served under `auth/`.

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
| [`KeyMan.html`](KeyMan.html) | "API key management" (menu Admin/KeyMan "API-key management", only when `CanManageKeys`), calls `keyManMain()` |
| [`UserMan.html`](UserMan.html) | "Built-in users" (menu Admin/UserMan, only when `CanManageUsers`: the "admin" or "debug" token), calls `userManMain()` |
| [`accept.html`](accept.html) | "Accept invitation" (no menu, opened from an invitation link `accept.html?t=<token>`), calls `acceptMain()` |
| [`cards.html`](cards.html) | Not a page: the card templates `user` (`SimpleAuthorizer.UsersTable`, `[TableDataCard("+user@auth/cards")]`) and `invite` (`SimpleAuthorizer.InvitesTable`) of the "Built-in users" page |
| [`SimpleAuth.js`](SimpleAuth.js) | The four pages (`Sw.SimpleAuth`) |
| [`SimpleAuth.css`](SimpleAuth.css) | The hash generator form, the key list, the key value, the invite dialog and the accept page styles |

## Relationships

- **Part of:** [SysWeaver.Auth.Core](../../README.md)
- **Used by:** [`SimpleAuthorizer.cs`](../../SimpleAuthorizer.cs) (menu entries), [`SimpleAuthorizer_ApiKeys.cs`](../../SimpleAuthorizer_ApiKeys.cs) and [`SimpleAuthorizer_StoredUsers.cs`](../../SimpleAuthorizer_StoredUsers.cs) (web APIs)
- **Uses:** `Auth.js` (`Sw.Auth`), `AuthUi.js` (`Sw.AuthUi`), `Auth.css` of [SysWeaver.MicroService.Auth](../../../SysWeaver.MicroService.Auth/srcWeb/auth/README.md); `sw/core.js`, `sw/ui.js`, `sw/ui.css`, `common/theme.css` of SysWeaver.HttpServer

## Behavior

Includes: `../sw/core.js`, `../sw/ui.js`, `Auth.js`, `AuthUi.js`, `SimpleAuth.js`; `../common/theme.css`, `../sw/ui.css`, `Auth.css`, `SimpleAuth.css`.

### Password hash generator (`pwdGenMain`)

A form page (`Sw.PageLayout` type "form", `body.Top`) with two cards. The *User* card has *Username* and *Password* (`Sw.TextBox`, show / hide), the rules of the server's fixed policy (`Api/debug/simpleAuth/GetPasswordPolicy`) listed under the password, a *Generate password* button (fills in a random password that meets the policy and copies it to the clipboard) and the leak check as a badge next to it. `Sw.Form` shows the messages under the fields ("Enter a user name.", "Enter a password.", policy errors), only for fields the user touched. The *Configuration line* card (sub title "user : hash", a *Copy* action in its head) shows "Computing.." and then `user : $s1$iterations$salt$storedKey`, the line for the SimpleAuthorizer user configuration (and for *Add user* on the stored users page): a SCRAM verifier (see `ScramVerifier` in [`Scram.cs`](../../Scram.cs)) of `b64(sha256(password|salt))` with a random 16 byte salt, computed in the page (PBKDF2, `Sw.Auth.Pbkdf2`), which can't be used to sign in. The salt is fetched once per user name (`Api/debug/simpleAuth/GetAuthSalt`), the iteration count and binding string once (`Api/debug/simpleAuth/GetVerifierParams` -> `{Iterations, Binding}`, from `ScramIterations` / `AppHashString`); a failure shows a fail toast. While the input is invalid the line shows the "empty" token and *Copy* is disabled with the reason. The leak check runs for a valid password once a user name is entered, once per password. Newest computation wins. The page ignores user changes (`Sw.Session.IgnoreUserChanges`).

### API keys (`keyManMain`)

`Api/simpleAuth/ApiKeysSupported` must return the tokens of a new key (null: fail toast "Can't manage API keys for this service!", exception: "Not authorized to manage API keys!"; a warning icon). The page description warns that anyone who has a key can call the service. The card lists the keys of `GetApiKeys` (`{Name, Key, Tokens, Addresses}`, `Key` is `"name:key"`): name, key value (monospace; masked with dots by default, a *Show the key* toggle (eye) reveals it, selectable only when shown; screen readers hear "Key hidden" instead of the dots), a *Tokens* line (ex: "Tokens: service, service_translate"), an *Allowed from* line ("any address" when empty) and icon buttons:

- *copy* (`name:key`; the button confirms in place and the announcement is `The API key "name" copied` through `Sw.Clipboard.Copy` `What`, never the secret, with no toast; tool tips never contain the secret),
- *download* (accessible name `Download the credentials file of "name"`, the tool tip warns that the file holds the key as plain text; `<name>_<AppName>.txt` with `# API credentials for accessing the <AppDisplayName> service at <baseUrl>` and the key line; baseUrl = page url up to `/auth/`, names from `AppInfo`),
- *edit tokens* (`IconLock`, the "Tokens of "<name>"" dialog: comma separated, at least one, each `service` or `service_<scope>` with a scope of letters, digits, `_`, `-` and `.`, at most 64 chars; checked while typing, the reason at the field and *Save* disabled with it; saved with `SetApiKeyTokens {Name, Tokens}`, a refusal is shown at the field),
- *edit addresses* (`IconEdit`, the "Allowed addresses of "<name>"" dialog: a comma separated list of IP addresses or networks, ex: `10.0.0.5, 192.168.1.0/24`, empty = any address; saved with `SetApiKeyAddresses {Name, Addresses}`, a refusal is shown at the field),
- *remove* (`Sw.Dialog.Confirm`: title "Remove key", "The key "<name>" will be removed! Services and scripts that use it stop working at once, and a removed key can't be restored. Are you sure?", "Yes, remove it!" / "No, keep it!"; a danger dialog: "No, keep it!" has the focus, Enter and Escape never remove; `RemoveApiKey`; then the focus goes to the Remove button of the next key, else the previous one, else *Create new key*).

*Create new key* opens a dialog with a *Name* field (max 64, filtered live to letters, digits, `_`, `-`; the dialog says so in a visible note, and left out characters are named at the field, ex: "Left out spaces, "!": a name may only have letters, digits, "_" and "-".") and a *Tokens* field (prefilled with the tokens of `ApiKeysSupported`, checked as in the tokens dialog). Enter or the button submits; the button is disabled with the reason while the name is empty or the tokens are invalid. `AddApiKey {Name, Tokens}` returns the new `name:key`, which is copied to the clipboard (toast `Key "name" created and copied to the clipboard.`; removing a key closes its copy toast); a refusal (ex: the name exists) is a fail toast with the server's reason. The list refreshes every 30 s and after changes, keeping unchanged items (an item is rebuilt when its key, tokens or addresses change). The GETs (`ApiKeysSupported`, `AppInfo`, `GetApiKeys`) are plain requests (the server's cache headers apply, no cache bypass). A refused refresh (the role was taken away) shows the shared "not allowed" state once and the refresh goes on every 30 s; when a later refresh is allowed again the page loads again. The page keeps the default user change reloads (`KeepUserChanges`).

### Built-in users (`userManMain`)

For users with the "admin" or "debug" token. Includes also `../edit/Edit.js`, `../explore/table.js` and `../explore/table.css` (`Sw.Table`, from SysWeaver.HttpServer.ExploreModule). `Api/simpleAuth/StoredUsersSupported` must be true (false: fail toast "Can't manage users for this service!"; refused: the shared "not allowed" state). A `Sw.PageLayout` "fill" page (as the Users page of the user manager) with the header actions *Add user* and *Invite user* (only when invitations are enabled) and the tabs:

- *Users*: the data table `Api/debug/simpleAuth/UsersTable` (role admin or ops, not cached): every user of the simple authorizer with *Type* (`Config`: the service configuration, `File`: the user file, `Stored`: added in the app or by an invitation, `ApiKey`: an API key), *Auth*, *Domain*, *Created* (Config: the last write time of the `*.Services.json` file, File: the last write time of the user file, Stored: when it was added, empty for users stored before this was recorded and for API keys), *Sessions* (signed in sessions right now) and *Passkeys*. Stored users have the row actions *Change tokens* (a client action of the page, `!simpleAuthTokens:<name>:<tokens>` handled by `Sw.Cells.ClientActions.simpleAuthTokens`: the "Tokens of "<name>"" dialog, `SetStoredUserTokens {Name, Tokens}`) and *Remove* (confirmed, final, `RemoveStoredUserRow` with the row's unguessable token); both are hidden for a user that has tokens the caller doesn't have, and for callers that may not manage users. API keys have *Remove* only (confirmed, final, `RemoveApiKeyRow` with the row's token) for callers that may manage API keys (`ApiKeyManagementAuth`); their tokens are changed on the API key page.
- *Invitations* (only when invitations are enabled): the data table `Api/debug/simpleAuth/InvitesTable` (role admin) with the row action *Remove* (`RemoveInvite`); made when the tab is shown and removed when another tab is, the number of active invitations is the tab badge. The selected tab is kept for Back / reload (`Sw.History` "SimpleAuthUsersTab"), `?tab=invitations` opens the invitations.

*Add user* opens a dialog with a *User line* field (paste `username : $s1$...` from the *Generate password hash* page, linked in the dialog text; checked for a name and a `$s1$` verifier while typing), a *Tokens* field and an optional *Domain* field; `AddStoredUser {Auth, Tokens, Domain}`, a refusal (ex: the name exists, the "debug" token given by a user without it) is a fail toast with the server's reason. The users table refreshes after it.

*Invite user* (only when `InvitesSupported` returns the minutes a link can be used, `SimpleAuthorizerParams.InviteExpirationMinutes`, default 240) opens a dialog with an optional *Forced user name*, *Tokens* and *Domain*. The tokens and the domain are remembered in the session storage (`SysWeaver.SimpleAuth.Invite`, this tab only) and fill the dialog the next time; a *Reset* icon button clears every field and the stored values. *Create link* calls `CreateInvite {ForcedName, Tokens, Domain}` (role admin, 10 calls per minute for the process, audited with only the SHA256 of the returned token), which returns a random token; the link `<site>/auth/accept.html?t=<token>` is copied to the clipboard (a toast says how long it works; when copying fails the link is shown once in a dialog). The invitations tab (and its badge) refreshes after it.

### Accept an invitation (`acceptMain`)

`accept.html?t=<token>` (a landing page, no dialog). Without a token: "This invitation link is incomplete". When a user is signed in: a warning with a *Sign out* button (the new user is signed in on this session). Else `GetInviteInfo` (open, 20 per minute, audited with the token's SHA256) returns `{ForcedName, Domain, Tokens, PasswordPolicy, Iterations, Binding}`; an unknown, used or expired token gets a made up answer of the same shape (only accepting fails). The page shows *User name* (read only when forced), *Domain* (read only, only when set), *Tokens* (read only `sw-tag` pills, only when set) and *Password* (generator, the policy "?" button, the rules checklist, leak check). *Create user* is disabled with the first problem; it gets the salt of the name (`Api/debug/simpleAuth/GetAuthSalt`), computes the SCRAM verifier in the page (as the hash generator) and calls `AcceptInvite {Token, Name, Verifier}` (open, 20 per minute, audited with the token's SHA256 and the verifier masked). The server checks the name, removes the invitation (only one caller can use it), adds the stored user with the invitation's tokens and domain, and signs it in; the page then opens the start page. A failure (ex: the name is taken, the invitation is gone) is shown in the status line.

## JavaScript reference (`SimpleAuth.js`)

| Member | Description |
|---|---|
| `pwdGenMain()` / `keyManMain()` / `userManMain()` / `acceptMain()` | Page entry points (globals; also `Sw.SimpleAuth.*`). |
| `Sw.SimpleAuth.inviteStoredUser(minutes)` | The invite user dialog; true if an invitation was created (its link copied). |
| `Sw.SimpleAuth.isApiKeysSupported(onDenied)` | API key support / authorization gate: the tokens of a new key, or false (fail toasts; a refused request calls `onDenied(error)` instead when given: KeyMan shows the shared "not allowed" state, `Sw.Page.ShowNotAllowed`, naming the user and the role). |
| `Sw.SimpleAuth.isStoredUsersSupported(onDenied)` | The same gate for the stored users (true or false). |
| `Sw.SimpleAuth.removeApiKey(name)` | Confirm and remove an API key; true if removed. |
| `Sw.SimpleAuth.createApiKey(defaultTokens)` | The create key dialog; true if a key was created. |
| `Sw.SimpleAuth.addStoredUser()` | The add user dialog; true if a user was added. |

Server: `Api/debug/simpleAuth/{GetAuthSalt, GetVerifierParams, GetPasswordPolicy, UsersTable, InvitesTable, RemoveInvite}`, `Api/simpleAuth/{ApiKeysSupported, AppInfo, GetApiKeys, AddApiKey, RemoveApiKey, RemoveApiKeyRow, SetApiKeyAddresses, SetApiKeyTokens, StoredUsersSupported, AddStoredUser, RemoveStoredUserRow, SetStoredUserTokens, InvitesSupported, CreateInvite, GetInviteInfo, AcceptInvite}`.

## CSS reference (`SimpleAuth.css`)

| Selector | Description |
|---|---|
| `.auth-hashgen-form`, `.auth-hashgen-pwd`, `.auth-hashgen-rules`, `.auth-hashgen-tools`, `.auth-hashgen-leak` | The password hash generator form: field stack, policy rules under the password, generate button and leak badge row. |
| `.auth-hashgen-line` (`.auth-hashgen-empty`, `.auth-hashgen-busy`), `.auth-hashgen-note` | The configuration line (monospace, select all; the "empty" token, the computing state) and the note under it. |
| `.auth-tool .auth-list.auth-keys` | The key list of KeyMan.html (on phones the action buttons wrap and are 44 px touch targets). |
| `.auth-invite-head`, `.auth-invite-tools` | The invite user dialog: the text with the *Reset* icon button on its right. |
| `.auth-invite-tokens`, `.auth-invite-pills`, `.auth-invite-fixed` | The accept page: the read only tokens as `sw-tag` pills, the read only fields. |
| `.auth-key` (`.auth-key-masked`) | API key value in the list (monospace, wraps anywhere, select all); masked: one line of dots, cut with an ellipsis, not selectable. |

Icon classes (`IconKey`, `IconUsers`, `IconLock`, `IconEdit`, `IconCopy`, `IconDownload`, `IconRemove`, `IconAdd`, `IconWarning`) come from `sw/ui.css`; the card, list and dialog styles from `Auth.css`.
