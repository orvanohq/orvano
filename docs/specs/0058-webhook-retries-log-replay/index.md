# 0058. Webhook retries, log and replay: each endpoint gets one delivery lane that retries failed messages on a 24 hour backoff, keeps every try's request and response for 7 days, replays and test sends on demand, and turns a long failing endpoint off with an email to the instance admins

**Date**: 2026-12-11
**Status**: Accepted

## Summary

Spec 0057 made one try per webhook message. Now a failed try is tried again on a fixed backoff table (10 seconds up to 15 hours apart, 8 tries in at most 24 hours), and every try is kept in a delivery log with its request headers, the answer's status, headers and first 4 KiB of body, and its latency, for 7 days. Members can replay one message, recover every failed message since a time, and send a test event, from the API and the console. An endpoint that has failed without a single success for 5 days turns itself off, and the instance admins get an email. Each endpoint now has its own delivery lane (one sender at a time, holding a short lease), so one slow receiver never takes every delivery slot, and every try, retry or replay goes through the same outbound guard on a fresh connection.

## Requirements

**User stories**:
- As a developer, I want a failed delivery tried again for a day so that a short outage of my receiver loses nothing.
- As a developer, I want to see each delivery's tries, with what was sent, what came back and how long it took, so that I can find out why my receiver refused it.
- As a developer, I want to replay one message, or every failed message since my outage began, so that I can repair the gap once my receiver is fixed.
- As a developer, I want to send a test event so that I can check my receiver and its signature check before real events flow.
- As an instance admin, I want an endpoint that keeps failing to turn itself off and tell me, so that a dead URL does not cost the server work forever and someone knows to fix it.
- As an instance operator, I want retries, replays and logs bounded, so that one project cannot fill the database or use webhooks to hammer an address.

**Acceptance criteria** (the contract, each one checkable on its own):

*Retries*
- **AC-1**: A try whose outcome is retryable (`connect_failed`, `dns_failed`, `timeout`, `tls_failed`, or `http_status`, which is any answer outside `2xx` and `3xx`) leaves the message `retrying` with `next_attempt_at` set by the retry table: after automatic try 1 to 7 wait 10 seconds, 1 minute, 5 minutes, 30 minutes, 2 hours, 6 hours, 15 hours, each times a jitter factor between 0.9 and 1.1, and never later than the message's `created_at` plus 24 hours. Automatic try 8 that fails ends the message `failed`, and so does one that fails once those 24 hours are over, such as the first retry after a server was down for a day (added 2026-12-31). `redirect`, `address_not_allowed` and `secret_unavailable` are not retried: the message ends `failed` at once.
- **AC-2**: Every retry sends the same `webhook-id` and the same body bytes as the first try, with a fresh `webhook-timestamp` and signature from the endpoint's current secrets, to the endpoint's current URL. A `2xx` on any try ends the message `succeeded`.
- **AC-3**: Every try (first, retry, replay, test) opens a new connection through `WebhookSender` and `GuardedConnector`, so the outbound address rule runs again at connect time on every try; a name that resolves to a denied address on a retry is refused (`address_not_allowed`, nothing sent, not retried).

*Delivery lane and fairness*
- **AC-4**: One try per endpoint is in flight at a time across the instance while the lease holds. A `webhooks.deliver` job works for one endpoint: it takes the endpoint's lease (`dispatch_until`, `dispatch_token`), sends that endpoint's due messages one at a time, oldest due first, for at most 50 messages or 60 seconds, then gives the lease back (and queues a follow up job when due work remains). A job that finds the lease held by a live holder ends at once; the holder sees that work, because it checks for due messages under the endpoint's row lock before it gives the lease back, and a job only runs after the transaction that queued it committed. A holder that finds at its record step that its lease was lost (the lease ran out during a slow send) records that try and stops; delivery stays at least once, and the receiver dedupes by `webhook-id`.
- **AC-5**: Due work is never stranded: a lease whose holder died expires after `Webhooks:Timeout` plus 60 seconds, and the schedule `webhooks.dispatch` (every 5 minutes) queues a `webhooks.deliver` job for every endpoint that has a message due for over a minute and no live lease. An open message overdue by more than an hour is ended `failed` `internal` by the hourly trim, unless a try of it is in flight (`sending_until` ahead): that try ends it (added 2026-12-31).

*Delivery log*
- **AC-6**: Each try writes one attempt row: `number` (1 up), `trigger` (`first`, `retry`, `replay`), `started_at`, `duration_ms`, `status` (`succeeded`, `failed`), `response_status`, `error`, the request (`POST`, the URL as the webhook's `url` field shows it but with any query replaced by `?redacted`, and the headers sent, with every signature shown as `v1,[redacted]`), and the response (its headers in order, names lower case, at most 50 headers and 8 KiB, the values of `set-cookie`, `set-cookie2`, `authorization`, `proxy-authorization`, `proxy-authenticate` and `www-authenticate` shown as `[redacted]`; and its body's first 4,096 bytes as UTF-8 text with invalid bytes and NUL shown as U+FFFD; `response_truncated` when more was cut). Before storing, every run matching `v1,` plus 43 base64 characters and `=`, and the endpoint's current and previous secret strings (`whsec_…`), are replaced with `[redacted]` in the kept headers and body, so a receiver that echoes the request leaks nothing. No try writes a secret or a usable signature.
- **AC-7**: When the connected address is allowed only because `Webhooks:AllowPrivateRanges` covers it, the sender keeps the status code and reads neither the response headers into the record nor any of the body (`response_withheld: true`), so an allowed private range never becomes a way to read internal services.
- **AC-8**: A final message (`succeeded`, `failed`, `canceled`) and its attempts are deleted by the hourly trim once its `completed_at` is older than `Webhooks:Messages:Retention` (default 7 days); an open message is never trimmed, and a replay sets `completed_at` again when it ends, so the log of a replay is kept as long as any other. A message holds at most 20 attempts: up to 8 automatic tries and the rest replays.
- **AC-9**: `webhook_message.list` (`GET /v1/webhooks/{webhook_id}/messages`, viewer) pages an endpoint's messages newest first (`created_at`, then `id`, the shared `PageRequest` keyset cursor; the `status` filter is a query parameter and not part of the cursor), optionally filtered by `status`, each with `id`, `webhook_id`, `event_id`, `event_type`, `test`, `status`, `attempt_count`, `next_attempt_at`, `response_status`, `error`, `duration_ms` (the latest try's), `created_at` and `completed_at`. `webhook_message.get` (`GET /v1/webhooks/{webhook_id}/messages/{message_id}`, viewer) adds `body` (the exact JSON sent, as a string) and `attempts` (every attempt row of AC-6, oldest first). An unknown message, or one of another endpoint or project, answers `404` `webhook_message.not_found`.

*Replay, recover, test*
- **AC-10**: `webhook_message.replay` (`POST /v1/webhooks/{webhook_id}/messages/{message_id}/replay`, developer) reopens a final message (`succeeded`, `failed` or `canceled`) as `pending` with its next try a `replay`, due now, `completed_at` cleared and the latest try's `response_status`, `error` and `duration_ms` kept until the new try ends, and answers `200` with the message. A replay is one try: it ends `succeeded` or `failed`, never `retrying`. It answers `409` `webhook_message.not_final` for an open message, `409` `webhook.disabled` when the endpoint is off, `409` `webhook_message.attempt_limit` at 20 attempts, and `409` `webhook.backlog` when the endpoint already holds `Webhooks:MaxPendingPerEndpoint` open messages. It writes `webhook_message.replayed`.
- **AC-11**: `webhook.recover` (`POST /v1/webhooks/{webhook_id}/recover`, developer) takes `since` (required) and `until` (optional, default now; `since` before `until`, else `400`) and reopens, oldest first, up to 1,000 of the endpoint's `failed` and `canceled` messages that are not tests, were made in `[since, until)` and hold fewer than 20 attempts, stopping at the open message cap; it answers `200` `{replayed, skipped}` (`skipped`: matching messages left out by a cap; a dry run answers the counts it would have). The range has no maximum of its own: the 1,000 and the open message cap bound it, and the retention bounds what exists. `409` `webhook.disabled` when the endpoint is off. It writes `webhook.recovered`.
- **AC-12**: `webhook.send_test` (`POST /v1/webhooks/{webhook_id}/send_test`, developer) makes a test message (`test: true`, a new `msg_` ID, `event_type` `webhook.test`, a new `evt_` ID that is in no event log) whose body is `{id, type: "webhook.test", topic: "webhook.test", occurred_at, data: {webhook_id}}`, sent once through the same lane, signer and guard, also when the endpoint is off; it answers `200` with the message. A test is never retried and never changes the endpoint's health (AC-13). More than 10 tests per endpoint in an hour answer `429` `webhook.test_limit_reached` with `Retry-After` the whole seconds until the oldest test of that hour is an hour old (at least 1); the open message cap answers `409` `webhook.backlog`. It writes `webhook.test_sent`.

*Auto disable*
- **AC-13**: Each try of a message that is not a test, that started at or after the endpoint's `health_reset_at`, and whose error is not `secret_unavailable` (an operator problem, not the receiver's), updates the endpoint's health: a success clears `failing_since`; a failure sets it to the try's start when it is empty. When such a message ends `failed` while the endpoint is on and `failing_since` is at least `Webhooks:DisableAfter` (default 5 days) ago, the same transaction turns the endpoint off (`enabled: false`, `disabled_reason: "failing"`, `disabled_at`), cancels its open messages that are not tests and have no try in flight (`canceled`, `endpoint_disabled`; replayed and recovered ones included), writes `webhook.disabled` with its audit row (actor `system`), and queues `webhooks.notify_disabled`.
- **AC-14**: `webhooks.notify_disabled` queues one account email (kind `webhook_disabled`, through `IAccountEmails`) to each of the first 50 admin members (by account ID) of the project's organization, naming the project, the URL with its query redacted, since when it failed, the last error, and a link to the webhook's page in the console built from `Api:PublicUrl` (always set); it sends once per automatic off (`disabled_notified_at`), and not at all when a member turned the endpoint back on first. More than 50 admins is logged.
- **AC-15**: The webhook body (spec 0057, AC-4) adds `disabled_reason` (`null` or `failing`) and `failing_since`, and `last_delivery` (the newest message by `created_at`, tests included) adds `attempt_count` and `next_attempt_at`. A member's `webhook.update` that turns an endpoint on, or changes its `url`, clears `failing_since` and `disabled_reason` and sets `health_reset_at` to now, so earlier tries no longer count; one that turns it off cancels its open messages that are not tests and have no try in flight (`endpoint_disabled`) in the same transaction.

*Access, surfaces, bounds*
- **AC-16**: The five new operations are `management` with `.RequiresProject()`. Reads need viewer, the three actions developer; viewers get `403` `auth.role_required` on an action, keys and users `403` `auth.forbidden`. Agents reach the list with `webhooks.read` and the three actions with `webhooks.write`; `webhook_message.get` needs an agent token that holds `admin` (bodies carry rows past every table rule), else `403` `agent.approval_required`. Each action supports `Idempotency-Key` and `Orvano-Dry-Run` (a dry run checks everything, changes nothing and queues nothing).
- **AC-17**: MCP tools `list_webhook_messages` (on `webhook_message.list`), `replay_webhook_message` and `send_test_webhook` run through the `/v1` pipeline like every tool; there is no tool on `webhook_message.get`.
- **AC-18**: The console's Webhooks page shows, per endpoint, the auto off banner with a turn on button, and opens a deliveries view (`?webhook=`) with a status filter, the paged message list, a message panel (body, every attempt's request, response and latency), Replay, Recover (a since picker) and Send test event (the panel follows the new message until it ends). Viewers see no action controls. Every state passes axe in light and dark and meets WCAG AA.
- **AC-19**: The CLI adds `orvano webhooks messages <webhook_id> [--status <status>] [--json]`, `orvano webhooks replay <webhook_id> <message_id>` and `orvano webhooks test <webhook_id>`.
- **AC-20**: The docs page `/docs/webhooks/` explains the retry table, the log and what it hides, replay (same `webhook-id`, so a receiver that recorded the ID drops it), recover, test events and auto disable, with a TypeScript sample that sends a test event and replays a message through the management SDK, compiled in CI.
- **AC-21**: The meter `Orvano.Webhooks` adds `orvano.webhooks.attempts` (counter by `trigger` and `outcome`) and `orvano.webhooks.disabled` (counter); `orvano.webhooks.messages` counts final outcomes only. No log line holds a URL path or query, a body, a header value, a response or a signature.
- **AC-22**: Recording, updating and trimming `webhooks.messages` and `webhooks.attempts` rows, an endpoint's `failing_since`, its lease and `disabled_notified_at` write no outbox event and no audit row; this is the named exception added to `AGENTS.md`. Every member action (replay, recover, test, and the update rule of AC-15) and every automatic off writes its event.

## Decision

**Chosen option**: Option 1: one delivery lane per endpoint (a job that holds the endpoint's lease and drains its due messages), retries scheduled as rows plus delayed jobs, and an attempts table for the log.

The Webhooks module changes `webhooks.deliver` from one job per message to one job per endpoint that leases the endpoint row, adds `webhooks.attempts`, the retry table, replay, recover, test sends, auto disable with its email, the `webhooks.dispatch` safety sweep, and a deliveries view on the console page; the Email module learns one more account email kind, and Projects lists an organization's admins.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0057, AC-12 and *State transitions* | One try per message; final states never change | Retries (AC-1), `retrying`, replay reopens a final message (AC-10) |
| Spec 0057, AC-15 | The answer's body is not read | Up to 4,096 bytes are read and kept, within `Webhooks:Timeout` (AC-6), unless withheld (AC-7) |
| Spec 0057, *Deliver* flow and `DeliverPayload` | One job per message, payload `message_id`, `project_id` | One job per endpoint, payload `webhook_id`, `project_id`, leasing the endpoint (AC-4) |
| Spec 0057, AC-21 | Trim deletes every message past retention; a `pending` message an hour old is `internal` | Trim deletes final messages only (AC-8); an open message overdue by an hour is `internal` (AC-5) |
| Spec 0057, AC-4 | Webhook body fields | Adds `disabled_reason`, `failing_since`, `last_delivery.attempt_count`, `last_delivery.next_attempt_at` (AC-15) |
| Spec 0024, account emails | Two kinds | Adds `webhook_disabled` (AC-14) |
| Spec 0011, `IMembershipDirectory` | Reads one account's membership | Adds the organization's admin accounts |
| Root `AGENTS.md`, named outbox exceptions | Spec 0057's line | Adds AC-22's line (for `/sync`) |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Webhooks/Delivery/` | `DeliverJob` becomes the endpoint lane (lease, drain, budget); `RetrySchedule` (the table, the window, `WebhookJitter`); `AttemptRecord` and `AttemptStore` (`webhooks.attempts`); `MessageStore` (open states, reopen, pick next due); `LaneStore` (lease take, extend, give back); `DeliveryOutcome.Retryable` per AC-1; `WebhookSender` returns the log record (AC-6, AC-7); `EndpointHealth` (AC-13); `TestMessages` (the test body) |
| `…/Messages/` | `MessageEndpoints` (list, get, replay, recover, send test), `MessageBodies` (the wire shapes), `MessageEvents` (`webhook_message.replayed`, `webhook.recovered`, `webhook.test_sent`) |
| `…/Endpoints/` | `WebhookBodies` and `WebhookStore` (the new fields), `WebhookEndpoints` update rule (AC-15), `webhook.disabled` |
| `…/Cleanup/` | `DispatchSweepJob` (`webhooks.dispatch`), `TrimMessagesJob` (final only, overdue sweep), `NotifyDisabledJob` (`webhooks.notify_disabled`) |
| `…/Persistence/` | `InitialWebhooks` regenerated with the new columns, `webhooks.attempts` and its wall |
| `server/src/Orvano.Infrastructure/Outbound/GuardedConnector.cs` | Records the connected address on the request (`OutboundConnection`, in `HttpRequestMessage.Options`) so the sender can tell a lifted address (AC-7) |
| `server/src/Orvano.Wire/Events/WebhookEvents.cs` | The four new payloads |
| `server/src/Orvano.Contracts/IAccountEmails.cs`, `IMembershipDirectory.cs` | `AccountEmailKind.WebhookDisabled` and its `WebhookNotice`; `ListAdminAccountsAsync` |
| `server/src/Modules/Orvano.Modules.Email/AccountEmails/` | The third kind: check, payload, template, no link currency check |
| `server/src/Modules/Orvano.Modules.Projects/` | `ListAdminAccountsAsync` |
| `cli/Orvano.Cli/Commands/Webhooks/` | `messages`, `replay`, `test` |
| `console/src/webhooks/` | `deliveries-view.tsx`, `message-panel.tsx`, `recover-dialog.tsx`, `disabled-banner.tsx`, queries in `webhooks.ts`, the page switching on `?webhook=` |
| `contract/`, `sdks/ts/management/`, `examples/next` types | Regenerated |
| `website/src/content/docs/docs/webhooks/index.mdx`, `website/samples/typescript/replay-webhook.ts` | The new sections and sample |

### Data model

Schema `webhooks`, baseline `InitialWebhooks` regenerated. Every table keeps `project_id`, the project wall and an index on `project_id`.

**`webhooks.endpoints`** adds:

| Column | Type | Rules |
|---|---|---|
| `disabled_reason` | `text` null | `failing` (check); set only with `enabled = false` |
| `disabled_at` | `timestamptz` null | set with `disabled_reason` |
| `disabled_notified_at` | `timestamptz` null | set by the notify job |
| `failing_since` | `timestamptz` null | AC-13 |
| `health_reset_at` | `timestamptz` not null | set at create, when turned on and when the `url` changes; only tries started at or after it count for health (AC-13) |
| `dispatch_until` | `timestamptz` null | the lane's lease |
| `dispatch_token` | `uuid` null | the lease holder; both or neither with `dispatch_until` (check) |

**`webhooks.messages`** changes:

| Column | Type | Rules |
|---|---|---|
| `status` | `text` not null | `pending`, `retrying`, `succeeded`, `failed`, `canceled` (check) |
| `test` | `boolean` not null | default false |
| `attempt_count` | `integer` not null | default 0, at most 20 (check) |
| `next_attempt_at` | `timestamptz` null | set exactly when open (check) |
| `next_trigger` | `text` null | `first`, `retry`, `replay`; set exactly when open (check) |
| `sending_until` | `timestamptz` null | set by the lane's pick, cleared by its record; a try is in flight while it is in the future, so a turn off leaves that message to its record step |
| `completed_at` | as before | set from `TimeProvider` when the message reaches a final state, cleared by a replay |
| `response_status`, `error`, `duration_ms` | as before | the latest try's |

Indexes: replace the `pending` partial index with `(endpoint_id, next_attempt_at) WHERE status IN ('pending', 'retrying')` (the lane's pick, the cap count, the sweep); keep `(endpoint_id, created_at DESC)`; replace `(created_at)` with `(completed_at) WHERE status IN ('succeeded', 'failed', 'canceled')` for the trim; add `(endpoint_id, created_at) WHERE test` for the test limit.

**`webhooks.attempts`** (new):

| Column | Type | Rules |
|---|---|---|
| `message_id` | `uuid` not null | FK `messages(id) ON DELETE CASCADE`; PK `(message_id, number)` |
| `project_id` | `uuid` not null | the wall |
| `number` | `integer` not null | 1 to 20 |
| `trigger` | `text` not null | `first`, `retry`, `replay` |
| `started_at` | `timestamptz` not null | |
| `duration_ms` | `integer` null | null when no request was made (`secret_unavailable`) |
| `status` | `text` not null | `succeeded`, `failed` |
| `response_status` | `integer` null | |
| `error` | `text` null | one AC-1 or spec 0057 AC-12 code |
| `request_url` | `text` not null | query redacted |
| `request_headers` | `jsonb` not null | `[{name, value}]`, signatures redacted |
| `response_headers` | `jsonb` null | `[{name, value}]`, capped and redacted (AC-6); null when none came or withheld |
| `response_body` | `text` null | at most 4,096 bytes as text |
| `response_truncated` | `boolean` not null | |
| `response_withheld` | `boolean` not null | AC-7 |

**Relationships**: an endpoint has many messages; a message has 0 to 20 attempts. Attempts go with their message (cascade), so the trim and project deletion need no new code.

### State transitions

Message: `pending` (first try due) → `succeeded` | `failed` | `retrying` | `canceled`; `retrying` → `succeeded` | `failed` | `retrying` | `canceled`; `succeeded` | `failed` | `canceled` → `pending` (replay or recover, next trigger `replay`); a `replay` try → `succeeded` | `failed`. A test message: `pending` → `succeeded` | `failed`. `canceled` comes from an endpoint turned off (by a member or AC-13); `failed` `internal` from AC-5.

Endpoint: on ⇄ off by a member (AC-15); on → off with `disabled_reason: failing` by AC-13; a member turning it on, or changing its `url`, clears the reason and `failing_since` and sets `health_reset_at`.

### Flows

**Lane** (`webhooks.deliver`, payload `webhook_id`, `project_id`; `MaxAttempts` 5 for infrastructure errors; `Timeout` 60 seconds plus `Webhooks:Timeout` plus 60 seconds; `MaxConcurrency` 4):
1. Take: transaction, `HoldAsync` (false: end), read the endpoint `FOR UPDATE` (gone: end). A live lease (`dispatch_until > now`): end. Else set `dispatch_until = now + Webhooks:Timeout + 60 s` and a new `dispatch_token`; commit.
2. Pick: transaction, `HoldAsync`, read the endpoint `FOR UPDATE`; a token that is no longer ours: end. When off: first cancel its open messages that are not tests and have no try in flight (`endpoint_disabled`), then pick only test messages. When on: pick from all open messages, tests included. The pick is the first with `next_attempt_at <= now`, by `next_attempt_at`, `created_at`, `id`. None: clear the lease, commit, end. Budget spent (50 sends or 60 seconds): clear the lease, queue a follow up `webhooks.deliver` (now, no dedupe key), commit, end. Else extend the lease, set the message's `sending_until` to the lease's end, commit.
3. Send: no transaction open; open the secrets, sign, send through `WebhookSender` (new connection, guard). It answers the outcome and the log record.
4. Record: transaction, `UseProjectAsync`; read the endpoint `FOR UPDATE`; `UPDATE messages … WHERE id = $1 AND status IN ('pending','retrying') AND attempt_count = $n` (zero rows: nothing more), clearing `sending_until`; insert attempt `n + 1`; set the message's next state by AC-1, AC-10, AC-12; update health and maybe turn off (AC-13); for `retrying`, queue `webhooks.deliver` with `RunAt` the next 10 second boundary at or after `next_attempt_at` and dedupe key `webhooks.deliver:<webhook>:<that boundary in unix seconds>`; commit. When the endpoint's `dispatch_token` is no longer ours (the lease ran out during the send), the try is still recorded, and the job ends instead of going back to 2. Otherwise back to 2.

**Consume** (spec 0057, changed): each inserted message is `pending` with `next_trigger: first`, `next_attempt_at: occurred now`; the cap counts open messages; the consumer queues one `webhooks.deliver` per endpoint that got a message in its batch (now, no dedupe key).

**Replay**: read the endpoint and the message `FOR UPDATE`; check AC-10's rules; set `status: pending`, `next_trigger: replay`, `next_attempt_at: now`, `completed_at: null`; write `webhook_message.replayed`; queue `webhooks.deliver` (now); commit through `ChangeCommitter`. **Recover** does the same in one `UPDATE … WHERE id IN (SELECT … ORDER BY created_at, id LIMIT room)` and writes `webhook.recovered`. **Send test** checks the limit and cap, inserts the test message, writes `webhook.test_sent`, queues the lane.

**Auto off and notify**: inside step 4 when AC-13 fires. `webhooks.notify_disabled` (payload `webhook_id`, `project_id`, `disabled_at`): read the project's organization and name (`IProjectDirectory`), the admin accounts (`IMembershipDirectory.ListAdminAccountsAsync`, at most 50) and their emails (`IAccountDirectory.GetManyAsync`) before any transaction; then a transaction: `HoldAsync`, read the endpoint `FOR UPDATE`; end unless it is still off with `disabled_reason: failing`, the same `disabled_at` and no `disabled_notified_at`; queue one `IAccountEmails` request per admin; set `disabled_notified_at`; commit.

**Sweep** (`webhooks.dispatch`, `*/5 * * * *`): per project under its wall, every endpoint with an open message whose `next_attempt_at < now - 1 minute` and no live lease gets a `webhooks.deliver` (dedupe key `webhooks.deliver:<webhook>:sweep:<now in unix seconds / 300>`, so a sweep job still queued blocks only the same sweep round).

**Trim** (hourly, changed): per project, open messages with `next_attempt_at < now - 1 hour` end `failed` `internal`; then final messages whose `completed_at` is older than retention are deleted in batches.

### Sender and the log record

`WebhookSender.SendAsync` answers `(DeliveryOutcome, AttemptLog)`. Under the one `Webhooks:Timeout` token it sends, takes the headers, then reads the body into a 4,097 byte buffer (the 4,097th byte only proves truncation) and disposes the answer; a timeout while reading the body keeps the status and marks `response_truncated`. Headers are the response's and its content's, in order. `GuardedConnector` stores the `IPAddress` it connected to in `request.Options[OutboundConnection.Key]`; the sender withholds the response (AC-7) when `OutboundAddressRule.Strict.IsAllowed(address)` is false. Redaction (AC-6) runs on the kept text: each `v1,<base64>` the request carried is replaced in headers and body. The record's text is decoded with `UTF8Encoding(false, throwOnInvalidBytes: false)` and every `\u0000` becomes U+FFFD, since Postgres `text` refuses NUL.

### API surface

| Operation | Method and path | Access | Success | Key errors |
|---|---|---|---|---|
| `webhook_message.list` | `GET /webhooks/{webhook_id}/messages` | viewer; agents `webhooks.read`; MCP `list_webhook_messages` | `Page<WebhookMessage>` | `404` webhook, `400` status |
| `webhook_message.get` | `GET /webhooks/{webhook_id}/messages/{message_id}` | viewer; agents `webhooks.read` with `admin` | message with `body`, `attempts` | `404`, `403` agent |
| `webhook_message.replay` | `POST /webhooks/{webhook_id}/messages/{message_id}/replay` | developer; agents `webhooks.write`; MCP `replay_webhook_message` | `200` message | `404`, `409` not final, disabled, attempt limit, backlog |
| `webhook.recover` | `POST /webhooks/{webhook_id}/recover` | developer; agents `webhooks.write` | `200` `{replayed, skipped}` | `404`, `409` disabled, `400` range |
| `webhook.send_test` | `POST /webhooks/{webhook_id}/send_test` | developer; agents `webhooks.write`; MCP `send_test_webhook` | `200` message | `404`, `409` backlog, `429` test limit |

Five operations. `status` on the list is one of the five statuses, else the shared validation `400`. The `429` carries `Retry-After` in seconds until the oldest test of the hour ages out.

### Error codes

| Code | Status | Title | Hint |
|---|---|---|---|
| `webhook_message.not_found` | 404 | No such webhook message | List the webhook's messages; messages older than the retention are gone |
| `webhook_message.not_final` | 409 | That message is still being delivered | Wait until it succeeds or fails, then replay it |
| `webhook_message.attempt_limit` | 409 | That message has been tried too often | A message keeps at most 20 tries; send a test event to check the receiver |
| `webhook.disabled` | 409 | That webhook is turned off | Turn it on first; a test event works while it is off |
| `webhook.backlog` | 409 | That webhook has too many messages waiting | Wait for the waiting messages to finish, or raise `Webhooks:MaxPendingPerEndpoint` |
| `webhook.test_limit_reached` | 429 | Too many test events | A webhook takes 10 test events an hour; try again later |

### Events

Not deliverable (webhook events never are). Each writes its audit row with the same action and time.

| Type | Payload | Actor |
|---|---|---|
| `webhook.disabled` | `webhook_id`, `reason` (`failing`), `failing_since`, `last_error` | `system` |
| `webhook_message.replayed` | `webhook_id`, `message_id` | the caller |
| `webhook.recovered` | `webhook_id`, `since`, `until`, `replayed` | the caller |
| `webhook.test_sent` | `webhook_id`, `message_id` | the caller |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Lane | which endpoint, project | the job payload |
| Lane | lease length | `Webhooks:Timeout` plus 60 seconds |
| Lane | the next message | `webhooks.messages` open and due, by `next_attempt_at`, `created_at`, `id` |
| Record | the try number | the message's `attempt_count` plus 1 |
| Record | the trigger | the message's `next_trigger` |
| Record | next wait | `RetrySchedule.Waits[n - 1]` × `WebhookJitter.Next()` (0.9 to 1.1), clamped to `created_at + 24 h` |
| Record | which tries count as automatic | `next_trigger` is `first` or `retry`; the table index is `attempt_count` (replays only follow a final state, after all automatic tries) |
| Record | `failing_since`, turn off | the endpoint row (`health_reset_at`), `TimeProvider`, `Webhooks:DisableAfter` |
| Record | `completed_at` | `TimeProvider` at the record step |
| Record | request headers | the headers `WebhookSender` set, signature values redacted |
| Record | response, withheld | the answer, capped; `OutboundConnection` address and `OutboundAddressRule.Strict` |
| Record | `request_url` | the endpoint URL at send, query replaced by `?redacted` |
| List | `attempt_count`, `next_attempt_at`, latest try | message columns |
| Get | `body` | `webhooks.messages.body` |
| Get | `attempts` | `webhooks.attempts` by `number` |
| Replay, recover | the cap room | `Webhooks:MaxPendingPerEndpoint` minus the endpoint's open count, read in the same transaction after `FOR UPDATE` on the endpoint |
| Send test | body | `TestMessages.Body(messageId, eventId, webhookId, now)` through `OrvanoJsonContext` |
| Send test | limit | count of the endpoint's test messages with `created_at > now - 1 h` |
| Notify | admins, emails | `IMembershipDirectory.ListAdminAccountsAsync`, `IAccountDirectory.GetManyAsync` |
| Notify | project and organization names | `IProjectDirectory` |
| Notify | the link | `Api:PublicUrl` + `/console/project/webhooks/?project=<prj>&webhook=<whk>` |
| Notify | `ExpiresAt` | now plus 24 hours (SMTP retries stop then) |
| Webhook body | `disabled_reason`, `failing_since` | endpoint columns |

### Key invariants

- At most one live lease per endpoint; only the token holder sends for it.
- A message is open exactly when `next_attempt_at` and `next_trigger` are set (check constraint).
- A try is recorded only against the attempt count it read, so a lost lease that sends twice records once and the receiver dedupes by `webhook-id`.
- The bytes signed are the bytes stored are the bytes sent, on every try.
- No try reuses a connection; every try passes the guard at connect time.
- A test never changes `failing_since` or the endpoint's state.
- No outside call (HTTP, SMTP, directory read) runs inside an open database transaction.
- No stored row holds a secret or a signature.

### Security model

- **Who reads the log**: members viewer and up (they read the same rows in the table editor); agents only with `admin` for bodies, since bodies carry rows past every table rule; the list (no bodies) with `webhooks.read`.
- **Who replays**: developers and agents with `webhooks.write`; replay sends a message the project already made to the URL an admin capable caller set, so it widens nothing. The URL used is the current one; the docs say so.
- **Abuse bounds**: one try at a time per endpoint, at most 20 tries per message, 10 tests an hour, the open message cap, recover at most 1,000 per call, the body cap, the timeout. Retries and replays add no new destination.
- **What the log may hold**: the request without its signature, the answer capped and stripped of cookies and echoed signatures, nothing from an operator allowed private address (AC-7). Response text is shown in the console only as plain text, never as HTML.
- **Email**: goes only to the organization's admins, holds no body, no secret, the URL with its query redacted.

### Configuration required

Under `Webhooks:` (`WebhooksOptions`, `ValidateOnStart`):
- `DisableAfter` (1 day to 30 days, default 5 days).

Fixed in code (a spec change to move): the retry table and window, jitter 0.9 to 1.1, 20 attempts per message, 10 tests an hour, 4,096 body bytes, 50 headers and 8 KiB, the lane budget of 50 sends or 60 seconds, the lease margin of 60 seconds, the sweep every 5 minutes. No new Compose variable.

### Observability

AC-21. A lane logs each try as spec 0057 does (host and outcome); an automatic off logs at `Warning` with the webhook and project IDs; the sweep logs how many lanes it restarted at `Information` when above zero.

### Docs site

`/docs/webhooks/` gains *Retries* (the table and what is retried), *The delivery log* (what is kept, what is redacted, withheld, how long), *Replay and recover* (same `webhook-id`; current URL), *Test events* (the body, no retries, works while off), *When a webhook turns itself off* (the rule, the email, turning it back on, recovering), and a compiled TypeScript sample `replay-webhook.ts` using the management SDK. The "comes in feature 63" sentence goes.

### Critical test scenarios

- Retry then success: a receiver answers `500` twice then `200`; with a manual clock and pinned jitter the tries happen at 0, 10 s, 1 m 10 s; three attempt rows, the same `webhook-id` and body, fresh timestamps, `succeeded`. Verifies **AC-1**, **AC-2**, **AC-6**.
- Exhaustion: a receiver that always fails: 8 tries at the table's times, the last before 24 h, then `failed`; `redirect` and `address_not_allowed` end after one try. Verifies **AC-1**.
- Rebinding on retry: a fake DNS answers public then private: the retry is `address_not_allowed`, nothing sent. Verifies **AC-3**.
- Fairness: a hanging endpoint with 20 messages and a healthy endpoint: the healthy one's message is delivered while the slow lane holds one slot; never two tries in flight for one endpoint (receiver counts concurrent requests). Verifies **AC-4**.
- Dead holder: a lease left by a killed job expires; the sweep restarts the lane; an overdue message is ended `internal` by the trim. Verifies **AC-5**.
- Log content: request headers with a redacted signature, response headers in order with `set-cookie` redacted, a 10 KiB body cut to 4,096 bytes and marked, NUL and invalid UTF-8 replaced, an echoed signature redacted. Verifies **AC-6**.
- Withheld: a receiver on loopback allowed by `AllowPrivateRanges`: status kept, headers and body null, `response_withheld`. Verifies **AC-7**.
- Retention: trim keeps an old open message and deletes an old final one with its attempts. Verifies **AC-8**.
- List and get, paging, the status filter, cross project and other endpoint `404`. Verifies **AC-9**.
- Replay and recover: rules and errors of AC-10 and AC-11, the same `webhook-id`, one try only, `{replayed, skipped}` at the cap, dry run changes nothing. Verifies **AC-10**, **AC-11**, **AC-16**.
- Test: body shape, signature verifies, sent while off, no retry, health untouched, the 11th in an hour is `429` with `Retry-After`. Verifies **AC-12**.
- Auto off: with `DisableAfter` short and a manual clock, a failing endpoint turns off at the first final failure past the mark, cancels its open messages, writes `webhook.disabled` (actor `system`), and the notify job queues one email per admin once; turned back on first, no email. Verifies **AC-13**, **AC-14**, **AC-15**.
- Access matrix for the five operations: viewer, developer, admin, key, user, agent with and without `admin`. Verifies **AC-16**.
- MCP: the three tools work for an agent; no tool on get. Verifies **AC-17**.
- Secret leaks: no attempt row, event, audit row, log line or answer holds the secret or a signature. Verifies **AC-6**, **AC-21**.
- Console e2e and axe: deliveries view, message panel, replay, recover, test following the message, the off banner and turn on, the viewer view, light and dark. Verifies **AC-18**.
- CLI command tests. Verifies **AC-19**.

### Handed to later specs

- Per endpoint concurrency above one (parallel lanes) if a busy receiver needs more than serial delivery.
- A receiver's `Retry-After` and `410 Gone` handling.
- Unify the address rule with the executor's `DeniedRanges` and Email's `PrivateAddresses` (still open from spec 0057).

## Build plan

1. The thread: regenerate `InitialWebhooks` (new columns, `webhooks.attempts`), the lane job with the lease and drain, `RetrySchedule` with `WebhookJitter`, attempt rows with the request headers and the response status, the consumer queuing lanes; prove a receiver that fails twice then answers `200` gets three tries on the table's times with one `webhook-id`. Satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**.
2. The log record in full: response headers and body capture, redaction, `OutboundConnection` and the withheld rule, the trim and overdue rules, the dispatch sweep. Satisfies **AC-5**, **AC-6**, **AC-7**, **AC-8**.
3. Reading the log: `webhook_message.list` and `get`, the webhook body's new fields. Satisfies **AC-9**, **AC-15** (body).
4. Replay, recover and send test with their events, limits, dry runs and the update rule of AC-15. Satisfies **AC-10**, **AC-11**, **AC-12**, **AC-15**.
5. Auto off, `webhook.disabled`, the account email kind, the admin list and the notify job. Satisfies **AC-13**, **AC-14**.
6. Access marks, the agent rule on get, MCP tools, metrics and logs, the outbox exception line. Satisfies **AC-16**, **AC-17**, **AC-21**, **AC-22**.
7. Contract export, SDK regeneration, pinned counts, the CLI commands. Satisfies **AC-19** and the contract rule.
8. Console deliveries view and its e2e and axe tests. Satisfies **AC-18**.
9. Docs sections and the sample. Satisfies **AC-20**.

## Consequences

**Positive**:
- A receiver outage of up to a day loses nothing, and the rest is one recover call away within the retention.
- Members see exactly what was sent and what came back, without the server ever keeping a secret or a usable signature.
- One slow endpoint costs at most one delivery slot, so other projects' webhooks keep flowing.

**Negative / tradeoffs**:
- Delivery per endpoint is serial: a receiver that takes 200 ms gets about 5 messages a second, and a burst over the open message cap still ends in `backlog`.
- The log costs space: up to 20 tries of about 13 KiB each per message for 7 days, on top of the stored body.
- Reading 4 KiB of each answer adds a little time to every try, and the stored text is attacker chosen (rendered only as text).
- The sweep reads every project every 5 minutes, and a dead holder's work waits up to about 6 minutes.

**Neutral**:
- One new table, three job kinds (`webhooks.dispatch`, `webhooks.notify_disabled`, and the reshaped `webhooks.deliver`), one schedule, four events, six error codes, five operations, three MCP tools.

## Follow-up

- [x] Unify `OutboundAddressRule` with the executor's `DeniedRanges` and Email's `PrivateAddresses` (from spec 0057, done 2026-12-31).
- [ ] Parallel lanes per endpoint and `Retry-After` handling, if receivers need them.
