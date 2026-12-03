# SysWeaver.Auth.Core

[⬆ SysWeaver overview](../README.md)

> Authentication core: the `AuthManager` that validates users across any number of pluggable authorizers and caches Authorization header results, the authorizer contract, a configuration-based `SimpleAuthorizer` with API keys, password policies and localizable message templates.

| | |
|---|---|
| **Layer** | Security |
| **Kind** | Library |

## Purpose

Separate *who can log in and with which tokens* from the web server. The server only asks the `AuthManager`; the manager consults its authorizers (a static user list, a database-backed user manager, passkeys, …) in order, and caches the results of HTTP `Authorization` headers.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Http["HTTP server<br/>sessions, WebApiAuth checks"] --> AM["AuthManager<br/>header cache"]
  AM --> A1["SimpleAuthorizer<br/>users from config or file, API keys"]
  AM --> A2["UserManagerService<br/>MySQL users"]
  AM --> A3["other AuthorizerBase implementations"]
```

The manager is normally created by `AuthManagerService` in [SysWeaver.MicroService.Auth](../SysWeaver.MicroService.Auth/README.md), which also picks up every authorizer registered in the manifest (`SimpleAuthorizer` can be added there directly).

## Key features

- Multiple authorizers behind one manager, each with a unique user guid prefix; supported methods are basic auth, bearer tokens, SCRAM, the one-time-pad secure login (`SecureAuth`, for authorizers with their own hashing, ex: SolidAdmin) and one-time tokens from external authorizers (`TokenAuth`, ex: `auth/redirect?u=<url>&t=<token>`)
- A successful login yields an `Authorization`: user identity, guid and the set of lower case *tokens* (roles) that `[WebApiAuth]` checks against, plus shared per-user data
- Cache of successful `Authorization` header results, invalidated when an authorizer reports a change
- SCRAM style login (RFC 5802 / 7677, see [`Scram.cs`](Scram.cs)): authorizers store a verifier (`StoredKey = SHA256(HMAC(PBKDF2-SHA256(H + "|" + binding, salt, iterations), "Client Key"))`, where `H = SHA256(password|salt)` is computed by the client) instead of a password equivalent hash, and the client proves the password with a proof bound to a one-time pad and a client nonce. A stolen verifier can't be used to sign in and costs PBKDF2 per guess. The binding string ties stored values to an application. Authorizers opt in with `ScramDefaults` / `GetScramInfoAsync` / `ScramAuth`; the others (ex: SolidAdmin) use the `SecureAuth` login (`SHA256(H|pad)`). An unknown user gets a fake salt and fake SCRAM parameters that look like real ones: keyed (HMAC with a random key stored in `KeyValueStore.AllApp`, so it is stable across restarts), so nobody can compute it and tell an unknown user from a real one. With several authorizers an unknown user is made to look like a user of one of them, chosen per user name from the same key (the last 3 bytes of an HMAC of the lower cased name, modulo the number of authorizers): its salt format, SCRAM parameters and password policy (`GetPasswordPolicy`) are used, so neither tells who has an account
- `SimpleAuthorizer`: users defined as `user:password[:tokens[:domain]]` lines in the parameters or a monitored file, the password is a `$s1$...` SCRAM verifier (from the *Generate password hash* page, the `hash` verb of the service host or `AuthTools.ComputeSimpleVerifier`) or a clear text password (a 44 char password hash is refused). Sign in is SCRAM only. `AppHashString` binds stored values to the application (default: the entry assembly name), `ScramIterations` sets the PBKDF2 cost. Header auth (basic / bearer) is only for API keys unless `AllowBasicAuth` is set (basic auth compares the password hash, no PBKDF2 per request, so it only works for users with a clear text password). API keys (usable as bearer tokens and basic auth, never as one-time tokens) are managed from the web UI (audited; the *Accounts* page lists them with the users, the key itself is only read on demand, `GetApiKey`), record when, by whom and from which client address they were created, can be restricted to client addresses / networks, and have their own tokens: at least one, each "service", "service_<scope>" or "*" (`ApiKeyAuth` is the default of a new key, default "Service"). A key only gets access to end points that require one of its tokens; the "any logged in user" end points (`""`, `"*"` or a `"*"` among other tokens, ex: `"Service,*"`) need the "*" token (`Authorization.IsApiKey`, `Authorization.IsAnyUser`); each service token is a token of its own ("service_<scope>" does not fulfill "service"), and a requirement with a service token ("service" or "service_<scope>") is also fulfilled by "debug" and "dev" (`Authorization.ServiceImpliedTokens`). Stored users (`AllowStoredUsers`, default true): users added at run time from a `user : $s1$...` line, tokens and an optional domain, stored encrypted in `KeyValueStore.AllApp`, managed (audited) by "admin" or "debug" users, each with when, by whom and from which client address it was added (an invited user: the creator of the invitation and its address, and the address it was accepted from); only a "debug" user may give the "debug" token, or change or remove a user that has it. Invitations (`InviteExpirationMinutes`, default 240, 0 disables): an admin creates a one time link `auth/accept.html?t=<token>` (optional forced name, tokens, domain; in memory only, keyed by the SHA256 of the token, which is all the audit log and the *Invitations* tab of the *Accounts* page show); the invited person chooses a password or, when passkeys are allowed, creates a passkey instead (and a name), becomes a stored user and is signed in (`IAuthorizedRequest.SignIn`). A stored user without a password signs in with its passkeys only (its last passkey can't be removed); on the *My password* page (menu User/AddMyPassword "Add a password" without a password, User/MyPassword "Change password" with one; `GetOwnPassword`, `SetOwnPassword`, `RemoveOwnPassword`, audited) a signed in stored user adds a password, changes it or removes it (only with a passkey), after it proves who it is with the current password (its SCRAM stored key) or one of its passkeys (the passkey service's verify ceremony, `GetPassKeyProof`: a single use proof, 2 minutes; a user that forgot its password, and a user without one); the user's other sessions are signed out, the calling session signs in again and keeps that it signed in with a passkey (`IAuthorizedRequest.CallerPassKey`, `SignIn(auth, passKey)`). Removing a stored user also removes its passkeys
- Admin pages to generate password verifiers (role ops), and the *Accounts* page: every user and API key, where users are added, invited and removed and API keys created and managed (menu `Admin/...`)
- No role escalation (`AuthTools.TokensNotHeld`): a caller may only give tokens it has itself, and only change or remove a stored user whose tokens it all has (`StoredUserInfo.CanChange`); a "debug" caller has every token, a call without a caller has none. The user manager uses the same rule for invitations and account administration.
- Password policies (length and character classes) reported to clients so the UI can validate early
- Managed texts: localizable text, mail and Markdown templates with variables, loaded from files, embedded resources or literal text and reloaded when files change (used by the account flows)
- `NameGen`: random, human friendly nick names (deterministic per user guid)
- `IAuthorizedRequest`: the caller of a web api for services that can't reference the http server; an api method may take it as its trailing parameter instead of `HttpServerRequest` (`CallerAuth`, `CallerIp`; ex: `SimpleAuthorizer` records who created an API key and from which address)
- Optional profile facts on any authorizer ([`AuthorizerBase_Profile.cs`](AuthorizerBase_Profile.cs)), for the profile page of SysWeaver.MicroService.Auth: `GetProfileFactsAsync` (`UserProfileFacts`: phone, created, the kind of account; `SimpleAuthorizer` says "Built-in user"), `CanChangeNickName` and `ChangeNickNameAsync` (the defaults: nothing known, no change). `HasPasswordLogins` (true when `GetSaltAsync` is overridden) keeps token only authorizers out of the made up answers for unknown users; `AuthManager.LegacyLogins` tells whether an authorizer with password users lacks SCRAM
- Optional passkey storage on any authorizer ([`AuthorizerBase_PassKey.cs`](AuthorizerBase_PassKey.cs)): `SupportPasskeys` plus virtual CRUD methods on plain records (`PassKeyData`, no Fido2 types; `GetPassKey`, `GetPassKeys`, `FindPassKeys`, `AddPassKey`, `UsePassKey`, `RenamePassKey`, `DeletePassKey`, ...) and the optional token flows (`SupportPasskeyTokens`). The passkey service (SysWeaver.MicroService.PassKey) uses every authorizer that supports them. `SimpleAuthorizer` stores its users' passkeys in `KeyValueStore.AllApp` (`AllowPasskeys`, default true; API key users can't have passkeys). Its token flows: a share token (`GetPassKeyShareToken`, single use, 10 minutes: add a passkey on another device with a QR code) and the passkey token of an invitation (`"<invitation token>"` or `"<invitation token>:<name>"`, `CreateUserWithPassKey`: the invitation is used up and a stored user without a password is added and signed in; `CheckInvite` checks the invitation and the name before the passkey is made)

## Key components

- [`AuthManager`](AuthManager.cs) — validates users across all authorizers and caches header results
- [`AuthorizerBase`](AuthorizerBase.cs) — the contract every source of users implements
- [`Authorization`](Authorization.cs) — the result of a login: identity, tokens and per-user data
- [`SimpleAuthorizer`](SimpleAuthorizer.cs) — configuration or file based users with API keys ([`SimpleAuthorizer_ApiKeys.cs`](SimpleAuthorizer_ApiKeys.cs)), stored users ([`SimpleAuthorizer_StoredUsers.cs`](SimpleAuthorizer_StoredUsers.cs)), invitations ([`SimpleAuthorizer_Invites.cs`](SimpleAuthorizer_Invites.cs)) and passkeys ([`SimpleAuthorizer_PassKey.cs`](SimpleAuthorizer_PassKey.cs))
- [`Scram.cs`](Scram.cs) — `ScramVerifier`, `ScramInfo`, `ScramTools`: the SCRAM verifier format and proof checks
- [`DataProtection`](../SysWeaver.Storage/DataProtection.cs) (in SysWeaver.Storage, namespace `SysWeaver.Security`, shared with other services) — keyed lookup hashes and AES-GCM encryption of stored values
- [`AuthorizerBase_PassKey.cs`](AuthorizerBase_PassKey.cs) — the optional passkey storage contract of authorizers
- [`ManagedMessages`](ManagedMessages.cs) — localizable message templates for e-mail, text and Markdown

## Using it

```json
[
  { "Type": "SysWeaver.Auth.SimpleAuthorizer, SysWeaver.Auth.Core",
    "Params": { "Users": [ "admin:<$s1$-verifier-or-password>:Admin, Ops" ] } },
  { "Type": "SysWeaver.MicroService.AuthManagerService, SysWeaver.MicroService.Auth" }
]
```

## Limitations and considerations

- `SimpleAuthorizer` is meant for small, static user sets (operators, services); use [SysWeaver.MicroService.UserManager](../SysWeaver.MicroService.UserManager/README.md) for self-service accounts
- Clear text passwords in configuration work but should be replaced with `$s1$` verifiers (a users file with verifiers can't be used to sign in)
- API keys are stored encrypted in the application key/value store (`KeyValueStore.AllApp`, see [`DataProtection.cs`](../SysWeaver.Storage/DataProtection.cs), `DataProtection.Default`: the secret is stored sealed to the machine (TPM when available) in an administrator only store, so a copied key list or store can't be read on another machine and other local users can't read or replace the secret; an administrator of the machine can read it). Anyone with the API key management role can read the keys (they only give "service" / "service_<scope>" access, and "any logged in user" access with the "*" token)
- `MachineSecretsBackup` / `MachineSecretsBackupConsole`: backup and restore of the machine key and the data protection secrets of all applications on the computer (a password protected zip, PBKDF2-SHA256 with 1 000 000 iterations), used by the `backup_tpm` / `restore_tpm` service host verbs and the SwBackupSecrets tool; a restore shows exactly what changes and never replaces a different secret without confirmation
- `DataProtection` (lookup hashes and AES-GCM encrypted values with a per row random, the secret sealed in an administrator only store) protects stored personal data and keys: losing the key value store (or moving the data to another computer without the secret) makes the protected values unreadable. Back it up. Shared data (ex: a user database) uses `DataProtection.GetConfigured`, selected by `AppInfoParams.DataProtectionSecret` (a name, shared by the applications on a computer) or `AppInfoParams.DataProtectionSecretFile` (a file with the name); secrets are always random and stored sealed (machine bound)
- A removed user or changed password can still be used with a cached `Authorization` header until the cache entry expires (30 seconds by default), unless the authorizer reports the change
- `AuthManager` doesn't issue or consume one-time pads itself; the login service does
- `SimpleAuthorizer` passwords can't contain `:` or `|`, and clear-text passwords that fail the password policy are skipped with a warning
- A managed text string that isn't an existing file or embedded resource is used as the literal text, so a missing file silently becomes its path

## Folder layout

| Folder | Content |
|---|---|
| [`srcWeb/`](srcWeb/README.md) | `SimpleAuthorizer` web pages (password verifier generator, API key management with address restrictions) and the card template of the users table, compressed and embedded at build time |

## Relationships

- **Project:** [`SysWeaver.Auth.Core.csproj`](SysWeaver.Auth.Core.csproj)
- **Builds on:** [SysWeaver.Common](../SysWeaver.Common/README.md), [SysWeaver.Compression](../SysWeaver.Compression/README.md), [SysWeaver.MicroServices](../SysWeaver.MicroServices/README.md), [SysWeaver.Storage](../SysWeaver.Storage/README.md), [SysWeaver.TableData](../SysWeaver.TableData/README.md)
- **Used by:** [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md), [SysWeaver.MicroService.AspHttpServer](../SysWeaver.MicroService.AspHttpServer/README.md), [SysWeaver.MicroService.Auth](../SysWeaver.MicroService.Auth/README.md), [SysWeaver.MicroService.HttpServer](../SysWeaver.MicroService.HttpServer/README.md), [SysWeaver.MicroService.NetHttpServer](../SysWeaver.MicroService.NetHttpServer/README.md), [SysWeaver.MicroService.UserStorage](../SysWeaver.MicroService.UserStorage/README.md)
