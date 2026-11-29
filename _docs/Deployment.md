# Deployment and production

[⬆ Docs](README.md)

> What a production deployment must set or decide that the developer configs in the repositories leave open. The configs in the repositories are developer configs: a deployment uses its own config, tuned and secured, with every secret in a key file (never in a config). See [Security.md](Security.md) for the threat model and the protections themselves.

## Checklist

| Area | Setting | Why |
|---|---|---|
| External address | `ExternalRootUri` (HttpServerBaseParams) | Absolute links (e-mails, redirects, passkey origin checks) |
| Reverse proxy | `TrustedProxies` (HttpServerBaseParams) | Client addresses for rate limits, bans and audit |
| Secrets | Key files, never config values | Configs are copied, logged and committed |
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
