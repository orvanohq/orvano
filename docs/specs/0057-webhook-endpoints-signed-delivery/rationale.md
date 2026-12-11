# 0057 rationale: webhook endpoints and signed delivery

## Context

Orvano promises webhooks in v1 (design spec, *Webhooks*): an HTTPS URL subscribes to event patterns, each delivery is signed in the Standard Webhooks format, and its ID works as an idempotency key. Feature 62 is the first half; feature 63 adds retries, the delivery log, replay, test sends and auto disable. Events already flow through the outbox into the ordered log `core.events` (spec 0008), and realtime (specs 0042, 0046, 0050) already turns log entries into event objects per caller. Whatever 62 builds must let 63 add retries and a log without changing the delivery shape.

The hard part is security. A webhook is an outbound HTTP request to a URL a project member types. On a self hosted server that URL can point at the server's own Postgres, the executor's control API, a Docker socket proxy, the cloud metadata service (`169.254.169.254`, `fd00:ec2::254`, `100.100.100.200`) or anything else on the private network. Classic tricks bypass naive checks: odd IP encodings (`2130706433`, `0x7f.1`, `[::ffff:127.0.0.1]`, NAT64 forms), DNS names that resolve to private addresses, DNS rebinding (a public answer at check time, a private one at connect time), and redirects to a private address. Each must be closed at a point the attacker cannot get around.

Two more forces shape the design. First, a webhook carries data out of the project with no reader attached: what it sends must never be more than the project allows the person or agent who set it up to read, and never another project's data. Second, the secret signs every delivery, so it must be recoverable for signing yet never readable after creation, and rotation must not drop deliveries while the receiver switches over.

## Options considered

### Option 1: a stored message per endpoint and event, sent by a job through a guarded handler (chosen)

A consumer matches each deliverable event against the project's endpoints and stores one message row per match with the exact body bytes; a job signs at send time and posts through a `SocketsHttpHandler` whose `ConnectCallback` resolves the host, checks every address and connects to a checked one.

**Pros**:
- Idempotent by construction: the unique `(endpoint, event)` row holds the `msg_` ID, so repeats send the same `webhook-id` and bytes.
- The stored body survives the event log's 24 hour trim, which feature 63's 24 hour retries and replay need.
- The check sits at the socket, so encodings, rebinding and redirects cannot get around it.

**Cons**:
- Bodies are stored, costing space for the retention window.
- One more consumer and job kind to run and watch.

### Option 2: send straight from the consumer's log read, no message rows

A consumer reads the log and posts each event to each matching endpoint, moving its bookmark only after the posts.

**Pros**:
- No stored bodies; fewer tables.

**Cons**:
- Breaks spec 0008's rule that a consumer does database work only and never calls outside the process; one slow receiver stalls every project's webhooks.
- No stable per endpoint ID, no place for retries or a log, and the 24 hour trim removes the event before a long retry window ends.

### Option 3: send through the executor's egress proxy

Post webhooks through the function sandbox's egress proxy (spec 0053), which already has a deny list.

**Pros**:
- One deny list for both kinds of outbound traffic.

**Cons**:
- Couples webhooks to the executor being up; an instance without functions would lose webhooks.
- The proxy's allow list is per project for functions, a different policy; adding webhook rules widens the sandbox wall, which needs its own spec and executor tests.
- Another hop for every delivery.

### Option 4: check the URL at create time only

Resolve and check the host when the webhook is created or updated, then send with a normal `HttpClient`.

**Pros**:
- Simple; uses the default client.

**Cons**:
- Rebinding defeats it: the name later resolves to a private address.
- Redirects and proxies need their own handling anyway.

## Rationale

Option 1 is the only one that keeps the pipeline rules (consumers do database work, outside calls run as jobs) and closes SSRF where it cannot be bypassed. The check at connect time is the real wall: the guard sees the very address the socket will use, so whatever form the URL took and whatever DNS answers later, a denied address is never connected to. The create time checks on literals and well known names exist to give the member a clear `422` early, not as the defense. Turning off redirects, proxies and cookies removes the other routes around the guard, and refusing the whole request when any resolved address is denied avoids the "first address public, second private" trick with happy eyeballs or retries.

Storing the exact body and signing at send time fits both halves of the feature: the bytes the receiver verifies are the bytes in the row, a repeat or a feature 63 retry resends them with a fresh timestamp, and rotation needs no rewrite of pending messages because the job reads the current and previous secret when it sends. The `msg_` ID per endpoint and event follows Standard Webhooks, where the ID names one message to one receiver and stays the same across retries.

Reusing realtime's event object, by moving its builder to Infrastructure, keeps one shape across realtime, the inspector and webhooks, which the project rules ask for. A webhook acts like a server key on the event log, so it gets the server key's bodies; that is also why creating one, or pointing it somewhere else, requires a caller that already bypasses table rules: members on `management` and agents holding `admin`. An agent under rules could otherwise make a webhook carry rows it may not read. Webhooks stay on `management` like room rules: they are project configuration, and leaving keys out keeps the public SDKs free of a method that ships every row out of the project.

The list of deliverable types is explicit rather than "every event with a project": it keeps credential and settings events (keys, agent tokens, signing keys, sign in requests) out by default, and a new event type becomes deliverable only by a deliberate spec change. The address rule copies the executor's ranges (the strictest list in the repo) into Infrastructure because the executor may not reference Infrastructure and other sessions own both the executor and Email right now; unifying the three copies is a follow up.

The secret is shown once, like API keys and agent tokens. A readable secret would need its own audit trail and widens who can forge deliveries; rotation with a grace period covers the lost secret case.

### Cross check (another model, applied)

A read only cross check on a second model found fifteen issues, all applied to `index.md`: HTTP/1.1 only so no HTTP/2 or HTTP/3 path skips the connect check; the message row and its job written in one transaction with a dedupe key, and an hourly sweep that ends a message whose job died (`internal`); the server's own interface addresses always denied and the metadata addresses denied even under an allow range; exact header rules (`Connection: close`, `Content-Length`, no `Accept-Encoding` or `Expect`); pattern parts must equal in count, with the resource slot of a topic matched as a wildcard when validating; a field by field review table of what each deliverable type sends, pinned by a test; rotate needs `admin` for agents because its answer is a forging secret; a pending cap per endpoint (`backlog`) so one endpoint cannot fill the job queue; the connect timeout, address cap, zone IDs, IDN host and TLS 1.2 floor named; the missing error codes and dry run, paging and route details; the URL's query redacted in events and audit rows; the body serializer and byte count named; the released project hold stated; and no audit row for message rows.

## References

**Project sources**:
- Spec 0008, consumers do database work only and jobs do outside work; the 24 hour log retention.
- Spec 0009, `ISecretProtector` sealing per project.
- Specs 0042 and 0050, `RealtimeEvent` and the inspector's server key bodies.
- Spec 0053, the executor's `DeniedRanges`; spec 0054, the SMTP private host check that connects to the checked address.
- Spec 0013 and 0033, `webhooks.*` scopes and the agent `admin` rule; spec 0043, `agent.approval_required` for changes that open data.

**Practices & standards**:
- Standard Webhooks specification: `webhook-id`, `webhook-timestamp`, `webhook-signature` (`v1,` base64 HMAC SHA256 over `id.timestamp.body`, several signatures space separated), `whsec_` base64 secrets.
- OWASP SSRF prevention: resolve and check every address, connect to the checked one, deny redirects, block metadata and private ranges in every encoding.
- IANA special purpose address registries for IPv4 and IPv6.
