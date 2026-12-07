# Deployment and production

[⬆ Docs](README.md)

> What a production deployment must set or decide that the developer configs in the repositories leave open. The configs in the repositories are developer configs: a deployment uses its own config, tuned and secured, with every secret in a key file (never in a config). See [Security.md](Security.md) for the threat model and the protections themselves.

## Checklist

| Area | Setting | Why |
|---|---|---|
| External address | `ExternalRootUri` (HttpServerBaseParams) | Absolute links (e-mails, redirects, passkey origin checks) |
| Reverse proxy | `TrustedProxies` (HttpServerBaseParams) | Client addresses for rate limits, bans and audit |
| Secrets | Key files, never config values; sealed on each server (`SwSeal`) | Configs are copied, logged and committed; a sealed key file is useless on another computer |
| Machine key | A TPM 2.0, and a secrets backup (`SwBackupSecrets`) | The machine key protects every sealed secret, it can't be recovered without the backup |
| Key folder | An ACL for Administrators / SYSTEM and the service accounts | Plain key files are only as safe as the folder |
| Shared user database | The same `AppInfoParams.DataProtectionSecret` name, the secret on every computer | Every service must use the same data protection secret |
| AWS End User Messaging | The SQS queue policy (`aws:SourceArn`) | The queue is trusted as the source of delivery events |
| Caps | Request, table and image limits | Defaults suit a general site, tune to the load |

## External address (ExternalRootUri)

Always set `ExternalRootUri` (ex: `"https://www.mydomain.com/"`), or listen on a fixed prefix (a host name, not a wildcard).

When it isn't set, the server uses the local prefix, or **the prefix of the first request it handles**. On a wildcard listener (`https://*:443/`) that prefix comes from the client's Host header. Whoever sends the first request after a start then picks the address used in e-mail links, and the redirect checks trust it. A configured value is never taken from a request.

## Reverse proxy (TrustedProxies)

- Null (the default) trusts only a proxy on the same machine (`loopback`).
- A proxy on another machine must be listed by its address (preferred) or a network that holds only proxies. A client that connects directly from a trusted address can set `X-Forwarded-For` itself.
- An empty array never trusts forwarding headers.
- Only `X-Forwarded-For` and `X-Forwarded-Proto` are read. The standard `Forwarded` header is ignored (proxies pass the client's one on unchanged).

A wrong value either rate limits and bans the proxy (every client shares one address), or lets clients choose their own address.

## Machine key, sealed secrets and backups

Every server has one machine key (`<KeyFolder>/SysWeaver.MachineKey`, `C:\Keys` on Windows and `/etc/keys` on Linux), sealed by the TPM. It seals the data protection secrets (in the key value stores) and the key files sealed with `SwSeal`. See [Security.md](Security.md#secrets-are-bound-to-the-machine).

Setting up a server:

1. Run the services that use protected data (user databases, API keys) as SYSTEM / LocalSystem, an administrator account or root: the data protection secrets are in administrator only stores (`[data root]/SecureStore`). The data root (`$(CommonApplicationData)/SysWeaver`, or the "AllFolders" config key) must not give other users "Delete subfolders and files".
1. Use a computer (or VM) with a TPM 2.0. On Linux run the services as root (install with `sudo`): the TPM device `/dev/tpmrm0` alone isn't enough, the secret stores need root. Without a TPM a weaker software fallback is used: check with `SwSeal -Info` (or `SwBackupSecrets -Info`), it shows the TPM version, manufacturer and firmware, whether it can be used, and how the machine key is sealed.
2. Restrict the key folder: Administrators / SYSTEM (root) and the service accounts only.
3. Copy the plain key files to the key folder (or upload them with the server manager, they are sealed on upload), then seal them on the server: `SwSeal -Preview <KeyFolder>\*.txt+`, then `SwSeal <KeyFolder>\*.txt+`. Never copy sealed key files to another computer, they only work where they were sealed.
4. Start the services once (the data protection secrets are created on first use), then back up: `SwBackupSecrets <zip>`. It asks for a password (at least 12 characters with upper and lower case letters and a number) and writes the machine key and the data protection secrets of all applications on the computer to a new zip (about 15 MB). Keep the zip and the password apart. Back up again after adding services.

Restoring (a re-installed or replaced computer): `SwBackupSecrets -Restore <zip>`, before anything SysWeaver runs on the new computer (a missing machine key is created on first use). Don't copy the old `SysWeaver.MachineKey` back afterwards. It shows exactly what changes (the machine key, added, conflicting and re-sealed secrets, sealed files that would become unreadable) and needs a typed code; a different secret or machine key is only replaced after a separate confirmation. `-Preview` only shows the changes. Restart the services afterwards.

Services on several computers that share a user database need the same data protection secret: set the same `AppInfoParams.DataProtectionSecret` name in all of them, read the secret on the first computer (`auth/GetDataProtectionSecret`, Admin) and store it on the others with `SwUpgradeSecret <file> <name>` (or restore a secrets backup of the first computer there).

Unsealing, backups and restores run elevated (UAC / sudo) and only from an interactive console by a person (a random code must be typed); they can't be run from scripts or scheduled tasks. Sealing (`SwSeal`, the `seal` verb) can be automated.

## AWS End User Messaging (SMS delivery events)

Delivery and inbound events are read from the SQS queues in `QueueUrls` with the account's credentials. There is no HTTP endpoint. The service trusts every message on those queues, so **only the SNS topic of the account's End User Messaging events may send to them**.

The queue policy (replace the region, account, queue and topic):

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Sid": "OnlyTheEventTopic",
      "Effect": "Allow",
      "Principal": { "Service": "sns.amazonaws.com" },
      "Action": "sqs:SendMessage",
      "Resource": "arn:aws:sqs:REGION:ACCOUNT:QUEUE",
      "Condition": { "ArnEquals": { "aws:SourceArn": "arn:aws:sns:REGION:ACCOUNT:TOPIC" } }
    }
  ]
}
```

- Don't add other `sqs:SendMessage` grants (no `"Principal": "*"`, no cross account access).
- The credentials the server uses need only `sqs:ReceiveMessage`, `sqs:DeleteMessage` and `sqs:GetQueueAttributes` on these queues, besides the sending permissions.
- The service doesn't check the SNS envelope's `TopicArn`, and it publishes a delivery event for an unknown message id. The queue policy is the protection.

## Caps to tune

The defaults suit a general site. Lower them where the load or the hardware calls for it.

| Cap | Default | Where | Notes |
|---|---|---|---|
| Decompressed api request body | 64 MB | `MaxDecompressedSize` (ApiHttpServerModuleParams) | Enforced chunk by chunk; a small compressed body can still cost up to this much work per request |
| Table rows per request | 100 000 | `TableDataTools.DefaultMaxAllowedRows` | Large tables cost memory and serialization time per request |
| Source image pixels | 100 M | `ImageRepoService.MaxSourcePixels` (constant) | Larger uploads are refused before decoding |
| MCP batch | 32 messages | `McpService.MaxBatch` (constant) | Larger JSON-RPC batches get `-32600` |
| Rate limits | Per api | `WebApiRateLimit` / server wide limits, the IP rate limiter params | Check the limits of the public (anonymous) apis against the expected traffic |

The constants need a code change. The others are config values.

## Public by design

- The fake e-mail and SMS services (development helpers) are public. **Don't register them in a production config.**
- An AI chat is never open to every user: give every AI chat room a join auth.
