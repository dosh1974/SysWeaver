# Deploying and securing a SysWeaver server

[⬆ Docs](README.md)

> Step by step: set up a server so its data is protected, back it up, and get it back after a disaster. For the overview with diagrams, open [DataProtection.html](DataProtection.html). For the full security model, see [Security.md](Security.md).

The examples use a service called `MyService` on a server called `web01`. Replace them with your own names.

---

## Before you start

### The idea in 30 seconds

```
TPM chip ──seals──▶ machine key ──seals──▶ data protection secrets ──encrypt──▶ your data
                    C:\Keys\…              [data root]\SecureStore\…           databases, key value stores
                    (also seals your key files)
```

- A copy of the data, the key folder or even the whole disc is useless on another computer.
- **That cuts both ways.** If the machine dies and you have no **secrets backup**, you can't read your own data backups either.

### Words used below

| Term | Means | Windows | Linux |
|---|---|---|---|
| **Key folder** | Holds key files (passwords, API tokens) and the machine key | `C:\Keys` | `/etc/keys` |
| **Data root** | Where SysWeaver keeps application data and the secret stores | `C:\ProgramData\SysWeaver` | `/var/lib/SysWeaver` |
| **Manifest** | The service's config, next to the executable | `MyService.Services.json` | same |
| **Key value store** | The settings store in each application's folder in the data root | | |
| `$(KeyFolder)` | Written in a manifest, it is replaced by the key folder path | | |

### The tools

`SwSeal` and `SwBackupSecrets` ship prebuilt in `SysWeaver\_tools` (Windows x64). Copy them to the server or put them on `PATH`.

**On Linux** there are no prebuilt tools: use the same commands as verbs of any service executable (`seal`, `backup_tpm`, `restore_tpm`). Each step below shows both.

---

## 1. Check the machine

Use a computer or VM with **TPM 2.0** turned on. Most servers have one, and Hyper-V, VMware, Azure, AWS and GCP all offer a virtual TPM.

```
SwSeal -Info
```

It should say `TPM: available`, followed by the version, manufacturer and firmware, and `Fallback: … (not used, the TPM is available)`. If it reports the software fallback in use, fix the TPM before you go on: without one, anyone with a disc image can unseal everything.

A machine key made without a TPM moves to the TPM by itself once one is turned on later (a virtual TPM added to the VM, or the TPM enabled in the BIOS / UEFI): the next service start (or any administrator / root process that loads the key) re-seals the key file with the TPM. The key stays the same, so nothing that is already encrypted on disc or in a database is re-encrypted, and the secrets backup stays valid. `SwSeal -Info` then shows `Sealed by: Tpm`.

**Linux:** check that the device exists with `ls -l /dev/tpmrm0`. The services run as root, so they can open it. The `backup_tpm` and `restore_tpm` verbs start with a one-line TPM summary, so you'll see there if the software fallback is in use.

**Also turn on disc encryption** (BitLocker or LUKS). SysWeaver doesn't encrypt uploaded user files, logs or audit files.

> **Rebuilding a server from backups?** Stop here and go to [Restore: the server was rebuilt](#the-server-was-rebuilt-new-os-disc-or-hardware). The secrets must be restored **before** anything SysWeaver runs.

---

## 2. Lock down the key folder

SysWeaver protects the machine key file itself, but **you** set the permissions of the folder.

**Windows** (elevated prompt):

```bat
mkdir C:\Keys
icacls C:\Keys /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F"
```

**Linux:**

```bash
sudo mkdir -p /etc/keys
sudo chown root:root /etc/keys
sudo chmod 700 /etc/keys
```

---

## 3. Keep secrets in key files, never in manifests

Manifests get copied, logged and committed to git. Key files don't. A manifest should only hold the **path** to a key file.

**Good:**

```jsonc
{
  "Type": "SysWeaver.MicroService.UserManagerService, SysWeaver.MicroService.UserManager",
  "Params": {
    "CredFile": "$(KeyFolder)/MyService_MySql.txt",   // database login, in a key file
    "Schema": "MyServiceUsers",
    "PasswordHashString": "MyServiceUsers"            // not a secret, see below
  }
}
```

`C:\Keys\MyService_MySql.txt`:

```
# MySQL account of MyService
myservice:Tr0ub4dor&3-horse-staple
```

**Bad:** `"Password": "Tr0ub4dor&3-horse-staple"` in the manifest.

`PasswordHashString` is not a secret. It ties stored password verifiers to the application. Services that share a user database must use the same value, and changing it invalidates every password.

### Simple authorizer users: store verifiers, not passwords

The manifest points at a users file:

```jsonc
{
  "Type": "SysWeaver.Auth.SimpleAuthorizer, SysWeaver.Auth.Core",
  "Params": { "Location": "$(KeyFolder)/MyService_Users.txt" }
}
```

Each line of that file is `user:password:roles`. Replace the password with a `$s1$` verifier, which can't be used to sign in. Make one with the **Generate password hash** admin page, or with the `hash` verb:

```
MyService hash admin "Correct-Horse-42"
```

The `hash` verb leaves the password in your shell history (on Linux, prefix the command with a space if `HISTCONTROL=ignorespace` is set). The verb prints `admin:$s1$…`. Add the roles and put the line in the file:

```
# C:\Keys\MyService_Users.txt
admin:$s1$AAAA…:Admin, Ops
```

---

## 4. Seal the key files

**Windows:** preview first, then seal (the trailing `+` includes sub folders):

```
SwSeal -Preview C:\Keys\*.txt+
SwSeal C:\Keys\*.txt+
```

**Linux:** one file at a time, with any service executable:

```bash
for f in /etc/keys/*.txt; do sudo ./MyService seal "$f"; done
```

After sealing, the file looks like this:

```
# MySQL account of MyService
myservice:!SwSealed1!AQx8f0Vb3kq…
```

- Services keep working, with no config change and no restart.
- Verifiers (`$s1$`) and unknown formats (.pem, json) are left alone.
- The first seal also creates the machine key.
- A sealed key file only works with **this** machine key. Keep the plain originals in a password manager or offline vault, so you can seal them on another machine.
- Uploading through the server manager? Upload the plain file over https: it is sealed in memory before it reaches the disc.

---

## 5. Install the services

**Windows:**

```
MyService install
MyService start
```

**Linux:**

```bash
sudo ./MyService install
sudo ./MyService start
```

The services must run as **LocalSystem** (Windows) or **root** (Linux), because the data protection secrets are in administrator-only folders. `install` on Windows uses LocalSystem. On Linux the service runs as the user who ran `install`, hence `sudo`.

Don't give other users "Delete subfolders and files" on the data root.

**Start every service once.** Each one creates its data protection secret on first use.

---

## 6. Make the secrets backup ⚠️

**Windows:**

```
SwBackupSecrets D:\Backup\web01-secrets-2026-12-01.zip
```

**Linux** (the password goes on the command line, so clear the history afterwards):

```bash
sudo ./MyService backup_tpm /root/web01-secrets-2026-12-01.zip 'Long-Backup-Pass-2026'
history -c
```

What happens:

1. Type the code it shows.
2. It lists the machine key and every secret it found.
3. Enter a password twice (at least 12 characters, with upper and lower case letters and a number). On Linux the password comes from the command line instead.
4. It writes the zip (about 15 MB, AES-256) and verifies it.

**Read the output.** A red `Can't be read (not backed up)` line means a secret is missing from the zip. Applications configured with their own `AllAppFolders` aren't found at all.

Then:

- **Move the zip off the server** into your backup system.
- **Store the password somewhere else**, such as a password manager or a sealed envelope in a safe. Anyone with both can read all your protected data.
- **Make a new one after adding a service** (new secret). The tool never overwrites, so use a dated name.
- **Do this on every server.** Each has its own machine key.

> The backup must be run by a person at an interactive console. It elevates, then asks for a code, so it can't be scheduled. That's deliberate.

---

## 7. Set up the regular data backup

The secrets backup holds no data, and the data backup holds no usable keys. You need both.

| Back up | Windows | Linux |
|---|---|---|
| Data root | `C:\ProgramData\SysWeaver` | `/var/lib/SysWeaver` |
| Service folders (manifests, `*.Config.json`, logs, SQLite `Data\`) | where you installed the services | same |
| External databases | `mysqldump`, `pg_dump`, SQL Server backup | same |
| Secret name files (`DataProtectionSecretFile`) | usually in the key folder | same |
| Optional: the sealed key files | `C:\Keys\*.txt` | `/etc/keys/*.txt` |
| Extra folders set in config (`AllFolders`, `UserStorage` `Folders` …) | | |

Rules:

- **Run the job as SYSTEM or root.** The `SecureStore` folders are readable only by administrators.
- **Copy a consistent state.** Use a volume snapshot (VSS, LVM or the hypervisor's), or stop the services during the copy.
- **Keep versions.** A plain mirror also copies a deletion or ransomware damage. Your backup target must keep history.
- **Back up the data root as a whole.** An application's `Audit` and `KeyValueStore` folders must come from the same moment, or the audit hash chain won't verify.

Example, Windows (scheduled task running as SYSTEM, into a target that keeps versions):

```bat
robocopy C:\ProgramData\SysWeaver \\backup01\web01\SysWeaver /MIR /B /R:2 /W:5 /LOG:C:\Logs\backup.log
mysqldump --defaults-extra-file=C:\Keys\backup_mysql.cnf --single-transaction --all-databases > \\backup01\web01\mysql.sql
```

Example, Linux (root's crontab):

```bash
rsync -a --delete /var/lib/SysWeaver/ backup01:/backups/web01/SysWeaver/
mysqldump --defaults-extra-file=/etc/keys/backup_mysql.cnf --single-transaction --all-databases | gzip > /backups/web01/mysql.sql.gz
```

`backup_mysql.cnf` is read by `mysqldump`, not by SysWeaver, so it **can't be sealed**. Give the backup a read-only database account and keep the file in the restricted key folder.

---

## 8. Harden the web front

These go in the `Params` of the HTTP server service (`NetHttpServerService` or `AspHttpServerService`):

```jsonc
{
  "Type": "SysWeaver.MicroService.NetHttpServerService, SysWeaver.MicroService.NetHttpServer",
  "Params": {
    "ListenOn": [ { "Prefix": "https://*", "AddToFirewall": true, "Certificate": "*" } ],
    "ExternalRootUri": "https://www.example.com/",
    "TrustedProxies": [ "10.0.0.5" ],
    "PassKeyRoles": [ "admin", "debug", "ops", "usermanagement" ],
    "ScriptPolicyEnforced": true
  }
}
```

| Setting | Why | When |
|---|---|---|
| HTTPS only | Plain http can't protect sign in or sessions | Always. Plain http only on a trusted LAN. |
| `ExternalRootUri` | Otherwise the first request after a start can pick the address used in e-mail links | Always |
| `TrustedProxies` | Otherwise all clients look like the proxy, and rate limits and bans hit it | Only for a proxy on **another** machine. A proxy on the same machine is trusted by default. |
| `PassKeyRoles` | A phished password never reaches the admin roles | After every admin has added a passkey on their profile page |
| `ScriptPolicyEnforced` | Injected script doesn't run | Once the log shows no "script policy would block" warnings |

More settings: [Deployment.md](Deployment.md).

---

## 9. Restore recipes

| What happened | Secrets zip | Data backup | Plain key files |
|---|:-:|:-:|:-:|
| Server rebuilt | ✓ | ✓ | ✓ (or the old sealed folder) |
| TPM reset, disc intact | ✓ | | |
| Data lost or corrupted | | ✓ | |
| Move a service | ✓ or export | ✓ | ✓ |

### The server was rebuilt (new OS, disc or hardware)

**Restore the secrets before installing, sealing or starting anything SysWeaver.** Anything that runs first creates a new machine key.

```
1. Windows: SwBackupSecrets -Restore D:\Backup\web01-secrets-2026-12-01.zip
   Linux:   copy a service's files (don't install), then
            sudo ./MyService restore_tpm /root/web01-secrets-2026-12-01.zip 'Long-Backup-Pass-2026'
   → expect "Machine key: none exists, the key from the backup is installed" and every secret "added"
2. Restore the data root, the databases, the service folders and the secret name files.
3. Lock down the key folder (section 2), then put the key files back. Either copy in the
   plain originals and seal them, or copy the old sealed key files: the machine key is the
   old one, so they work. Never copy back SysWeaver.MachineKey, SysWeaver.MachineKey.*.old
   or SysWeaver.MachineSeal.Entropy: that would overwrite the key you just restored.
4. Install and start the services. Sign in and look up a user by e-mail address.
```

If step 1 shows `a DIFFERENT working key exists` and CONFLICTs, something already ran and created new ones. On a freshly rebuilt server, type **YES** to both.

### The TPM was cleared or the motherboard swapped (disc intact)

Services can't read the machine key any more. Nothing is lost yet: SysWeaver never overwrites an unreadable key file.

```
1. Stop the services.
2. SwBackupSecrets -Restore D:\Backup\web01-secrets-2026-12-01.zip      (Linux: restore_tpm)
3. Start the services.
```

The preview looks scarier than it is:

- `Machine key: the current key can't be read …, it's replaced`: the old key comes back, sealed by the current TPM.
- **Every secret shows `CONFLICT, the current secret can't be read`.** Either answer is fine: *no* keeps them (they become readable again with the restored key), *YES* writes the same values.
- The sealed key files are listed. They work again too.

**Only use this server's own backup here.** The tool can't tell whose backup it is, and it doesn't ask for an extra YES when the current key is unreadable.

### Only data was lost

The keys are fine. Stop the service, restore its folder or database from the data backup, then start it.

### Move a service or database to another server

- **Fresh server:** restore the old server's secrets backup on it first (as for a rebuild), then copy the data.
- **Server already in use:** move only the shared secret.
  1. On the old server, sign in as an Admin and open `https://web01/Api/auth/GetDataProtectionSecret`. The call is audited.
  2. The answer is JSON. On the new server, save the value of `Secret` (Base64) to a file and run:

     ```
     SwUpgradeSecret D:\Temp\users-secret.txt Users
     del D:\Temp\users-secret.txt
     ```

  3. Set `"DataProtectionSecret": "Users"` in the service's `AppInfo` params (see section 10).

  `SwUpgradeSecret` is in the internal SysWeaver.Temp repository.

### Reading the restore preview

Nothing changes until you type the code. Use `-Preview` to see the plan without changing anything:

```
SwBackupSecrets -Restore -Preview D:\Backup\web01-secrets-2026-12-01.zip
```

| Line | Meaning | What to do |
|---|---|---|
| `identical, unchanged` | Already the same | Nothing |
| `missing, added` | Installed from the backup | Fine |
| `kept, re-sealed` | The current secret stays, sealed with the restored key | Fine |
| `current key can't be read …, it's replaced` | Broken machine key | Expected after a TPM reset |
| `can't be read … and isn't in the backup` | A broken secret the backup can't fix | Its data must come from elsewhere |
| `a DIFFERENT working key exists` | A working machine key would be replaced, and key files sealed with it break | YES on a freshly rebuilt server. **Stop and check** on a server in use. |
| `CONFLICT` | The secret here differs from the backup, or can't be read | Replacing a *readable* one makes its data unreadable. It is kept unless you type YES. |

---

## 10. Several servers, one user database

All services that share a user database need:

1. The same `PasswordHashString` (in the user manager params).
2. The same data protection secret name (in the `AppInfo` params):

```jsonc
{
  "Type": "SysWeaver.AppInfo, SysWeaver.Common",
  "Params": { "DataProtectionSecret": "Users" }
}
```

On the same computer that's all: the first service creates the secret and the others find it by name. On other computers, import the secret with `SwUpgradeSecret` (see above), or restore the first server's secrets backup on a fresh one.

If the secrets don't match, the service refuses the database and logs an error. Nothing is damaged: fix the secret and restart.

---

## 11. Routine

| How often | What |
|---|---|
| After every new service or server | New secrets backup, on that server |
| Nightly | Data backup |
| Monthly | "Verify integrity" in the audit browser. Check Problems and intruder alerts in the server manager. |
| Yearly, or after big changes | **Test restore** onto a spare VM: secrets backup plus last night's data, then sign in and find a user by e-mail address |
| When a key is rotated | Update the plain copy in the vault, copy it to the server, and seal it |

Don't change the assembly name of a deployed program: the application folder and its default secret are named after it, so a renamed build starts empty.

---

## Command cheat sheet

| Windows tool | Linux (service verb) | Does |
|---|---|---|
| `SwSeal -Info` | | Shows the TPM status and how the machine key is sealed |
| `SwSeal -Preview <files>` | | Shows what would be sealed |
| `SwSeal <files>` | `sudo ./MyService seal <file>` | Seals key files in place |
| `SwSeal -Unseal <file>` | `sudo ./MyService unseal <file>` | Unseals (elevated, interactive, typed code) |
| `SwBackupSecrets <zip>` | `sudo ./MyService backup_tpm <zip> <password>` | Backs up the machine key and all data protection secrets |
| `SwBackupSecrets -Restore <zip>` | `sudo ./MyService restore_tpm <zip> <password>` | Restores, with a preview and confirmation |
| `SwBackupSecrets -Restore -Preview <zip>` | | Shows what a restore would change |
| `MyService hash <user> <password>` | same | Prints a `$s1$` users file line |
| `SwUpgradeSecret <file> <name>` | | Stores an exported secret under a shared name (SysWeaver.Temp) |

The verbs work on Windows too, but `SwBackupSecrets` is better there: it asks for the password at the keyboard instead of taking it on the command line.

## Related

- [DataProtection.html](DataProtection.html): the visual overview
- [Security.md](Security.md): the security model, attack resistance and known weaknesses
- [Deployment.md](Deployment.md): production settings (proxies, caps, AWS)
- [SwSeal](https://github.com/dosh1974/SysWeaver.Tools/blob/main/SwSeal/README.md), [SwBackupSecrets](https://github.com/dosh1974/SysWeaver.Tools/blob/main/SwBackupSecrets/README.md)
