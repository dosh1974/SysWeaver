# Security

[⬆ Documents](README.md)

> Executive summary of the security model: what protects stored data, sign in, sessions and the protected end points, how abuse is slowed down and trapped, how strong each protection is against each kind of attack, the known weaknesses, and what operators must do.

## Summary

A copy of a users file or database can't be used to sign in: the server stores SCRAM verifiers, not password equivalents. Stored passwords, personal data, API keys and links are useless to someone who only has a copy of the data, sign in requests can't be replayed, and the sign in API's give the same kind of answer for unknown users as for real ones. Every protected end point is checked against the session in the server pipeline, also when a service reads an url on behalf of a user. Another site can't make a signed in browser call an API (cross site request forgery protection). Sign in, token sign in and the password policy are rate limited per process and per client address, repeated probing is slowed down and reported, and clients that probe for leaked secrets (".env", ".git/config" and similar) are trapped: slowed down, fed a decompression bomb and banned. The secrets on the server (the data protection secrets, and the passwords and API keys in key files) are sealed to the machine with the TPM, so a copied key folder, key value store or disc image is useless on another computer, and the machine key and every secret can be backed up to one strongly password protected file.

The main remaining weaknesses are distributed password guessing, phishing of accounts without passkeys, plain http deployments, and machines without a TPM. See [Known weaknesses](#known-weaknesses).

## Key strengths

### Stolen password data can't be used to sign in

- **SCRAM style sign in** (RFC 5802 / RFC 7677): the server stores a verifier, not a password equivalent. A stolen users file or database can't be used to sign in. Finding a password costs a full PBKDF2-SHA256 computation per guess and per user (200 000 iterations by default).
- **No replay:** every sign in proof is bound to a single use, short lived (10 s) server one time pad and a random client nonce. The user name comes from the server side pad, not from the client, so a proof for one user can't be used for another. A captured request (logs, HAR files, inspecting proxies) is worthless.
- **Bound to the application:** stored values include an application binding string, so a value taken from one application doesn't work in another.
- **Constant time comparisons** are used throughout. The browser never sends the password: the proof is computed in the page (Web Crypto, with a verified pure JavaScript fallback for plain HTTP on a LAN).
- **No downgrade:** the page refuses a salt answer without SCRAM unless some users of the site sign in with the legacy proof (`auth/LegacyLogins`), and once it has seen that the site only uses SCRAM it remembers that for 30 days (like HSTS). A man in the middle that strips the SCRAM fields gets nothing computed from the password.

### Users can't be enumerated

- **Unknown users get answers of the same shape as real ones** (salt, SCRAM parameters, password policy), keyed with a persisted secret so they can't be computed, and stable across restarts.
- **With several authorizers**, an unknown user is made to look like a user of one of them. The authorizer is chosen from a keyed hash of the user name: the last 3 bytes of an HMAC, modulo the number of authorizers. Its salt format, SCRAM parameters and password policy are all used, so `GetUserSalt` and `GetPasswordPolicy` don't tell which names exist.
- **The fake answers are normalized like the real lookups** (trimmed, lower cased), so "Bob", "bob" and " bob" can't be compared to tell a real user from an unknown one.
- **A signed in caller** gets the same fake answer, shaped like its own authorizer, so it can't list the users of its own authorizer either.
- **Passkeys:** the passkey challenge of a user without passkeys is refused for seven in eight user names and answered with a made up credential for the others (fixed per name).
- **Forgotten password:** every case gets the same answer and timing (the work runs in the background).
- **Sign up:** an address (or phone number) that already has an account gets the same answer as a new one. The session gets a code as usual (one that was never sent, so the code step answers as for a wrong code), and the address gets an "You already have an account" notice with a link to reset the password instead of a code.
- **User images:** a visitor that isn't signed in gets the same image for every `auth/UserImages/<guid>` (no initials, no photos, nothing tells which guids exist; `PublicUserImages` turns this off for sites with public author pages). For a signed in user an unknown guid gets a generated image with made up initials (keyed, stable), so it looks like an account without an image.
- **Token only authorizers** (ex: the MCP service) never shape the fake answers: every real user has SCRAM parameters, so every unknown one does too.

### Personal data is unreadable in a leaked database

- **User names, nick names, e-mail addresses and phone numbers** are stored as an indexable keyed lookup hash (for fast look ups) plus an AES-256-GCM encrypted value with a fresh random value per row.
- **Link data** (invitations, password resets, e-mail / phone changes) is encrypted the same way, and bound to its row.
- **The secret lives outside the database** (a random secret per application, or a named random secret shared by the applications of a computer, `AppInfoParams.DataProtectionSecret`), stored sealed to the machine, so a database dump alone reveals nothing, and neither does a copy of the key value store.
- **Secrets are never chosen by people:** the configuration only names where the secret is, the secret itself is always random (32 bytes).
- **Safe by construction:** a database protected with another secret is refused (nothing is read or written), so a misconfiguration can't corrupt data.

### Secrets are bound to the machine

- **One machine key, sealed by the TPM** (`PlatformTools.Encrypt` / `Decrypt`, `SealedValue`): a random 256 bit key per computer encrypts with AES-256-GCM; the key file holds the key sealed by the TPM (Windows: a non exportable Platform Crypto Provider key that only SYSTEM and Administrators can use; Linux: a TPM 2.0 sealed object). Without a TPM: on Windows DPAPI (local machine) with part of its entropy from a random file that only SYSTEM and Administrators can read, on Linux a key derived from the machine id. The key file (and the entropy file) can only be read and replaced by SYSTEM and Administrators (root on Linux).
- **Data protection secrets are stored sealed in administrator only stores** (`[data root]/SecureStore/[application]` and `[data root]/SecureStore/Shared`): only SYSTEM and Administrators (root) can read, replace or delete them, other local users can't even list them. The folders are owned by Administrators (root) and secured again if someone else created them first; they are directly in the data root, where other users can't rename or delete what isn't theirs. A secret that isn't sealed is sealed when it's read, a secret found in an all users store is moved to the administrator only store. Only elevated processes (administrator, SYSTEM, root) can use the secrets.
- **Key files can be sealed in place** (`SwSeal`, or the `seal` verb of any service): API keys, `user:password` files and SimpleAuthorizer user lists. Only the secret part is replaced (`!SwSealed1!` + Base64), comments and user names stay readable, and every reader unseals transparently (`ApiKeyParams`, `CredentialParams`, the simple authorizer, certificate passwords, bearer tokens, database passwords). Password verifiers (`$s1$`) aren't secrets and are never sealed; legacy password hashes are reported and left alone.
- **Key uploads land sealed:** the server manager seals an uploaded key file in memory before writing it (`UnsafeKeyUploads` is off by default); a file in an unknown format, or with values sealed on another machine, is refused.
- **Backups of every secret of the computer** (`SwBackupSecrets`, or the `backup_tpm` / `restore_tpm` verbs): the machine key and the data protection secrets of all applications go into one AES-256 zip whose password is stretched with PBKDF2-SHA256 (1 000 000 iterations, at least 12 characters with upper and lower case letters and a number), padded to about 15 MB with random text so that info stealers that skip large files don't take it. A backup is verified before it's written and never overwrites a file.
- **A restore shows exactly what changes first** (added, re-sealed, conflicting secrets, a replaced machine key, the sealed files that would become unreadable), then needs a typed random code; a different secret is only replaced after a separate confirmation, and the secrets sealed with a replaced machine key are re-sealed with the new one.
- **The sensitive commands can't be scripted easily:** unseal, backup and restore run elevated (a UAC prompt or sudo), refuse redirected input and output, CI environments and parents that are script hosts or shells running a script (`cmd /c`, `powershell -File`, `bash -c`, python, cron ...), and need a random code typed at the keyboard. `SwBackupSecrets` asks for the password at the keyboard (never on the command line).

### Links, codes and sessions can't be lifted or guessed

- **Action tokens** (invite, reset, undo links) have 192 random bits and are stored only as keyed hashes, so a database copy contains no working links.
- **Single use:** a token is consumed inside the transaction of its action, so of two concurrent uses only one wins. Its type and expiry are checked at use, and the user always comes from the encrypted token data, never from the request.
- **Withdrawn invitations stop working** at once.
- **Short codes** (6 digits) are bound to the session and get 10 tries per code. Codes that belong to an account also have per account limits (3 per 5 minutes, 50 per day), and codes without an account (sign up, invitation) the same limits per e-mail address or phone number, so a new sign up of the same address gives no new tries. Sign up messages are limited per address too (3 per hour, 10 per day; above that the answer is the same and nothing is sent).
- **The undo link of an e-mail change** (sent to the old address) works for 3 days (`UndoEmailHours`). The owner can end it at once ("Keep email change") after signing in with a passkey that existed before the change: whoever changed the address knows the password, so a password proves nothing here.
- **Session ids** are 144 bit random values. An unknown session cookie is never adopted (no session fixation), and the session token is rotated on every sign in.
- **Session cookies** are `HttpOnly`, `SameSite=Lax` and `Secure` on https, also behind a trusted proxy that ends the TLS (it says so with `X-Forwarded-Proto`, SysWeaver proxies add it). `SecureCookies` makes them always `Secure`.
- **A password change or reset signs out the other sessions** of the account (this one stays), so a session opened with the old password (maybe an attacker's) ends; an administrator's forced reset signs out every session. `MaxSignInHours` limits how long one sign in lasts, also for a session in constant use (off by default).
- **Powerful roles only after a passkey sign in** (`PassKeyRoles`, opt in): a password, link, code or one time token sign in gets the other roles of the user, the listed ones (ex: admin, debug, ops, usermanagement) are held back until the user signs in with a passkey. A stolen or phished password then never reaches the administration. The profile page says which roles were held back and how to get them.
- **Security headers** on every response: `X-Content-Type-Options: nosniff` (no content type guessing: an upload can't run as a script), `Referrer-Policy: strict-origin-when-cross-origin` (other sites never see paths or tokens of links), `Cross-Origin-Opener-Policy: same-origin-allow-popups` (other sites get no handle to the window), HSTS on https to domain names (180 days: after one visit the browser never uses plain http for the host), optionally `Permissions-Policy`.
- **Users see and end their own sessions** on the profile page (auth/Profile.html): every browser signed in to the account, "Sign out" per session and "Sign out other sessions", and the recent devices they signed in from ("Forget" also signs the device out). A session is named by a keyed id that can't be guessed, never by its token; another user's session can't be ended. Remembered devices are stored as keyed hashes (of the device cookie and of the user), at most 12 per user. All of it is audited.
- **Session tokens never leave the session map.** Debug views, audits, logs, error reports and background jobs use a derived session id (a hash) instead, so sessions can still be traced safely, and an operator can look up a session from its id.

### Protected end points stay protected

- **One gate for every handler:** the required tokens of an end point (API, static file, template, proxy, optional end point) are checked against the session before the handler runs, and before any cached response or "not modified" answer is sent. Cached responses are never served across sessions that may not see them.
- **Internal reads are checked too:** when a service reads an url for a user (store a file or link, export a chart, load an image), the handler only runs if the user's session may use it. A user can't make the server run an administrator API on their behalf.
- **Fail closed:** proxied end points are never served without a session that has the required tokens, and an internal read of a protected handler without a session returns nothing.
- **Open redirects are blocked:** `auth/redirect` only redirects to relative or same origin urls.
- **User storage paths are contained:** every url segment of a stored file or link must be a plain name (no `..`, separators, drive letters, alternate data streams, control characters or trailing dots), and the full path must be inside the storage folder. This holds after url decoding, for reading and deleting.
- **Shared caches re-check access:** a table parsed from the user storage is cached per url, so the caller's access is checked first on every call.
- **The user's file browser only reaches the user's own files** (`userStorage/index.html`, `Api/UserStorage/*`):
  - Every browser api compares the user segment of the url with the caller's own (`OwnFile`), with no administrator bypass; another user's file gives the same 403 whether it exists or not (no existence test), and a bulk delete reports it as invalid.
  - Urls go through the same plain segment and containment checks as the storage itself. The rules are checked against the links on disc, not a cache: a file in a link can't be deleted or moved to another scope, files the site maintains can't be deleted, moved or edited, deleting a link keeps the user's own files.
  - A link may only be opened by people who may read all its files (a public link only public files); making a file protected or public needs the uploads of that scope and their roles and extension rules.
  - The changing apis are audited and rate limited per session (`SaveStoredTextFile` without the text in the audit); `GetLinkFiles` (anyone who may open the link) is rate limited per address and checks the link and each file like opening them. All are `Api/` calls, so the cross site request protection covers them.
  - **Zip downloads:** a one time url (144 random bits, single use, 2 minutes, the same session and user), every file passes the single download check, at most 500 files and 256 MB counted uncompressed while streaming (a compressed stored file can't bomb it), streamed (never built in memory or on disc), plain unique names without folders (no zip slip), a sanitized `Content-Disposition`, not cached.
- **Stored active content can't use the site's origin:** html, xhtml, svg and xml files from the user storage are served with `Content-Security-Policy: sandbox` (without `allow-same-origin`), so a public html upload can't run script with a visitor's session. The file browser shows names and text with `textContent`, images in `<img>` (an svg there runs no script), and viewers in frames (markdown sanitized, html sandboxed).
- **No cross site requests** (`CsrfProtection`, on by default): an API call or a `logout` of a signed in browser session is refused (403) when the browser says it comes from another site, unless it has the `X-Sw-Api` header.
  - "From another site" means `Sec-Fetch-Site` is `cross-site` or `same-site`, or, for a browser that doesn't send it, the `Origin` (else `Referer`) host isn't this site.
  - `Sw.Net` adds the header to every same origin request. Another site can't send it: a cross origin request with a custom header needs a CORS preflight, which the server never allows.
  - The site's own images, links and beacons to API urls are `same-origin` and still work. API keys, header sign ins and clients that send no browser headers are not affected.
  - `auth/logout_user` (the front channel logout of an external authorizer) and `auth/redirect` (the sign in redirect back from one) come from another site by design, so they aren't checked.

### Service access is narrow and controllable

- **Header auth (Basic / Bearer / API key headers) is for API keys only** by default. Normal users always use the sign in page, and the browser never silently falls back to sending a plain password.
- **API keys are stored encrypted** and can be restricted to client addresses or networks, which is enforced on every request. They only reach end points that require one of their tokens, never the end points open to any logged in user.
- **Per key tokens:** every key has its own tokens, "service" and / or scoped "service_<scope>" tokens. Each is a token of its own: a scoped token only reaches its own scope, not "service" end points. "debug" and "dev" users reach every service end point. So a key can be limited to the services that use it.
- **Checking a key costs no PBKDF2**, so header auth stays fast.
- **No keys in urls:** API keys are never accepted as one time tokens in a url (`?t=`). Those come from external authorizers and are validated server to server.
- **Run time users** of the simple authorizer (the "Built-in users" page, or an invitation link) are stored encrypted like the API keys and managed by "admin" or "debug" users. Creating, removing and changing API keys and users is audited.
- **No role escalation:** a caller may only give roles (tokens) it has itself, and may only change, remove, disable, enable, unlock or force a password reset on an account whose roles it all has. That holds for stored users, invitations and the user manager's administration of accounts. So an "admin" without "UserManagement" can't give it, and a "UserManagement" user can't touch an "Admin" account. A "debug" user has every role.

### The server can't be made to fetch internal addresses

- **Urls from users and AI models are fetched only from public internet addresses** (`WebTools.PublicHttpClient`): never the server itself, the LAN, or a cloud metadata service (169.254.169.254). The address is checked when the connection is made, so a redirect or a DNS name that changes its address can't get around it; at most 5 redirects, size and time limits. Used by the AI image tools (an LLM tool call can give any url), the thumbnails (`thumbnail/[name].png?[url]`, anyone may ask; `AllowPrivateUrls` for a LAN site): the whole build runs in a `WebTools.UntrustedUrls()` scope, where the shared clients (`WebTools.HttpClient`, `GetHttpClient`) are the public one, so the file hash and image downloads are covered too and the CORS proxy of the web thumbnails.
- **Internal reads stay internal:** an url that a user or a tool gives to a service that reads it for them (store a file or link, export a chart) is read from this server only, through the auth gate, never from another host.

### Injected script doesn't run, AI tools stay within the user's rights

- **Script policy** (Content-Security-Policy `script-src 'self'`, `object-src 'none'`, `base-uri 'self'`): only the site's own script files run, no inline script, no `eval`, no script urls, so a script injected into a page (cross site scripting) does nothing. The pages have no inline script (their entry point is `<body data-sw-main="pageMain()">`, started by sw/core.js). Report only by default: the browsers report what it would block to `csp-report`, the server logs each kind once (a page's `onload` entry point is recognized and not logged); `ScriptPolicyEnforced` enforces it, `ScriptSources` adds script hosts (ex: a maps api) or `'unsafe-eval'`.
- **AI tools** run with the rights of the user they act for, checked on every call, by MCP clients too. A model can't call an audited api (sign in, account changes, administration) through the REST tool, so text it reads (a web page, a file, another user's message) can't make it change an account (prompt injection). A temporary MCP server (a key for the selected tools of a signed in user) checks on every call that the user still has the tool's own roles. The MCP call log never holds passwords, tokens or keys (redacted).

### The audit log is tamper evident

- **Keyed hash chain** (the file audit storage, `SimpleAuditService`): every written record carries its place, the hash of the record before it and its own HMAC (the key is kept outside the audit files). `VerifyAuditChain` (the audit browser's "Verify integrity") finds a changed, removed, added or reordered record, and records cut off at the end (the last place is kept outside the files, and logged every hour). Pruned records are known and not reported.
- **No usable secrets in the audit:** audited apis that take a secret have an input filter (`[WebApiAuditFilterParams]`): one time and action tokens keep only their last characters (password reset, invitation, e-mail change and undo, delete, admin row actions), password hashes and proofs are stored as "***". Session tokens are replaced by a derived id.

### Abuse is slowed down, reported and trapped

- **Rate limits on sign in:** password sign in, `GetUserSalt`, `GetPasswordPolicy`, the token sign in (`TokenAuth`, `auth/redirect`), passkey sign in, forgotten password, reset codes (`ValidateResetCode`, 20 per minute per address) and sign up. Each has a permissive process wide limit (many users, many sites) combined with a conservative per address limit (IPv6 grouped by /64, forwarded addresses only trusted from known proxies).
  - Built-in end points declare their limits with the end point. `auth/redirect` allows 300 requests per minute for the whole server and 20 per minute per address.
- **Intrusion detection:** error responses (scanning for API's and files) and calls to key API's (sign in attempts, audited operations) are tracked per address. Above a threshold the attempt is audited, listed as a problem and logged, and the address is slowed down with random delays.
- **Intruder alerts (server manager):** with an ip location service, an Internet address with an established connection older than 30 s on a port that isn't allowed (80 and 443 by default) and whose address and country aren't allowed is listed as a problem, logged and audited. Administrators allow the address, the port or the country from the problem (audited); the allow lists are shown to Admin and Ops. See [SysWeaver.MicroService.ServerManager](../SysWeaver.MicroService.ServerManager/README.md).
- **Decoy secrets:** a probe for a known secret file (`.env`, `.aws/credentials`, `.git/*`, terraform state, kube / docker configs, backups of web app configs, SQL dumps, cloud service accounts, ssh keys, shell histories and more) gets a believable, normal looking file with credentials that belong to nothing.
  - The values are derived from a secret of the installation, so nobody can tell them from real ones by computing them.
  - One client address always gets the same identity, so all its files agree.
  - Every served decoy is logged with the client address.
  - With real AWS canary keys (IAM users without permissions, `CanaryAwsKeys`), a thief that tries a key shows up in CloudTrail, and the log tells when and to whom it was given.
  - A strange answer would only tell the probe that it found a honeypot; a decoy makes it spend its time on dead credentials.
- **Probe trap:** any other request that hits no end point, for an url that only probes ask for (about 100 urls: `.DS_Store`, `wp-config.php`, `phpinfo.php` and the like, and the same below any folder), gets a hostile answer:
  - A delay of 3 to 9 seconds.
  - Status 200, so the probe reports a find and its results fill up with garbage.
  - A fake, old server stack (Apache 2.2 / PHP 5.3), which sends the attacker after exploits that don't apply.
  - Links and a refresh that lead crawlers to more trap urls.
  - About 60 KB of junk headers and 20 large cookies that expire with the ban.
  - A decompression bomb in the best compression the client accepts: brotli 10 GB from 17 KB, zstd 1 GB from 90 KB, gzip / deflate 50 MB from 127 KB. A client that accepts no compression gets 1 MB of plain text.

  The address is then banned for an hour (loopback never is), and the session that probed is banned too. A banned address gets no new session, and every request it makes gets the trap answer. At most 1000 trap answers are delayed at once; above that, answers are sent at once and empty, so a flood can't tie up the server or its bandwidth. Probe hits, banned requests, banned addresses and 404's are counted in the server statistics.

### Passkeys are a shared capability

- Passkey storage is part of the authorizer contract, so any authorizer can offer passkeys: the user manager (database) and the simple authorizer (key value store) both do.
- Passkey ceremonies are random, bound to the session, single use and short lived.
- Origin and relying party id are verified, user verification is required by default, and sign counters and user handles are checked.
- Adding a passkey needs a strong (non API key) sign in.

## Attack resistance

How well the system resists each kind of attack, with the default configuration, as a strength from 0 % (no protection) to 100 % (not possible with the current design). The figures are an assessment, not a measurement.

### Resistant

| Attack | Strength | Why |
|---|---|---|
| Sign in with a stolen users file or database (pass the hash) | 100 % | Only SCRAM verifiers are stored, no password equivalents are accepted |
| Offline password cracking of a stolen database | 90 % | PBKDF2-SHA256 with 200 000 iterations per guess and per user, per user salts; weak passwords still fall eventually |
| Replay of a captured sign in request | 100 % | Single use, 10 s one time pad plus client nonce; the user comes from the server side pad |
| Reading personal data from a database dump | 95 % | AES-256-GCM with a secret outside the database; only an attacker that also has the secret (the computer) can read it |
| Using a copied key folder, key value store or secret on another computer | 95 % (TPM), 90 % (Windows without TPM), 40 % (Linux without TPM) | The secrets are sealed with a machine key that never leaves the TPM; without a TPM, DPAPI needs the machine's LSA secrets (and the entropy file), the Linux fallback only needs the machine id and the root only key file |
| Reading secrets from an offline copy of the disc (backup image, stolen disc or VM snapshot) | 95 % (TPM), 30 % (Windows without TPM), 5 % (Linux without TPM) | With a TPM the machine key is in the chip; DPAPI can be decrypted offline with the system registry hives and the entropy file of the image, the Linux fallback with the machine id in the image |
| Reading sealed secrets as a local user without administrator rights | 90 % (TPM), 85 % (Windows without TPM), 85 % (Linux without TPM) | The TPM key can only be used by SYSTEM and Administrators (root on Linux); without a TPM the DPAPI entropy file (Windows) and the key file (Linux) can only be read by administrators (root). Plain key files are only as safe as the key folder's permissions |
| Cracking a stolen secrets backup | 90 % | PBKDF2-SHA256 with 1 000 000 iterations before the zip's own key derivation, at least 12 characters with mixed case and a number; a weak but allowed password still falls to a large effort |
| Restoring a backup that silently replaces or loses secrets | 95 % | Preview of every change, typed code, a different secret or machine key is only replaced after a separate confirmation, sealed secrets are re-sealed with a new machine key, the old key file is kept; sealed files outside the stores are listed but not re-sealed |
| Reading, replacing or deleting a stored data protection secret as a local user | 90 % | The secrets are in administrator only folders (owned by Administrators / root, nothing inherited, secured again when found open); a secret in an all users store is only used when the administrator only store has none (it's then moved); a data root that gives other users "delete subfolders and files" would let them rename the folder (a denial of service, not a read) |
| Planting a plain text key file through the server manager | 95 % | Uploads are sealed in memory, unknown formats and values sealed on another machine are refused (unless `UnsafeKeyUploads`) |
| Using links (reset, invite, undo) from a database copy | 100 % | Only keyed hashes of action tokens are stored |
| Guessing action tokens (links) | 100 % | 192 random bits |
| Session hijack by guessing or fixing a session id | 100 % | 144 bit random ids, unknown cookies never adopted, rotation on sign in |
| Session theft by script (XSS cookie read) or over plain http | 90 % | `HttpOnly`, `Secure` on https (also behind a TLS ending proxy); a plain http deployment can't be protected |
| Running injected script (cross site scripting) | 85 % (enforced script policy), 50 % (report only, the default) | No inline script, no eval, only the site's script files; html encoding of values in the pages is the first line, the policy the second. The explore folder page reads its data from a json block in its script file (no inline script). Stored html, svg and xml are served in a CSP sandbox without the site's origin; the file browsers (explore, user files) write names and text with `textContent` and build links from encoded names (a file named `javascript:...` gives no script url) |
| Changing or removing audit records unnoticed | 85 % (file audit storage) | Keyed hash chain and a head kept outside the files; someone with the key and the head (the whole computer) can rewrite it, the database audit storage is not chained |
| Making an AI model act for the user (prompt injection) | 70 % | Tools only run with the user's rights, audited apis can't be called through the REST tool; a model can still use the user's other tools (store a link or a file, its memory) |
| Reaching a protected end point without the required tokens | 95 % | One gate in the pipeline for every handler type, before caches; internal reads checked; misconfigured (missing) auth attributes are the residual risk |
| Making the server run a protected API through an url parameter (confused deputy) | 95 % | Internal reads check the handler's tokens against the user's session before running it |
| Cached response served to another user | 95 % | Auth is checked before the cache; per session caches for session dependent API's |
| Path traversal to read or delete files (user storage, file folders) | 95 % | Plain segment checks plus containment in the storage folder after decoding; the file browser apis use the same checks, and zip entries are plain names without folders; file folders combine safely per folder, and a file is governed by the deepest disc folder that holds it (a protected folder inside a public one's disc path stays protected, in any letter case on Windows) |
| Reading or changing another user's stored files through the file browser apis | 95 % | The user segment of every url is compared with the caller's own, with no administrator bypass; the same 403 whether the file exists or not. Residual: `DeleteStoredFile` / `DeleteStoredUrl` and the file read check let Admin and Debug act on any user's files (by design) |
| Guessing or reusing a zip download url | 100 % | 144 random bits, single use, 2 minutes, only for the same session and user |
| Path traversal by a sync peer or server (FolderSync push and pull) | 95 % | Every file name from the other side goes through `PathExt.TryCombineRelative` (no rooted names, ".." segments, NUL, or ':' on Windows; inside the folder with a trailing separator, so a sibling folder with the same prefix is outside) |
| Getting past a proxy or firewall with double encoded urls | 95 % | Every server decodes the url exactly once (Kestrel's raw request target, dot segments removed, is used, not its decoded path) |
| Making the server fetch an internal address (SSRF: the server, the LAN, cloud metadata) | 90 % | Untrusted urls go through the public only client (checked at connect, also after redirects and DNS changes) or a public address check; residuals: ffmpeg reads video urls itself (DNS rebinding between the check and the read), the web screenshot apis (Service role) navigate a browser to the url they are given; ImageMagick runs with a policy that denies the url, http(s), ftp, mvg, msl, text, label and Ghostscript coders and indirect (`@file`) reads, and ffmpeg opens a local file only with the file protocol and the common video and audio containers (no playlists: hls, dash, concat); an svg is still rendered by an external `inkscape` when one is installed |
| Open redirect to a phishing site | 100 % | Only relative and same origin redirects |
| Online password guessing from one address | 90 % | 20 sign ins per minute per address, intrusion detection with delays, random delays per attempt |
| User enumeration through the sign in API's | 85 % | Same shaped, keyed, normalized fake answers, also for signed in callers, never shaped like a token only authorizer; small timing differences and a few side channels remain (see weaknesses) |
| Brute forcing a password reset code of one account | 95 % | 6 digits, session bound, 10 tries per code, 3 per 5 minutes and 50 per day per account |
| Password reset code guessing across many accounts | 90 % | Per account limits plus 20 `ValidateResetCode` calls per minute per address; only a large bot net gets a noticeable number of tries |
| Registering someone else's e-mail or phone (sign up code guessing) | 95 % | The wrong tries count per address (3 per 5 minutes, 50 per day) whatever session they come from, and an address gets at most 3 sign up messages per hour |
| Account enumeration through sign up | 95 % | The same answer for an existing account (a notice goes to the owner instead of a code), the per address limit answers the same too |
| Account enumeration through user images | 85 % | Visitors that aren't signed in get one image for every guid; signed in users get made up initials for unknown guids. A signed in user can still test a guessed name of the simple authorizer (its guids are a hash of the name) |
| Using an API key outside its scope or from another network | 95 % | Per key tokens, scoped service tokens, address restrictions checked on every request |
| Escalating to a role you don't have ("debug", "admin", "UserManagement", "ops" ...) | 95 % | Only a caller that has a role can give it or act on an account that has it ("debug" has every role); the residual risk is a role that is itself too broad |
| Passkey assertion for another user or origin | 95 % | Origin / relying party checks, user handle and credential owner checks, single use ceremonies |
| Scanning for leaked secret files (.env, .git, cloud credentials) | 95 % | Nothing is there to find: known secret files get consistent decoys with values that can't be computed (optionally real AWS canary keys that alert on use), other probes are slowed, bombed and banned |
| Exhausting memory with small inputs (compression and image bombs) | 85 % | Api bodies: the compressed and the decompressed size are capped (64 MB each by default, `ApiIoParams`); user storage: a pre-compressed upload must not expand beyond its announced size (checked at upload); custom user images: more than 100 megapixels is refused from the header, before decoding. Tunable: the 64 MB decompressed cap per request and the 100 000 rows of a table request; zip downloads: streamed, 500 files and 256 MB counted uncompressed, at most 4 at once. Thumbnails and every other ImageMagick read (`SysWeaver.Media`): the header is read first and more than 100 megapixels is refused before decoding, global limits (32 768 px per side, 1 GB memory, 2 GB disc, 1 000 frames), a web image is buffered (at most 128 MB) and checked the same way, and at most one build per processor runs at once |
| Spoofing the client address (to get past per address limits, bans, API key address restrictions, audits) | 90 % | Only `X-Forwarded-For` / `X-Forwarded-Proto` are read, and only from trusted proxies (default loopback, others must be listed); the address is the rightmost one that isn't a trusted proxy; `Forwarded` is never read; SysWeaver proxies replace a client's forwarding headers. A trusted network with machines that aren't proxies is the residual risk |
| Cross site request forgery (CSRF) against a signed in user | 90 % | Fetch metadata (`Sec-Fetch-Site`) plus the `X-Sw-Api` header; browsers without fetch metadata are checked by `Origin` / `Referer`, which a page can suppress (`no-referrer`); sign in CSRF through `auth/redirect` remains |
| Clickjacking | 90 % | `frame-ancestors` / `X-Frame-Options` (configurable for sites that are shown in frames) |
| Stripping https on a later visit (an attacker on the network sends the user to plain http) | 85 % | HSTS after the first https visit to a domain name; the first visit, LAN names and ip addresses are not covered |
| A stolen or forgotten session used for a long time | 80 % | Idle sessions expire (`SessionExtendLifetime`), the user sees and ends sessions on the profile page, a password change ends the others; `MaxSignInHours` caps an active one (off by default) |

### Weaker

| Attack | Strength | Why |
|---|---|---|
| Distributed password guessing (many addresses) | 60 % | Per address limits and detection don't catch a bot net; the process wide limits only slow it down |
| Account takeover through a recycled old mailbox | 85 % | The undo link of an e-mail change goes to the old address and works for 3 days; the owner ends it at once from a device that signed in to the account at least 14 days before the change (`KeepEmailDeviceDays`, no passkey needed) or with a passkey from before the change; only an owner on a new device without such a passkey must wait it out |
| User enumeration by timing or SCRAM parameters | 70 % | A config user answers before a database lookup; API keys report 4096 iterations, other users the default; clear text simple users get a new SCRAM salt per process |
| Active man in the middle on plain http | 50 % | Only https protects against it. The page refuses an answer without SCRAM (unless the site has legacy users) and remembers a SCRAM only site for 30 days, but on plain http the attacker can also replace the page scripts that aren't cached. Plain http should only be used on a trusted LAN |
| Basic auth password guessing (only if `AllowBasicAuth` is set for users) | 50 % | One SHA256 per guess, no per address limit; header guesses at one url don't reach the intrusion threshold (it counts distinct urls) |
| Same origin content from proxied services | 60 % | Reverse proxy tunnel clients and proxied end points serve content under the main origin, so a compromised upstream can run script with every visitor's session |
| Phishing with a live proxy on a look-alike domain | 20 % | No password protocol can stop it; only passkeys (origin bound) do |
| Phishing a password of an administrator | 85 % (with `PassKeyRoles`, 20 % without) | The held back roles need a passkey sign in, which is bound to the real site; without the option an administrator password is as strong as any password |
| Running unseal, backup or restore from a script or malware | 60 % | Elevation, an interactive console, parent process checks and a typed code stop scripts and casual automation; code that already runs as administrator can use the machine key directly, so this is not a security boundary |
| Compromise of the server computer | 15 % | An administrator (or code running as one) can use the machine key and unseal every secret: sealing protects copies of the data and the key folder, not a compromised machine |

## Known weaknesses

The ones that matter most, with the suggested direction:

- **Image decoding in thumbnails** (low): an svg is rendered by an external `inkscape` if one is installed on the server (don't install it there), and the ffmpeg white lists (local files only with the file protocol and common containers, no hls / dash / concat playlists) have no test of their own (a playlist renamed to .mp4 was not tried).
- **Type lookups** (low): the static request cache of the anonymous `GetTypeInfo` / `GetDefaultInstance` apis keeps an answer per name asked for and is never pruned, so a client cycling names grows the memory slowly (bounded by the per address limit of 40 uncached names per 10 s and the server wide 200 per 10 s). Fix: a bounded request cache, or a 404 for unknown names.
- **Undo e-mail link** (low): the owner ends the undo link at once from a device that signed in to the account at least `KeepEmailDeviceDays` (14) days before the change (whoever changed the address with a stolen password signs in from a new device; passkeys are optional), or with a passkey from before the change. Left: an owner on a new device without such a passkey waits for `UndoEmailHours` (3 days), and a thief patient enough to use the account from one device for 14 days before changing the address could end it too. Shorten `UndoEmailHours` where old mailboxes are often recycled.
- **User images for signed in users** (low): simple authorizer guids are a hash of the name and user manager guids are sequential, so a signed in user can list the initials of the accounts, and test a guessed simple authorizer name. Keyed guids would fix it, but every stored guid would change.
- **No global limit on wrong sign up codes** (info, by choice): the limits are per address and per client address. A global limit would also lock out every real sign up during an attack (a right code above the limit isn't checked).
- **Timing and SCRAM parameters** (low): pad the user lookups to a fixed time; give API keys the default iteration count in answers. Sign up sends a different message for an existing account, so its timing can differ a little.
- **Script policy only reported by default** (medium until enforced): set `ScriptPolicyEnforced` once the log shows no "script policy would block" warnings for the site's pages (a page with `onload="..."` works, the browser logs an error for the attribute; `data-sw-main` has none). Free `EditHideIfAttribute(expression)` hide rules need `'unsafe-eval'` in `ScriptSources` (the structured forms don't).
- **AI and MCP** (low / medium): a model in a chat can use every tool of the user except audited apis (ex: store a file or a link, write its memory), so a chat that reads untrusted content can still be steered into those. The OpenAI / Google compatible proxy (`SysWeaver.AI.HostService`) has no rate or cost limit (give its `Auth` a role, not every signed in user). MCP accepts any `Origin` by default (`McpParams.AllowedOrigins`), and stored MCP files have no size cap; `tools/call` has no per key rate limit (a JSON-RPC batch is capped at 32 messages).
- **Chat** (medium): AI chat messages have no post permission, rate limit or length limit (each one is a model call; anonymous when the session's `JoinAuth` is null); unknown and unauthorized room names give different errors; a null `ClearAuth` lets anyone clear. Translations of messages to other users (and across chats) and the debug data of other users' messages are not exposed, and removing a message needs the user's own message (`RemoveOwn`, the author from the server set sender), a message only for the user, `RemoveAnyAuth` or the clear right, in the simple and the AI chat.
- **Database audit storage** (info): `MySqlApiAuditService` rows are not hash chained (the database's own access control protects them).
- **Web screenshots** (low, Service role): `ThumbnailWebService` navigates a browser to the url it is given, also an internal one (it is used for screenshots of the site's own pages). Give its role only to trusted services.
- **Proxy headers** (low): `x-api-key` / `x-goog-api-key` are forwarded to proxied services and are not part of the proxy cache key.
- **Sign in CSRF** (low): `auth/redirect?t=` signs a browser in with a token from an external authorizer, so another site can sign a victim into the attacker's account (only with an authorizer that issues one time tokens).
- **Old browsers** (low): a browser without fetch metadata (before 2023) is only checked by `Origin` / `Referer`, and a page can send neither on a GET navigation.
- **Machines without a TPM** (low on Windows, medium on Linux): the Windows fallback (DPAPI with an administrator only entropy file) can be unsealed offline from a disc image (registry hives plus the entropy file); the Linux fallback (machine id) protects only through the root only key file, also offline. Use computers with a TPM 2.0 (most servers and VMs offer a virtual TPM); on Linux the service must be able to open `/dev/tpmrm0` (root, or the `tss` group). `SwSeal -Info` / `SwBackupSecrets -Info` show the TPM (version, manufacturer, firmware, whether it can be used), the fallback and how the machine key is sealed; every run of the tools and the backup verbs starts with a one line TPM summary.
- **The secrets backup is the master key** (by design): the machine key and every data protection secret are in it, protected only by its password. The `backup_tpm` / `restore_tpm` verbs take the password on the command line (shell history, process list); `SwBackupSecrets` asks for it at the keyboard and is the better choice.
- **Sealed key files only work on the machine that sealed them** (by design): seal key files on the target machine; a restore that replaces the machine key re-seals the key value store secrets, but not sealed key files (they are listed in the preview: unseal them first, or seal them again from the plain files).
- **Plain key files** (info): a key file that isn't sealed is protected only by the permissions of the key folder (`C:\Keys` / `/etc/keys`), which SysWeaver doesn't set. Seal the key files and give the folder an ACL for Administrators / SYSTEM and the service accounts only.
- **The interactive guard is a speed bump** (info, by design): it makes scripted and repeated use of unseal / backup / restore hard, not impossible for code that already runs as administrator.

## Verification

- Unit tests cover:
  - The sign in protocol, including the published RFC 7677 test vector, computed by both the C# server and the JavaScript client.
  - The fake answers for unknown users: the same authorizer for salt, SCRAM and policy, stable, case and white space insensitive, also for signed in callers.
  - The protection of personal data, the address restrictions, the rate limiter keys, the intrusion detection and the end point rate limits (`auth/redirect`).
  - Internal reads of protected handlers.
  - The role escalation rule: only held tokens can be given, accounts with tokens the caller lacks can't be changed or removed, "debug" has every token, no caller gives nothing.
  - The forwarding headers: client address and https only from trusted proxies (default loopback), the rightmost untrusted address, `Forwarded` ignored, what the proxy passes on.
  - The CSRF protection: refused cross site calls (fetch metadata, origin, referer, logout), allowed own and marked calls, header auth, anonymous sessions.
  - The user storage path checks.
  - The user's file browser (`UserStorageBrowserTests`): the stats and the listing, a file in a link can't be deleted or moved, the scopes follow the upload settings, zip downloads of own files only with a one time ticket and the caps, saving text files only to the user's own files; the per user and service wide zip limits, a stalled or gone reader ends the zip and frees its slot, the link cap per user, the rate limits of the housekeeping apis; the message owner checks of the chats (`ChatMessageOwnerTests`: `IsPrivateTo`, `IsAuthor`).
  - The image limits (`ImageSecurityTests`): images that claim 11 000 to 60 000 pixels per side are refused from the header in milliseconds (also through `MediaInfo`), normal and 50 megapixel images still load, the policy refuses `label:`, `text:`, `caption:`, `http:` / `url:` reads and `@file` lists, an svg still loads.
  - The type lookup limits (`TypeServiceMissLimitTests`): one address is limited while another is served, cached answers don't count, a forwarded address only from a trusted proxy.
  - Keeping an e-mail change without a passkey (`ProfileApiTests.DeviceFirstSignIn_OnlyForTheUsersOwnDevice`): the first sign in of a device is only known for the user that signed in on it, and stays the first.
  - The decoys: the detection of secret file urls (and of urls that aren't), valid formats (json, xml, PEM keys, ssh public keys, git index), consistent and per installation values, real AWS canary keys, the identity look up, a normal looking answer.
  - The probe trap: the bomb in every encoding, plain and HEAD answers, address and session bans, no session for a banned address, statistics.
  - The roles held back until a passkey sign in and the server side request forgery guard (`PassKeyRolesAndSsrfTests`): held back after a password sign in, also after a refresh of the same user, all roles after a passkey sign in, off by default; public and non public addresses (IPv4, IPv6, mapped, NAT64, 6to4, metadata), refused urls, the public client refuses the server itself.
  - The security headers and the longest sign in (`SecurityHeaderTests`): the defaults on every response (also a 404), each one configurable or off, HSTS only for domain names and never on http, an old sign in signed out while a refresh of the same user keeps its time.
  - The script policy (`ScriptPolicyTests`): report only by default with the report url, enforced in one header with the frame policy, extra sources (a source that could add a directive is dropped), the report end point (both report formats, malformed and oversized reports, the page entry point not logged); the body onload takeover of sw/core.js, the editor's hide rules and the media identifier test without eval (run in Jint from the source files).
  - The audit hash chain (`AuditChainTests`): an untouched chain, a changed, removed or copied record, records cut off at the end, a restart that continues the chain.
  - MCP (`McpServiceTests`): the call log never keeps passwords, tokens or keys.
  - The profile api (`ProfileApiTests`, end to end with real session and device cookies): only signed in users, only the user's own sessions (not the current one, not another user's), sign out one or the others, nick name changes only where the authorizer allows them, devices remembered at sign in and forgotten (signed out) by keyed ids.
  - The known weakness checks (`KnownWeaknessFixTests`, `UrlDecodingTests`, `FileFolderNestingTests`): the passkey proof of a session (kept for the same user, cleared otherwise), the keep e-mail change api, the account exists notice in every channel, the made up initials of unknown user images, the per address limit of sign up codes over many sessions, the reset code limits, the fake answers without token only authorizers, `LegacyLogins`, single decoding on both servers (`NetHttpServer`, `AspHttpServer`) with raw requests, dot segment removal, and nested file folders.

- Tested manually (scratch programs, not unit tests yet), on Windows 11 with a TPM:
  - The machine key with the TPM and the DPAPI fallback (round trips, tampered data refused), and the Linux TPM sealing code through the Windows TPM service; the Linux device and the Linux fallback are not tested on Linux yet.
  - Sealing and unsealing a copy of a real key folder (91 files): byte identical after unsealing, `ApiKeyParams`, `CredentialParams` and the simple authorizer read the same values, no plain secret left except legacy hashes, unknown formats (a PEM file) left alone, sealing twice changes nothing.
  - Data protection secrets: named secrets created once by two processes at the same time, unsealed secrets sealed when read, a secret file with a name, the migration of a secret file to a named secret (the same key before and after).
  - Secrets backups: every secret of every application collected, a wrong password refused, the restore plan (unchanged, missing, conflicting, a new application) and its apply with the secrets verified after. Replacing a different machine key is not tested (it would change the secrets of the test machine).
  - Key store enumeration over two folders, the application listing and the stores of other applications.
  - The interactive guard refuses the sensitive commands from scripts (redirected input, `cmd /c`, `powershell -NonInteractive`) and allows `cmd /k` and `pwsh -NoExit`.

## Operator checklist

The deployment settings (external address, trusted proxies, the AWS queue policy, caps) are in [Deployment.md](Deployment.md).

| Action | Why |
|---|---|
| Back up the machine key and all data protection secrets with `SwBackupSecrets <zip>` after setting up a server and after adding a service; keep the file and its password apart (ex: the file in the backup system, the password in a password manager) | Without the machine key and the secrets, sealed data, user names, e-mail addresses, phone numbers and API keys can't be read |
| Run servers on computers with a TPM 2.0 (check with `SwSeal -Info`); on Linux let the services open `/dev/tpmrm0` | Without a TPM a disc image (and on Linux the root account's key file) is enough to unseal the secrets |
| Seal the key files on each server (`SwSeal <KeyFolder>\*.txt+`, `-Preview` first), and give the key folder an ACL for Administrators / SYSTEM and the service accounts only | A copied key file is then useless, and other users can't read or replace the plain ones |
| Services that share a user database: same `PasswordHashString` and same data protection secret: the same `AppInfoParams.DataProtectionSecret` name on one computer; on other computers import the secret (`auth/GetDataProtectionSecret` in a file, then `SwUpgradeSecret [file] [name]`) or restore the secrets backup | Otherwise the second service refuses to use the database (an error is logged, sign in is unavailable), and passwords don't work across services |
| Keep `UnsafeKeyUploads` off in the server manager, and upload key files in plain text over https (they are sealed on the server) | Only sealed data reaches the server's disc; a file sealed elsewhere wouldn't work there and is refused |
| Run the services that use protected data as SYSTEM / LocalSystem, an administrator account or root, and don't give other users "Delete subfolders and files" (or write to the folder on Linux without the sticky bit) on the SysWeaver data root | The data protection secrets are only readable by administrators; the administrator only folder must not be renamable by other users |
| Replace the clear text passwords of `SimpleAuthorizer` user files with `$s1$` verifiers (the *Generate password hash* page or the `hash` verb of the service host); 44 char password hashes are refused | A users file with verifiers can't be used to sign in |
| Give each API key the narrowest tokens (`service_<scope>`) | A narrow key only reaches its own services |
| Behind a proxy that ends the TLS and doesn't send `X-Forwarded-Proto`: set `SecureCookies` | Else the session cookie isn't marked `Secure` |
| A proxy on another machine (ex: a SysWeaver reverse proxy): add its address to `TrustedProxies` (only loopback is trusted by default; avoid "private") | Else every client seems to come from the proxy: they share the per address limits, and the probe trap can ban the proxy. A missing proxy is logged once as a warning |
| Restrict API keys to the addresses of the services that use them (API key management page) | A leaked key then only works from those addresses |
| Behind a local reverse proxy that doesn't tell the client address: keep "loopback" in `ProbeTrap.NeverBan` | Else the probe trap would ban the proxy, and with it every client |
| Behind a local reverse proxy that doesn't tell the client address: empty `ProbeTrap.NeverTrapHosts` | Every client then has a loopback address, so a client that sends `Host: localhost` or `Host: dev.sysweaver.com` would never be trapped |
| Add the probe urls seen in the "NotFound" statistics to `ProbeTrap.ExtraUrls` | The trap then answers them too |
| Server manager: register an ip location service (`IIpLocation`), list the ports the server is expected to serve to everyone (`Network.AllowedPorts`) and the networks of the administrators (`Network.AllowedIps`, rather than allowing ex: port 22 for everyone) and check the intruder alerts in Problems | Without a location service no address is checked; an unexpected long lived connection is often the first sign of a compromise |
| Optional: create AWS IAM users without permissions, list their access keys in `ProbeTrap.CanaryAwsKeys` and alert on their use in CloudTrail | A thief that tries a decoy key is reported (address, user agent), and the "Probe decoy" log line tells what probe got it |
| Back up the decoy secret (`HttpServer.ProbeDecoySecret` in the application key value store) if you trace decoy values | The values (and `ProbeDecoy.FindIdentity`) depend on it |
| Serve over https (plain http only on a trusted LAN) | Plain http can't protect sessions or the sign in from an active attacker |
| Servers that make thumbnails of user files or web urls: don't install `inkscape` (ImageMagick would render svg files with it); sites with untrusted uploaders: keep the user storage `ZipMaxMb` / `ZipMaxFiles` modest | An external renderer is outside the image limits and the coder policy; many large zips cost the server disc reads and time |
| Watch the log for "script policy would block" warnings, then set `ScriptPolicyEnforced` (add the script hosts the site loads from to `ScriptSources`) | Injected script then doesn't run |
| Use the file audit storage, or keep the database audit storage away from the people it audits; run "Verify integrity" in the audit browser now and then (and keep the hourly "Audit chain head" log lines, ex: in a shipped log) | Changed or removed audit records are found |
| AI: give the AI host proxy (`SysWeaver.AI.HostService`) and the MCP service (`McpParams.Auth`) a role, set `McpParams.AllowedOrigins` to the clients' origins when browsers use MCP | Limits who can spend the AI budget and reach the tools |
| Give the administrators passkeys, then set `PassKeyRoles` (ex: `["admin", "debug", "ops", "usermanagement"]`) | A stolen or phished password then never reaches the administration. Set it after the administrators have passkeys, else they lose those roles until they add one (the profile page shows how) |
| Sites with sensitive data: set `MaxSignInHours` (ex: 168) and, if the site needs browser features, a `PermissionsPolicy` that turns the others off | A stolen session can't be used for long; a script injected into a page can't use the camera or the location |
| A site where some sub domains are http only, or that moves off https: lower or empty `StrictTransportSecurity` before (browsers keep HSTS for its max-age) | HSTS makes browsers refuse plain http for the host |
| Sites with public pages that show user images (ex: authors): set `PublicUserImages` on the auth manager service | Else visitors that aren't signed in see the same image for every user |
| Sites where old mailboxes are recycled (ex: a company domain): lower `UndoEmailHours` of the user manager; users should change their address from a device they have used for a while (`KeepEmailDeviceDays`, 14 days) or have a passkey (optional) | Whoever gets the old mailbox can take the account back while the undo link works; the owner ends it at once from a device known well before the change, or with an older passkey |
| After removing the last legacy (non SCRAM) authorizer: nothing to do, the sign in page refuses legacy answers from then on. After adding one: browsers that remember the site as SCRAM only refuse its users for up to 30 days (clearing the site data of the browser ends it) | The sign in page refuses a downgrade to the legacy proof |

## Related

- [SysWeaver.Auth.Core](../SysWeaver.Auth.Core/README.md): SCRAM, `SimpleAuthorizer`, API keys, the fake answers for unknown users, the secrets backups (`MachineSecretsBackup`)
- [SysWeaver.Storage](../SysWeaver.Storage/README.md): `DataProtection` and the key value stores
- [SysWeaver.Common](../SysWeaver.Common/README.md): the machine key (`PlatformTools.Encrypt`), `SealedValue`, `CredentialFileSealer`, `InteractiveGuard`
- [SysWeaver.OsServices](../SysWeaver.OsServices/README.md): the `seal`, `unseal`, `backup_tpm` and `restore_tpm` verbs; SwSeal and SwBackupSecrets in [SysWeaver.Tools](https://github.com/dosh1974/SysWeaver.Tools/blob/main/README.md)
- [SysWeaver.MicroService.Auth](../SysWeaver.MicroService.Auth/README.md): the sign in protocol (`GetUserSalt`, `Login`, `GetPasswordPolicy`, `TokenAuth`), its rate limits
- [SysWeaver.MicroService.UserManager](../SysWeaver.MicroService.UserManager/README.md): protected personal data, action tokens, shared databases
- [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md): the auth gate, session ids, rate limits, intrusion detection, the probe trap
- [SysWeaver.MicroService.PassKey](../SysWeaver.MicroService.PassKey/README.md): passkeys
