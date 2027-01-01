# 0057. Webhook endpoints and signed delivery: a project subscribes HTTPS URLs to event patterns, a consumer turns each matching event into a stored message, and a job posts it signed in the Standard Webhooks format through an outbound guard that reaches only public addresses

**Date**: 2026-12-11
**Status**: Accepted

> Amended 2026-12-13 by [spec 0067](../0067-mcp-full-tool-set/index.md): AC-18 changes: an agent's `webhook.create` answers `secret: null` (deliveries are still signed), `webhook.rotate_secret` has no agent mark, and `create_webhook` is an MCP tool beside `list_webhooks`.
>
> Amended 2026-12-31 (SR-34 in spec 0097): an endpoint's certificate is checked with only the certificates its server sent, so an incomplete chain is a `tls_failed` try too (**AC-13**).

> Amended 2026-12-31: AC-13 denies two more IPv6 ranges (`2001:2::/48`, `2001:10::/28`), refuses the metadata and credential addresses of more clouds whatever an operator lifts, and a failed read of the server's own interfaces keeps the last list (until a first read nothing is sent).
>
> Amended 2027-01-01: AC-13 names the whole block `2001::/23` in place of three ranges inside it, with the allocations IANA marks globally reachable left out.

## Summary

A project can now register webhook endpoints: an HTTPS URL plus a list of event patterns such as `db.posts.*`. When an event of that project matches, Orvano stores one message for that endpoint (its ID is the `webhook-id` a receiver uses as an idempotency key) and a background job posts it, signed with HMAC SHA256 in the Standard Webhooks format. Every outbound request goes through one guard that resolves the host itself, refuses any private, loopback, link local or metadata address in any encoding, connects only to the address it checked, and never follows a redirect. The body is the same event object realtime sends a server key, never a second shape, and only the project's own events reach its endpoints. Endpoints, their patterns and secret rotation are managed from the API (members, agents with care, MCP), the CLI list and a new console page; retries, the delivery log, replay, test sends and auto disable are feature 63, which extends the message row this spec creates.

## Requirements

**User stories**:
- As a developer, I want to subscribe my HTTPS endpoint to `db.orders.*` and `user.created` so that my own backend learns about changes without polling.
- As a developer, I want each delivery signed in the Standard Webhooks format so that the standard libraries verify it and I can drop forged or replayed requests.
- As a developer, I want a stable message ID on every delivery so that I can process each event once even when it arrives twice.
- As a developer, I want to rotate an endpoint's secret with a grace period so that I can roll the secret on my receiver without dropping deliveries.
- As an instance operator, I want webhooks to be unable to reach my private network, the cloud metadata service or the server's own addresses, so that a project member cannot use them to attack the server. (Orvano's own public name stays reachable, like any public site; what it serves there is the public API.)
- As an agent, I want a `list_webhooks` tool so that I can see where a project's events go while I build it; I create a webhook through the API, under the same checks, because its answer holds a secret that no tool result may carry.

**Acceptance criteria** (the contract, each one checkable on its own):

*Endpoints*
- **AC-1**: `webhook.create` (`POST /v1/webhooks`, management, developer) takes `url` (required), `events` (1 to 50 patterns, required), `description` (optional, at most 200 characters) and `enabled` (optional, default `true`), and answers `201` with the webhook body (AC-4) plus `secret`: `whsec_` followed by the base64 of 32 random bytes, shown only in this answer (`.WithSecretResponse()`), `null` in a dry run. It writes `webhook.created` and its audit row; neither holds the secret, and both hold the URL with any query string replaced by `?redacted` (a receiver may put a token there).
- **AC-2**: `webhook.list` (paged, newest first), `webhook.get`, `webhook.update` (`PATCH`, any of `url`, `events`, `description`, `enabled`) and `webhook.delete` work as their names say. Reads need viewer, changes developer. Every change supports `Idempotency-Key` and `Orvano-Dry-Run`. Update writes `webhook.updated` with the changed fields in its audit `diff` (a `url` in the diff is redacted like AC-1's); delete writes `webhook.deleted` and removes the endpoint's messages. An unknown ID, or one of another project, answers `404` `webhook.not_found`.
- **AC-3**: A project holds at most `Webhooks:MaxPerProject` endpoints (default 20); one more answers `409` `webhook.limit_reached`. Two creates racing at the limit never both succeed.
- **AC-4**: The webhook body is `id` (`whk_`), `url`, `events`, `description`, `enabled`, `secret_rotated_at`, `previous_secret_expires_at` (null when no old secret is still accepted, computed when read: an expired old secret is ignored at send and overwritten by the next rotation), `created_at`, `updated_at` and `last_delivery` (`null`, or `{id, event_type, status, response_status, error, created_at, completed_at}` of the newest message). It never holds a secret. The list pages with the shared `PageRequest` cursor (newest first by `created_at`, then `id`).
- **AC-5**: `webhook_event_type.list` (`GET /v1/webhooks/event_types`, viewer) answers `{data: [...]}` (not paged; the list is fixed and short) with the deliverable event types in a fixed order, each with `type`, `summary`, `resource` (the noun a topic puts in the middle, or null) and an example `topic`, read from the event catalog. Only these types are ever delivered (see *Deliverable events*).

*URL and pattern rules*
- **AC-6**: A `url` is refused with `422` `webhook.url_invalid` unless it is an absolute URL of at most 2,048 characters with scheme `https` (or `http` when `Webhooks:AllowHttp` is on), a host, no user name or password, and no fragment; a host that is a DNS name must have at least two labels, a last label that is not all digits and not `0x` hex, and only letters, digits and hyphens per label after IDN conversion.
- **AC-7**: A `url` whose host is an IP literal (in any form .NET's URL parser accepts, such as `127.1`, `2130706433`, `0x7f.0.0.1`, `0177.0.0.1`, `[::ffff:127.0.0.1]`, `[64:ff9b::a9fe:a9fe]`) is checked against the outbound address rule (AC-13) at create and update; a refused address answers `422` `webhook.url_not_allowed`. So does a host of `localhost`, any name ending in `.localhost`, `.local`, `.internal`, `.home.arpa` or `.localdomain` (with or without a trailing dot), unless `Webhooks:AllowPrivateRanges` covers loopback.
- **AC-8**: A pattern is `*`, or 2 to 4 dot separated parts (4 since spec 0094, whose row topics name the database; amended 2026-12-31) where each part is `*` or matches `^[a-z0-9_-]{1,63}$`. A pattern matches an event when it has the same number of parts as the event's type (`db.row.created`) or its topic (`db.posts.created`) and, part by part, equals or wildcards it; `*` alone matches every deliverable event, and `db.*` matches nothing (two parts never match a three part type). When checking that a pattern can match, the middle part of a type with a resource counts as any name, so `db.posts.*` is valid before a table named `posts` exists. A table named `row` makes a topic equal to its type, which changes nothing: the type already matches every row event. A pattern that matches no deliverable type, the same pattern twice, or more than 50 patterns answers `422` `webhook.event_pattern_invalid`, whose detail names the first bad pattern. Patterns are stored as sent, in order.

*Delivery*
- **AC-9**: For each committed event of a deliverable type that carries a `project_id`, every enabled endpoint of that project, created at or before the event's `occurred_at`, whose patterns match, gets exactly one message row (`msg_` ID), whatever number of times the consumer sees the event. The row and its `webhooks.deliver` job are written in the consumer's one transaction, so a crash leaves both or neither. Matching uses each endpoint's patterns and `enabled` when the consumer runs, not when the event happened; a change made while the consumer lags applies to events it has not yet read. No endpoint of another project, and no endpoint at all for an event with no project, ever gets a message.
- **AC-10**: Each message is posted once by the job `webhooks.deliver` as `POST <url>` with body the event object (AC-11) and exactly these application headers (the HTTP layer adds only `Host`, `Content-Length` and `Connection: close`; no `Accept-Encoding`, no `Expect`, no chunked encoding): `content-type: application/json`, `user-agent: Orvano-Webhooks/1`, `webhook-id: <msg_ id>`, `webhook-timestamp: <unix seconds at send>` and `webhook-signature: v1,<base64 HMAC SHA256 of "{id}.{timestamp}.{body}" under the secret's 32 bytes>`. While an old secret is in its grace period, the header carries both signatures, the current one first, separated by one space. The reference Standard Webhooks verifiers (TypeScript `standardwebhooks`, the docs sample) accept it.
- **AC-11**: The body is `{id, type, topic, occurred_at, data}` plus `truncated: true` when cut, the same object realtime sends (`RealtimeEvent`), built by the same code: row and file events get exactly what a server key's socket gets (spec 0042, 0050), account events what the inspector shows (no `session_id`), and every other deliverable type its catalog payload as `data`. It is serialized with `OrvanoJsonContext` exactly as `ServerFrames.EventBody` does, as UTF-8 with no BOM. A body over `Webhooks:MaxBodyBytes` UTF-8 bytes (default 256 KiB) takes the row or file short form with `truncated: true`, else `data: {}` with `truncated: true`. The stored body is the exact bytes signed and sent, so a repeat sends the same bytes; event data comes from `jsonb`, which holds no `\u0000` and no lone surrogate, so `text` stores it losslessly.
- **AC-12**: A `2xx` answer within `Webhooks:Timeout` (default 10 seconds) marks the message `succeeded`; anything else marks it `failed` with `response_status` (when one came) and one `error` code: `address_not_allowed`, `dns_failed`, `connect_failed`, `tls_failed`, `timeout`, `redirect` (any `3xx`, never followed), `http_status` or `secret_unavailable`. Three more codes end a message without a request: `endpoint_disabled` (status `canceled`, AC-20), `backlog` (status `failed`, AC-27) and `internal` (status `failed`, a message whose job died, AC-21). Feature 63 retries; this spec makes one try per message. Delivery is at least once: a job that runs a message again (a crash after the send, a lost lease) sends the same `webhook-id` and body, which is why the receiver dedupes by `webhook-id`.

*Outbound guard*
- **AC-13**: Every webhook request resolves its host once, inside the connect step, and refuses the whole request (`address_not_allowed`, no byte sent) when there is no address, more than 16 addresses, or any address is in a denied range: IPv4 `0.0.0.0/8`, `10/8`, `100.64/10`, `127/8`, `169.254/16`, `172.16/12`, `192.0.0/24`, `192.0.2/24`, `192.88.99/24`, `192.168/16`, `198.18/15`, `198.51.100/24`, `203.0.113/24`, `224/4`, `240/4`; IPv6 anything outside `2000::/3` plus `::/96`, `64:ff9b:1::/48`, `100::/64`, `2001::/23` (the IETF protocol assignments) except the allocations inside it that the IANA registry marks globally reachable (`2001:1::1`, `2001:1::2`, `2001:1::3`, `2001:3::/32`, `2001:4:112::/48`, `2001:20::/28` and `2001:30::/28`), `2001:db8::/32`, `2002::/16`, `fc00::/7`, `fe80::/10`, `fec0::/10`, `ff00::/8`, `3fff::/20`, with an IPv4 mapped (`::ffff:0:0/96`) or NAT64 (`64:ff9b::/96`) address checked as the IPv4 inside. Also denied: every unicast address of the server's own network interfaces, read again with each refresh of the server's own addresses (spec 0101); a failed read keeps the last list, and until the first one succeeds no request is sent. `Webhooks:AllowPrivateRanges` lifts a range or an own address it covers, but never the clouds' metadata and credential addresses `169.254.169.254`, `169.254.170.2`, `169.254.170.23`, `fd00:ec2::254`, `fd00:ec2::23`, `fd20:ce::254` and `100.100.100.200`, which are always refused. An IPv6 literal with a zone ID (`%eth0`) is refused at create. Any port is allowed.
- **AC-14**: The socket connects to an address the guard checked, never to a second lookup, so a DNS answer that changes between check and connect (rebinding) cannot reach a denied address. The request is HTTP/1.1 only (`RequestVersionExact`, no HTTP/2, no HTTP/3, so no Alt-Svc upgrade or QUIC path skips the connect step), uses no proxy, follows no redirect, sends the URL's host in its IDN (punycode) form as `Host` and as the TLS server name, allows TLS 1.2 and 1.3 only, and validates the certificate with the platform's default rules (a failure is `tls_failed`). The 5 second connect timeout covers the lookup and every address tried in turn.
  > Amended 2027-01-01 (AC-13): the lookup counts toward the request's time limit: when that passes, the request ends although the system's resolver is still at work.
- **AC-15**: The answer's headers are capped at 64 KiB and its body is not read; the request sends `Connection: close` and the handler keeps no idle connection (`PooledConnectionIdleTimeout` 0), so every message opens a fresh, checked connection. `Webhooks:Timeout` covers the whole request, from connect to the answer's headers, through one linked cancellation token.

*Secrets*
- **AC-16**: The secret is stored only sealed with `ISecretProtector` (scope the project, purpose `webhooks.signing_secret`, context the webhook ID), never logged, never in an event, audit row, metric, error or list.
- **AC-17**: `webhook.rotate_secret` (`POST /v1/webhooks/{webhook_id}/rotate_secret`, developer) takes optional `grace_seconds` (0 to `Webhooks:MaxRotationGrace`, default `Webhooks:RotationGrace`, 24 hours) and answers `200` with the webhook body plus the new `secret` (`null` in a dry run). The old secret signs alongside the new one until `previous_secret_expires_at`; with 0 it stops at once. A second rotation drops the older secret. It writes `webhook.secret_rotated` with the grace end, never a secret.

*Access*
- **AC-18**: Every webhook operation is `management` with `.RequiresProject()`; agents reach them with `webhooks.read` for reads and `webhooks.write` for changes. An agent token without `admin` gets `403` `agent.approval_required` on create, on rotate (the answer holds a secret that could forge deliveries), and on an update that sets `url` or `events`, because the endpoint will carry rows its rules do not let it read. Turning an existing endpoint on or off, its description and delete need only `webhooks.write`: they never widen what leaves or where it goes. Viewers get `403` `auth.role_required` on every change; keys and users get `403` `auth.forbidden`.
- **AC-19**: `list_webhooks` is an MCP tool on `webhook.list`, running through the `/v1` pipeline like every tool. `webhook.create` and `webhook.rotate_secret` are not tools: their answers hold a secret, and the contract lint refuses a tool on a secret response (spec 0035). An agent with `admin` calls them over the API; one without gets AC-18's refusal.

*Lifecycle and cleanup*
- **AC-20**: A message whose endpoint is disabled when its job runs is marked `canceled`; one whose endpoint was deleted, or whose project is gone (`HoldAsync` answers false), is dropped without a request. The job reads the URL and secrets at send time.
- **AC-21**: `project.deleted` removes the project's endpoints and messages (the `webhooks` consumer queues `webhooks.forget_project`). The hourly job `webhooks.messages.trim` deletes messages older than `Webhooks:Messages:Retention` (default 7 days), and marks a message still `pending` an hour after it was made `failed` with `internal` (its job died after its tries).
- **AC-22**: Recording, updating and trimming `webhooks.messages` rows writes no outbox event and no audit row; this is a named exception added to `AGENTS.md`.
- **AC-27**: An endpoint holds at most `Webhooks:MaxPendingPerEndpoint` (default 1,000) `pending` messages; the consumer records each one past that as `failed` with `backlog` and queues no job, so one slow or busy endpoint cannot fill the job queue.

*Surfaces*
- **AC-23**: The console's Webhooks page (`/console/project/webhooks/`) lists endpoints with URL, patterns, on or off and the last delivery's status; creates one in a dialog with an event picker (from AC-5) and a free pattern field, then shows the secret once with a copy button; edits URL, patterns, description and on or off; rotates the secret with a grace choice and shows the new secret once; deletes after a confirm that names the URL. Viewers see the list without the change controls. Every state passes axe in light and dark and meets WCAG AA.
- **AC-24**: `orvano webhooks list [--json]` lists the linked project's endpoints.
- **AC-25**: The docs page `/docs/webhooks/` explains endpoints, patterns, the body, the headers, verifying a signature (with a TypeScript sample that compiles in CI and checks a known vector), idempotency by `webhook-id`, secret rotation, what the guard blocks and the settings.
- **AC-26**: The meter `Orvano.Webhooks` reports `orvano.webhooks.messages` (counter by `outcome`), `orvano.webhooks.request_duration` (histogram, seconds) and `orvano.webhooks.refused` (counter by `reason`). A log line names the webhook ID, message ID, host and outcome, never the full URL, path, query, body, headers, secret or signature.

## Decision

**Chosen option**: Option 1: a stored message per endpoint and event, made by one event consumer and sent by a job through a guarded `SocketsHttpHandler` whose connect step resolves and checks every address.

The Webhooks module adds `webhooks.endpoints` and `webhooks.messages`, one consumer that matches deliverable events against enabled endpoints and stores the signed body's bytes, a `webhooks.deliver` job that signs at send time and posts through the outbound guard in `Orvano.Infrastructure/Outbound/`, and the shared event body builder moved out of Realtime into `Orvano.Infrastructure/Events/EventBodies.cs`.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Design spec, Webhooks | `auth.user.created` as a pattern example | Patterns match event types and topics from the catalog (`user.created`, `db.posts.*`, `storage.avatars.*`) |
| Spec 0013, scope table | `webhooks.read`, `webhooks.write` reserved | Used by agents on the webhook operations (no key reaches them) |
| Spec 0042 and 0050, `EventDelivery` | Builds the event objects inside Realtime | Calls `EventBodies` in Infrastructure, which webhooks also call (same bytes, AC-11) |
| Spec 0005, prefix registry | Lists the ID types | Adds `whk` (webhook) and `msg` (webhook message) |
| Root `AGENTS.md`, Rules | Named outbox exceptions | Adds this spec's line (AC-22), and a rule that outbound requests to tenant URLs go only through the outbound guard. For `/sync` |
| Console `nav.ts`, webhooks stub | A stub page | The real page (AC-23) |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Webhooks/` | New module: `WebhooksModule` (the two public entry points), `WebhooksOptions`, `WebhooksErrors`, `WebhooksMetrics` (`Orvano.Webhooks`) |
| `…/Endpoints/` | `Webhook` (the aggregate: URL, patterns, description, enabled, the rotation rule), `WebhookUrl` (AC-6, AC-7, on top of `OutboundUrl`), `EventPattern` and `EventPatternSet` (AC-8), `WebhookSecret` (`whsec_`, 32 bytes, parse and format), `WebhookStore`, `WebhookEndpoints` (the seven operations), `WebhookBodies`, `WebhookEvents` (the four events) |
| `…/Delivery/` | `DeliverableEvents` (the list and order of AC-5), `WebhooksConsumer` (the `webhooks` consumer), `MessageStore`, `DeliverJob` (`webhooks.deliver`), `WebhookSigner` (Standard Webhooks), `WebhookSender` (the one `HttpClient`, on the guarded handler), `DeliveryOutcome` |
| `…/Cleanup/` | `ForgetProjectJob` (`webhooks.forget_project`), `TrimMessagesJob` (`webhooks.messages.trim`) |
| `…/Persistence/` | `WebhooksDbContext`, the `InitialWebhooks` baseline with the walls, `WebhooksSql` (raw Npgsql, `UseProjectAsync`) |
| `server/src/Orvano.Infrastructure/Outbound/` | `OutboundAddressRule` (AC-13), `OutboundUrl` (the URL shape and literal host checks of AC-6, AC-7), `IOutboundDns` and `SystemOutboundDns`, `GuardedConnector` (the `ConnectCallback` of AC-13, AC-14), `OutboundRefusedException` |
| `server/src/Orvano.Infrastructure/Events/EventBodies.cs` | The event object builder moved out of Realtime's `EventDelivery` (row, file, account and plain forms, the short forms, the size rule) |
| `server/src/Modules/Orvano.Modules.Realtime/Dispatch/EventDelivery.cs` | Calls `EventBodies`; no behavior change |
| `server/src/Orvano.Wire/Ids/WebhookId.cs`, `WebhookMessageId.cs` | The two IDs |
| `server/src/Orvano.Wire/Events/WebhookEvents.cs` | The four event payloads |
| `server/src/Orvano.Host/Program.cs`, `appsettings*.json` | Wires the module; dev turns on `AllowHttp` and loopback for local receivers |
| `server/src/Orvano.ServiceDefaults/Extensions.cs` | `Orvano.Webhooks` in `OrvanoMeters` |
| `server/tests/…` | The classes in *Critical test scenarios*, contract cases, the role and agent matrix rows, `ProjectWallTests`, `ReferenceRules` (the new module), `OutboundGuardAllowListTests`, the pinned counts |
| `cli/Orvano.Cli/Commands/Webhooks/` | `webhooks list` |
| `console/src/webhooks/` | `webhooks-page.tsx`, `webhook-dialog.tsx`, `event-picker.tsx`, `secret-reveal.tsx`, `rotate-dialog.tsx`, `delete-dialog.tsx`, `webhooks.ts` (queries) |
| `console/src/app/(console)/project/webhooks/page.tsx` | Replaces the stub |
| `contract/`, `sdks/ts/management/` generated, `examples/next` types | Regenerated |
| `website/src/content/docs/docs/webhooks/index.mdx`, `website/samples/typescript/verify-webhook.ts` | The docs page and its sample |

### Data model

Schema `webhooks`, one baseline `InitialWebhooks`. Both tables carry `project_id`, the project wall (`EnableProjectWall`) and an index on `project_id`.

**`webhooks.endpoints`**:

| Column | Type | Rules |
|---|---|---|
| `id` | `uuid` PK | `whk_` |
| `project_id` | `uuid` not null | the wall |
| `url` | `text` not null | at most 2,048 characters, checked by `WebhookUrl` |
| `events` | `text[]` not null | 1 to 50 patterns, `cardinality` check |
| `description` | `text` null | at most 200 characters |
| `enabled` | `boolean` not null | default true |
| `secret` | `bytea` not null | sealed (AC-16) |
| `previous_secret` | `bytea` null | sealed, same purpose and context |
| `previous_secret_expires_at` | `timestamptz` null | both or neither with `previous_secret` (check) |
| `secret_rotated_at` | `timestamptz` null | |
| `created_at`, `updated_at` | `timestamptz` not null | |

Index `(project_id, created_at DESC, id DESC)` for the list.

**`webhooks.messages`** (one per endpoint and event; feature 63 adds its attempts table and retry columns):

| Column | Type | Rules |
|---|---|---|
| `id` | `uuid` PK | `msg_`, the `webhook-id` |
| `project_id` | `uuid` not null | the wall |
| `endpoint_id` | `uuid` not null | FK `endpoints(id) ON DELETE CASCADE` |
| `event_id` | `uuid` not null | the event (`evt_`) |
| `event_type` | `text` not null | |
| `body` | `text` not null | the exact JSON sent (AC-11) |
| `status` | `text` not null | `pending`, `succeeded`, `failed`, `canceled` (check) |
| `response_status` | `integer` null | |
| `error` | `text` null | one code of AC-12 |
| `duration_ms` | `integer` null | |
| `created_at` | `timestamptz` not null | |
| `completed_at` | `timestamptz` null | set with any final status |

Unique `(endpoint_id, event_id)` makes the consumer safe to repeat. Index `(endpoint_id, created_at DESC)` for `last_delivery`, `(created_at)` for the trim, and a partial index `(endpoint_id, created_at) WHERE status = 'pending'` for the pending cap and the stale sweep.

**Relationships**: a project has 0 to `MaxPerProject` endpoints; an endpoint has many messages; an event has 0 to many messages (one per matching endpoint). Events are referenced by ID only.

**State transitions**: a message is `pending` → `succeeded` | `failed` (the try) | `canceled` (endpoint disabled at send). Final states never change in this spec; feature 63 adds `pending` → `retrying` → … and replay. An endpoint is `enabled` ⇄ disabled (member or agent); feature 63 adds the automatic off with a reason.

### Deliverable events

`DeliverableEvents` lists, in this order: `db.row.created`, `db.row.updated`, `db.row.deleted`, `storage.file.created`, `storage.file.updated`, `storage.file.deleted`, `bucket.created`, `bucket.updated`, `bucket.deleted`, `user.created`, `user.updated`, `user.deleted`, `user.email_verified`, `user.password_changed`, `user.identity_linked`, `user.identity_removed`, `user_session.created`, `user_session.ended`, `migration.applied`, `email_topic.created`, `email_topic.updated`, `email_topic.deleted`, `topic_subscription.subscribed`, `topic_subscription.opted_out`, `topic_subscription.removed`. A test pins it and asserts every type exists in the catalog, and a second test pins each type's payload property names to the review table below, so a new field in a deliverable payload fails until someone reviews it here. Never deliverable: events with no project, member, account, key, agent token, signing key, settings, platform, project and webhook events, and the sign in requests (`magic_link.requested`, `passcode.requested`, `user.verification_requested`, `user.password_reset_requested`). Adding a type is a spec change.

What leaves, per type (reviewed for this spec; none holds a secret, a token, an IP address, a user agent or SQL):

| Types | `data` |
|---|---|
| `db.row.*` | the row as a server key's socket gets it (`table`, `row`; update adds `changed`, `old_owner_id`) |
| `storage.file.*` | the file record (`id`, `bucket`, `bucket_id`, `name`, `size`, `mime_type`, `sha256`, `owner_id`, `metadata`, times; update adds `content_replaced`, `old_owner_id`), never a link |
| `bucket.*` | `bucket_id`, `name`; created and updated add `max_file_size`, `allowed_mime_types`, `public`, `rules`; deleted adds `file_count` |
| `user.created`, `user.deleted` | `user_id`, `project_id`, `email`; deleted adds `sessions_ended` |
| `user.updated` | `user_id`, `project_id`, `changed`, `labels`, `blocked` |
| `user.email_verified`, `user.password_changed` | `user_id`, `project_id`, and `via` or `reason`, `sessions_ended` |
| `user.identity_linked`, `user.identity_removed` | `user_id`, `project_id`, `identity_id`, `provider`; linked adds `new_user` |
| `user_session.created`, `user_session.ended` | the inspector form: `user_id`, `project_id` and `sign_in_method` or `reason`, no `session_id` |
| `migration.applied` | `migration_id`, `version`, `tables` (names only) |
| `email_topic.*` | `project_id`, `topic_id`, `key`, `changed` |
| `topic_subscription.*` | `project_id`, `topic_id`, `topic`, `user_id`, `changed_by` |

### Flows

**Create**: shape checks (AC-6 to AC-8); the agent rule (AC-18); take `pg_advisory_xact_lock` on `('webhooks.endpoints', project)`; count (refuse at the limit); make the secret, seal it; insert; write `webhook.created` and its audit row; commit through `ChangeCommitter`; answer with the secret. A dry run runs the same steps (the seal uses a throwaway key and stores nothing), rolls back at the commit, and answers `secret: null`.

**Update**: read `FOR UPDATE`; apply only the sent fields; a field equal to its stored value is not a change; with no change answer the body and write nothing; else write `webhook.updated` with `AuditDiff.Of(before, after)` over `url`, `events`, `description`, `enabled`.

**Rotate**: read `FOR UPDATE`; `previous_secret` ← `secret` (dropping the older one), `previous_secret_expires_at` ← now + grace (with 0, both null), `secret` ← a new sealed secret, `secret_rotated_at` ← now; write `webhook.secret_rotated`.

**Consume** (consumer `webhooks`, types: the deliverable list plus `project.deleted`): for `project.deleted` enqueue `webhooks.forget_project`. For a deliverable event with a `project_id`: build the body once (`EventBodies`), `UseProjectAsync(project)`, read the enabled endpoints with `created_at <= occurred_at` and each one's `pending` count, match patterns in memory, and for each match `INSERT … ON CONFLICT (endpoint_id, event_id) DO NOTHING RETURNING id` (status `pending`, or `failed` `backlog` past AC-27's cap); enqueue `webhooks.deliver` for each inserted `pending` row with dedupe key `webhooks.deliver:<msg id>`. The insert and the enqueue share the consumer's transaction, so they commit together or not at all. One read per project per batch.

**Deliver** (`webhooks.deliver`, payload `message_id` and `project_id`; `MaxAttempts` 5 for infrastructure errors; `Timeout` `Webhooks:Timeout` plus 30 seconds; `MaxConcurrency` 4, half the runner's default `Jobs:Concurrency` of 8, fixed because a job kind's options are code):
1. Transaction A: `HoldAsync` (false: end). Read the message under the wall (gone or not `pending`: end) and its endpoint (gone: end; disabled: mark `canceled` with `endpoint_disabled`, end). Commit, which releases the hold: the project may be deleted during the send, and then step 3 updates no row, which is fine.
2. Open the secrets (a `SecretProtectionException` ends as `failed` `secret_unavailable`). Sign at the send's timestamp. Post through `WebhookSender` with no transaction open.
3. Transaction B: `UPDATE … WHERE id = $1 AND status = 'pending'` with the outcome. Zero rows changes nothing.

### Outbound guard

`OutboundAddressRule(allowRanges)` answers `IsAllowed(IPAddress)` for AC-13. `GuardedConnector.ConnectAsync(context, ct)` is the `SocketsHttpHandler.ConnectCallback`: it takes `context.DnsEndPoint`, uses the literal when the host is an IP, else `IOutboundDns.ResolveAsync(host)`, refuses when the list is empty or any address is denied (throws `OutboundRefusedException`, which the sender maps to `address_not_allowed`, or `dns_failed` for a lookup failure), then tries the checked addresses in order with `Socket.ConnectAsync(IPEndPoint)` (one after another, under the handler's one 5 second connect timeout) and returns a `NetworkStream` that owns the socket. `GetHostAddressesAsync` may read `/etc/hosts` and search domains; that is safe because the check runs on the final addresses. The rule's own address set (interfaces) is read once at startup. `WebhookSender` owns one `HttpClient` over that handler with `UseProxy = false`, `AllowAutoRedirect = false`, `UseCookies = false`, `AutomaticDecompression = None`, `MaxResponseHeadersLength = 64` (KiB), `PooledConnectionIdleTimeout = 0`, `ConnectTimeout` 5 seconds and `SslOptions.EnabledSslProtocols` TLS 1.2 and 1.3; each request is `Version` 1.1 with `RequestVersionExact`, `ConnectionClose = true`, a `ByteArrayContent` body (so `Content-Length`, never chunked) and no `Expect`. It posts with `HttpCompletionOption.ResponseHeadersRead` under a token linked to `Webhooks:Timeout` and disposes the answer unread. It is not made through `IHttpClientFactory`, so no resilience or redirect handler from `ServiceDefaults` touches it; `OutboundGuardAllowListTests` fails when any other file of the Webhooks module makes an `HttpClient` or handler.

### API surface

| Operation | Method and path | Access | Success | Key errors |
|---|---|---|---|---|
| `webhook.create` | `POST /webhooks` | management, developer; agents `webhooks.write` with `admin` | `201` webhook with `secret` | `403` agent, `409` limit, `422` url, `422` pattern |
| `webhook.list` | `GET /webhooks` | management, viewer; agents `webhooks.read`; MCP `list_webhooks` | `Page<Webhook>` | |
| `webhook.get` | `GET /webhooks/{webhook_id}` | management, viewer; agents `webhooks.read` | webhook | `404` |
| `webhook.update` | `PATCH /webhooks/{webhook_id}` | management, developer; agents `webhooks.write` (`admin` for `url`, `events`) | webhook | `403` agent, `404`, `422` |
| `webhook.delete` | `DELETE /webhooks/{webhook_id}` | management, developer; agents `webhooks.write` | `204` | `404` |
| `webhook.rotate_secret` | `POST /webhooks/{webhook_id}/rotate_secret` | management, developer; agents `webhooks.write` with `admin` | `200` webhook with `secret` | `403` agent, `404`, `400` grace |
| `webhook_event_type.list` | `GET /webhooks/event_types` | management, viewer; agents `webhooks.read` | `{data: [...]}` | |

Every one carries `.RequiresProject()`, its role mark and its `.AllowsAgents(...)`; create and rotate carry `.WithSecretResponse()`. Seven operations. The literal route `/webhooks/event_types` wins over `/webhooks/{webhook_id}` in ASP.NET Core routing, and `event_types` is no valid `whk_` ID anyway.

### Error codes

| Code | Status | Title | Hint |
|---|---|---|---|
| `webhook.not_found` | 404 | No such webhook | List the project's webhooks |
| `webhook.limit_reached` | 409 | Too many webhooks | Delete one you no longer use, or raise `Webhooks:MaxPerProject` |
| `webhook.url_invalid` | 422 | That URL cannot take webhooks | Use an absolute `https://` URL with a public host name and no user name, password or fragment |
| `webhook.url_not_allowed` | 422 | That address is not allowed | Webhooks reach only public addresses; an operator can allow a private range with `Webhooks:AllowPrivateRanges` |
| `webhook.event_pattern_invalid` | 422 | That event pattern matches nothing | Use a type or topic such as `db.posts.*` or `user.created`; list the types with `GET /v1/webhooks/event_types` |

`grace_seconds` out of range is the shared validation `400`.

### Events

Payloads in `Orvano.Wire/Events/WebhookEvents.cs`; each writes its audit row with the same action and time. None holds a secret or a body.

| Type | Payload |
|---|---|
| `webhook.created` | `webhook_id`, `url` (query redacted), `events`, `enabled` |
| `webhook.updated` | `webhook_id`, `changed` (the field names) |
| `webhook.deleted` | `webhook_id` |
| `webhook.secret_rotated` | `webhook_id`, `previous_secret_expires_at` |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Create | `id` | `WebhookId.New()` |
| Create | `secret` | 32 bytes from `RandomNumberGenerator`, formatted `whsec_` + base64 |
| Create | the project | `ITenantContext` (`.RequiresProject()`) |
| Create, update | allowed ranges, http | `Webhooks:AllowPrivateRanges`, `Webhooks:AllowHttp` |
| List | `last_delivery` | the newest `webhooks.messages` row of each endpoint (lateral join) |
| Event types | `summary`, `resource` | the event catalog (`EventCatalog`) for each `DeliverableEvents` type |
| Event types | example `topic` | `EventTopic.Of(type, "<resource>")` with the noun in angle brackets, or the type |
| Rotate | grace | `grace_seconds`, else `Webhooks:RotationGrace` |
| Consume | which endpoints | `webhooks.endpoints` of the event's `project_id`, `enabled`, `created_at <= occurred_at`, matched patterns |
| Consume | `body` | `EventBodies` from the recorded event and `Webhooks:MaxBodyBytes` |
| Consume | `msg_` ID | `WebhookMessageId.New()`, kept on the row |
| Deliver | URL, secrets | the endpoint row at send time |
| Deliver | `webhook-timestamp` | `TimeProvider` at send, unix seconds |
| Deliver | `webhook-signature` | `WebhookSigner` over `{msg id}.{timestamp}.{body}` |
| Deliver | `duration_ms` | a `Stopwatch` around the send |
| Trim | the cutoff | now minus `Webhooks:Messages:Retention` |

### Key invariants

- A message row exists only for an endpoint of the event's own project (the consumer reads endpoints under that project's wall and filters by `project_id`; the FK and wall hold the row to it).
- Only `WebhookSender` sends a webhook request, and only through `GuardedConnector`; no connect happens to an address the rule did not allow in that same call.
- The bytes signed are the bytes stored are the bytes sent.
- A secret exists in clear only inside the deliver job's send step and in the create or rotate answer.
- No outside call runs inside an open database transaction.
- An event type outside `DeliverableEvents` never produces a message.

### Security model

- **Who manages**: members developer and up change, viewers read (spec 0011); agents with `webhooks.*`, and only with `admin` to choose where data goes or which data (AC-18); keys and users never. The rule exists because an endpoint receives bypass bodies (every row of a table), which only bypass callers may read.
- **What leaves**: the project's own events of the listed types, as a server key's socket gets them, reviewed field by field in *Deliverable events*. A row or file event carries what the event log holds, which a developer can already read; file columns are IDs, never links.
- **The URL**: configuration, shown to members and agents that may read webhooks; the docs say to keep secrets out of it and trust the signature. Events and audit rows hold it with the query redacted, and logs hold only the host.
- **Where it goes**: only to public addresses that are not the server's own (AC-13, AC-14). Redirects, proxies, second lookups, HTTP/2 and HTTP/3 are closed. Operators may name their own private ranges; startup logs a `Warning` naming each allowed range that covers loopback or link local addresses, and the metadata addresses stay refused whatever the setting. Any port is allowed: the error codes say only that a connect failed, and an operator who allows a private range accepts that members can reach it.
- **Secrets**: sealed per project (spec 0009); shown once; rotated with grace; never logged. A forged delivery needs the secret; a replayed one fails the receiver's 5 minute timestamp check and is a repeat by `webhook-id`.
- **Abuse**: one project cannot slow the instance unbounded: endpoints per project, patterns per endpoint, the pending cap per endpoint (AC-27), the body cap, the timeout, the job kind's concurrency cap and the unread answer bound the cost of each message. Other job kinds keep their own concurrency, so a webhook backlog does not starve email. Per endpoint fairness is feature 63 (see *Handed to later specs*).

### Configuration required

Under `Webhooks:` (`WebhooksOptions`, `ValidateOnStart`):
- `MaxPerProject` (1 to 1,000, default 20)
- `Timeout` (1 to 30 seconds, default 10)
- `MaxBodyBytes` (64 KiB to 1 MiB, default 256 KiB)
- `RotationGrace` (0 to `MaxRotationGrace`, default 24 hours) and `MaxRotationGrace` (up to 7 days, default 7 days)
- `Messages:Retention` (1 to 30 days, default 7)
- `MaxPendingPerEndpoint` (10 to 100,000, default 1,000)
- `AllowHttp` (default false; the AppHost and test hosts that receive on loopback turn it on)
- `AllowPrivateRanges` (one comma separated string of CIDR ranges, default empty; each must parse; the AppHost sets `127.0.0.0/8,::1/128`)

No Compose variable passes them except `ORVANO_WEBHOOKS_ALLOW_PRIVATE_RANGES` (for operators with internal receivers).

### Observability

`Orvano.Webhooks` meter (AC-26). Logs: a failed message at `Information` with its outcome; a refused address at `Warning`; a dead deliver job is the pipeline's own `Error`. No log line carries a URL path or query.

### Docs site

`/docs/webhooks/` (sidebar after Realtime): what a webhook is, create one (console and API), patterns and the type list, the body, the headers, verify (the TypeScript sample with `node:crypto`, which checks the Standard Webhooks test vector when run and in `website/tests/samples.spec.ts`; the `standardwebhooks` package is named in prose only, since every program on a page is a compiled sample and the docs site takes no dependency for it), idempotency, rotation, the blocked addresses and the settings, and that retries and the log come in feature 63.

### Critical test scenarios

- Happy path: a project with a `db.posts.*` endpoint on a loopback receiver (test host allows loopback and http); insert a post; relay, consume, run jobs; the receiver gets one `POST` whose headers are exactly AC-10's, whose signature verifies with the secret from create, and whose body equals realtime's server key body for the same event. Verifies **AC-1**, **AC-9**, **AC-10**, **AC-11**, **AC-12**.
- Idempotency: run the consumer twice over the same events and the job twice for one message: one row, the same `webhook-id` and body. Verifies **AC-9**, **AC-12**.
- Cross project: two projects with the same pattern; an event in A reaches only A's receiver; B's endpoint has no row. An event with no project reaches nobody. Verifies **AC-9**.
- Patterns: type, topic and wildcard matches; `db.row.created` vs `db.posts.created`; `*`; an undeliverable type (`api_key.created`) and a nonsense pattern refused. Verifies **AC-8**, **AC-5**.
- Encodings and names (unit and API): every literal of AC-7 and the AC-13 ranges, NAT64 and mapped forms, `localhost.`, userinfo, fragment, `http` without the setting, numeric last label. Verifies **AC-6**, **AC-7**, **AC-13**.
- Rebinding: a fake `IOutboundDns` answers a public and a private address: refused, nothing sent; a fake answering a name with `127.0.0.1` (allowed) proves the socket goes to the checked address with `Host` the name. Verifies **AC-13**, **AC-14**.
- Redirect: the receiver answers `302` to `http://169.254.169.254/`: `failed` `redirect`, no second request. Verifies **AC-12**, **AC-14**.
- Failures: a `500`, a hang past the timeout, a closed port, a header flood: each final status and code. Verifies **AC-12**, **AC-15**.
- Rotation: rotate with grace: two signatures, both verify with their secret; after expiry (manual clock) one; grace 0 one at once. Verifies **AC-16**, **AC-17**.
- Secret leaks: the secret appears in no event, audit row, list, get or log line recorded by the test host. Verifies **AC-16**, **AC-26**.
- Access matrix: viewer, developer, admin, key, user, agent with and without `admin` on every operation. Verifies **AC-18**.
- Lifecycle: disable then deliver (`canceled`), delete with a pending message (no request), `project.deleted` (rows gone), trim at the boundary, a stale `pending` message marked `internal`. Verifies **AC-20**, **AC-21**, **AC-22**.
- Backlog: an endpoint at its pending cap gets the next message `failed` `backlog` with no job. Verifies **AC-27**.
- Guard extras: an own interface address refused with no allow range covering it, and a metadata address refused even under an allow range that covers it; HTTP/1.1 exact (the receiver sees `HTTP/1.1` and `Connection: close`); a zone ID literal refused. Verifies **AC-13**, **AC-14**, **AC-15**.
- Payload review: each deliverable type's `data` property names equal the review table. Verifies **AC-11**.
- Limit race: two creates at the limit in parallel, one wins. Verifies **AC-3**.
- MCP: `list_webhooks` answers the project's webhooks for an agent, and `tools/list` holds no `create_webhook`. Verifies **AC-19**.
- Console e2e and axe: list, create with the secret shown once, edit, rotate, delete, viewer view, errors, light and dark. Verifies **AC-23**.

### Handed to later specs

- **Feature 63**: retries with backoff for 24 hours on `failed` messages whose outcome is retryable (`DeliveryOutcome.Retryable`), an attempts table keeping request, response (up to a cap) and latency for 7 days, replay (a new try of the same message, same `webhook-id`), send test event, auto disable with the admin email, per endpoint concurrency fairness, the CLI `webhooks replay` and the console delivery log. The message row, its stored body and `DeliveryOutcome` are the seams.
- Unify the address rule with the executor's `DeniedRanges` and Email's `PrivateAddresses`, which misses several ranges (for example `198.18.0.0/15`, NAT64 and 6to4); both live in modules other sessions own.

## Build plan

1. The thread: the module with `webhooks.endpoints` and `webhooks.messages` (baseline, walls), `WebhookId` and `WebhookMessageId`, create and list only, `EventBodies` moved out of Realtime (its tests stay green), the consumer, the deliver job signing with one secret, and `WebhookSender` on the guarded connector; prove a row insert reaches a loopback receiver signed. Satisfies **AC-1**, **AC-9**, **AC-10**, **AC-11**, **AC-12**, **AC-16**.
2. The guard in full: `OutboundAddressRule`, `OutboundUrl`, the literal and name checks at create, the rebinding and redirect behavior, the settings and the startup warning; unit tables. Satisfies **AC-6**, **AC-7**, **AC-13**, **AC-14**, **AC-15**.
3. Patterns and the deliverable list, `webhook_event_type.list`. Satisfies **AC-5**, **AC-8**.
4. Get, update, delete, the limit, rotate with two signatures, the four events and audit rows. Satisfies **AC-2**, **AC-3**, **AC-4**, **AC-17**.
5. Access marks, the agent rule and the MCP tool. Satisfies **AC-18**, **AC-19**.
6. Lifecycle: canceled and dropped messages, the pending cap, `project.deleted`, the trim and the stale sweep, metrics and logs; the outbox exception line. Satisfies **AC-20**, **AC-21**, **AC-22**, **AC-26**, **AC-27**.
7. Contract export, management SDK regeneration, contract cases, pinned counts; `orvano webhooks list`. Satisfies **AC-24** and the contract rule.
8. Console page with its e2e and axe tests. Satisfies **AC-23**.
9. Docs page and sample. Satisfies **AC-25**.

## Consequences

**Positive**:
- One body shape for realtime and webhooks, built by one piece of code.
- The guard closes SSRF at the socket, where encodings, rebinding and redirects cannot get around it, and is reusable for the next outbound feature.
- The message row and stored body give feature 63 retries, replay and the log without another shape.

**Negative / tradeoffs**:
- Stored bodies cost space: up to 256 KiB per message for 7 days. A busy table with several endpoints multiplies it; the trim and the body cap bound it.
- One try per message until feature 63: a receiver that is down loses deliveries for now.
- No ordering promise: messages run as concurrent jobs.
- A slow endpoint can hold delivery slots for up to the timeout each until feature 63 adds per endpoint fairness.
- Deny lists need care: two other copies of the rule exist until the follow up unifies them.

**Neutral**:
- A new module, schema and meter; two ID prefixes.
- Webhook management is `management` only, like room rules: keys and the public SDKs get no webhook methods.

## Follow-up

- [ ] Feature 63 builds on *Handed to later specs*.
- [x] Unify `OutboundAddressRule` with the executor's `DeniedRanges` and Email's `PrivateAddresses`: Email uses the guard since spec 0101, and both lists are `SpecialAddresses` in `Orvano.Wire` since 2026-12-31.
