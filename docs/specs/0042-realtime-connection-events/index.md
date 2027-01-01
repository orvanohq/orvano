# 0042. Realtime connection and events: one WebSocket per client, credentials sent as a message, events read from the ordered log and checked per subscriber in memory

**Date**: 2026-12-09
**Status**: Accepted

> Amended 2026-12-10 by [spec 0043](../0043-storage-permissions-signed-urls/index.md): handed row 43 is done. `IBucketReadRules` answers each bucket's stored `read` list (`public` is not part of it), `bucket.updated` is the rules change event, a user or guest may subscribe to `storage.{bucket}` only when that list can let them read some file, and an owner move sends `storage.file.left` (`file_id`, `bucket`, `bucket_id`) to a subscriber who loses the file.

> Amended 2026-12-10 by [spec 0046](../0046-realtime-resume/index.md): handed row 51 is done. `ready`, `event` and `pong` carry a signed `cursor`; the reserved client message `resume` is defined and the server message `resumed` added, so the reserved list is empty. A replay uses the caller and rules of now, not "labels and rules as of each event", and never crosses a rules change, an ending, a signing key revocation or a change to the user's own record. "No resume until feature 51" (AC-20, *Known limits*, the docs page) is replaced by the Resume page.

> Amended 2026-12-10 by [spec 0048](../0048-realtime-sdks/index.md): handed row 52 is done. Both SDKs follow `contract/realtime.yaml` (each checks its lists against it in a drift test), renew `auth` 90 seconds before `expires_at`, reconnect with backoff on `1001`, `1006`, `4008`, `4011` and `4029`, refresh then reconnect on `4001`, and stop on `4004`. "No SDK helper until 52" on the docs page is replaced by links to the two SDK pages.

> Amended 2026-12-31: an event the dispatcher cannot handle (an error while it is read, checked or applied) is logged at `Error` with its type and position, closes its own project's connections with `4011` `realtime.restarting` (fail closed, like a failed rules load), and the dispatcher goes on with the next event; it never ends the dispatcher (**AC-17**).

> Amended 2027-01-01: when the dispatcher takes its place at the head, at startup or after an outage, and a connection has already joined a project, it closes every connection with `4011` `realtime.restarting`, as every other reset does, and every reset also drops the projects' cached rules (**AC-17**).

## Summary

This spec adds realtime: a client opens one WebSocket at `/v1/realtime`, signs in on it with a message, and subscribes to `db.{table}`, `db.{table}.{rowId}`, `storage.{bucket}` and `account`. Each Orvano process follows the ordered event log (spec 0008) with one dispatcher, and checks every event for every subscriber with the same rule evaluator the REST API is proven equal to (spec 0030), in memory, before it sends anything. The same log also tells the dispatcher when a session ends, a key is revoked, a label changes or a table's rules change, so those take effect at the right place in the stream, not at the next reconnect. For building, this means a new `Orvano.Modules.Realtime` module, one anonymous `GET /v1/realtime` route, a small JSON protocol described in a new generated file `contract/realtime.yaml`, one credential check per module that the identify stages and the socket share, and no new table.

## Requirements

**User stories**:
- As an app developer, I want one socket that pushes the rows, files and account changes my user may see, so that my app updates live without polling.
- As an app developer, I want to narrow a table subscription with equality filters (`room_id = 42 AND status = "open"`), so that a chat screen gets only its room.
- As an app user, I want my private rows to never reach another user's socket, and my ended session or blocked account to stop my socket at once, so that live updates are as safe as the REST API.
- As a server developer, I want a server key to subscribe to every change of a table, so that a backend worker can react live.
- As a contributor building presence and broadcast (50), resume (51), the SDK socket clients (52) and the realtime console (53), I want one connection, one protocol catalog, one subscription registry and one dispatcher to extend, so that I add channels and messages without reshaping this one.

**Acceptance criteria**:
- **AC-1**: `GET /v1/realtime?project=<prj_ id>` (`realtime.connect`, `client`, `.AllowAnonymous()`, no scope mark) upgrades to a WebSocket when the request is a WebSocket upgrade offering the subprotocol `orvano.v1`, and the server accepts with exactly `orvano.v1`. A request that is not an upgrade answers `426` `realtime.upgrade_required` (with `Upgrade: websocket`); one that does not offer `orvano.v1` answers `400` `realtime.protocol_unsupported`; a missing or malformed `project` answers `400` `request.validation_failed` or `id.invalid`, an unknown project `404` `project.not_found`; a full instance, project or address answers `429` `realtime.connection_limit` with `Retry-After`. The request runs through the `/v1` pipeline like any anonymous request (the anonymous rate limit counts it) and the pipeline never reads a credential on it: no `Authorization` header, no cookie, no token in the URL or a header is ever used.
- **AC-2**: The first message must be `auth` within `Realtime:AuthTimeout` (default 10 seconds): `{"type":"auth"}` for a guest, or `{"type":"auth","token":"<credential>"}` with an end user access token, a server key (`ork_`) or an agent token (`ora_`). It is checked by the credential check of the module that owns the credential (*Credential checks*), against the connection's project: a token for another project, a CLI login token, a refused, expired or ended credential, a key or agent token without `realtime.read`, or anything other than `auth` first answers an `error` message with the refusal's code (spec 0016's and 0013's codes, or `realtime.auth_required`) and closes with `4001`; a token no module handles answers `auth.token_invalid`. Every refused `auth` closes the socket, so one socket gets one try, and every refused lookup counts on the same `RejectionLimiter` as the REST stage, keyed on the client address. A good one answers `ready` with `caller` (`type` one of `user`, `guest`, `api_key`, `agent`, and `user_id` for a user), `expires_at` (when the credential stops being valid, or `null`) and `limits`.
- **AC-3**: A client subscribes with `{"type":"subscribe","id":"<sub id>","channel":"<channel>","filter":{...}?}` and gets `subscribed` with the same `id`, or an `error` carrying that `id` and one of the protocol codes (*Protocol*). Channels are `db.{table}`, `db.{table}.{rowId}`, `storage.{bucket}` and `account`. `{"type":"unsubscribe","id":"..."}` answers `unsubscribed` with `reason` `requested`; an unknown `id` answers `realtime.subscription_not_found`. A subscription `id` matches `^[A-Za-z0-9_-]{1,64}$` and is unique on its connection (`realtime.subscription_exists`). `presence.{room}` and `broadcast.{room}` answer `realtime.channel_unsupported` until feature 50; any other channel answers `realtime.channel_invalid`. (Amended by [spec 0044](../0044-presence-broadcast/index.md): `presence.{room}` and `broadcast.{room}` are channels, `realtime.channel_unsupported` is retired, and the `presence` and `broadcast` client messages are defined.)
- **AC-4**: `db.{table}` and `db.{table}.{rowId}` (a lowercase UUID) need, for a key or an agent, the scope `database.read` as well (`realtime.channel_forbidden`, the `hint` names the scope). A table that does not exist, or whose read rules are empty while the caller runs under rules (a closed table, spec 0032 AC-25), answers `realtime.channel_not_found`, the same answer for both; a malformed name or row ID answers `realtime.channel_invalid`. Whether a row with that ID exists is never checked or revealed.
- **AC-5**: A `db.{table}` subscription may carry `filter`, a JSON object of 1 to 8 column names to values, all of which must equal the row's value (AND). Allowed columns and values: `text` (a string, compared ordinally), `enum` (a string that is one of the column's values), `integer` (a JSON integer token within 64 bits, no fraction or exponent), `boolean`, `relation`, `file` and `id` (a UUID string, both sides parsed as UUIDs), `owner_id` (a `usr_` ID, both sides parsed as `UserId`), and `null` for a column that is not `required` (matches a JSON `null` or a missing key). An event value that does not parse as the column's type never matches. Anything else (an unknown column, `decimal`, `datetime`, `json`, `created_at`, `updated_at`, a wrong value kind, an enum value not in the column's list, more than 8 keys, an empty object, a filter on any other channel) answers `realtime.filter_invalid` naming the column in `field`. A filter only narrows: it is checked after the permission check, never instead of it.
- **AC-6**: Every `db.row.created`, `db.row.updated` and `db.row.deleted` event reaches a subscription exactly when all hold: same project as the connection, the channel's table (and row ID), the subscriber may read the row (*Permission check*), and the filter matches. Created and updated are tested on the new row, deleted on the old one. Each delivered event is one `event` message per connection listing every matching subscription `id`, in log order.
- **AC-7**: A delivered row event carries `event.id` (`evt_`), `event.type`, `event.topic` (`db.<table>.<verb>`), `event.occurred_at` and `event.data`: created `{table, row}`, updated `{table, row, changed}`, deleted `{table, row: {id}}`. The actor, `old_owner_id` and every value of a deleted row other than `id` are never sent. An event whose message would exceed `Realtime:MaxEventBytes` (default 64 KiB) is sent as `{table, row: {id}}` with `truncated: true`.
- **AC-8**: An update whose `old_owner_id` differs from the new `row.owner_id` (an owner move, which only a bypass caller can make, spec 0032) sends `db.row.left` with `{table, row: {id}}` to each subscription on that table or row that could read the row under its old owner and cannot under its new one, whatever its filter; it is never sent to a subscriber who could read neither.
- **AC-9**: Isolation, end to end over real sockets with real access tokens: in one project, users A and B, table `notes` with read, update and delete `owner` and create `users`. B's `db.notes` subscription receives none of A's events (create, update, delete), with or without a filter, including `{"owner_id": "<A's usr_ ID>"}` and `{"id": "<A's row id>"}` and a `db.notes.<A's row id>` subscription; A receives exactly its own; a guest receives none; a server key with `database.read` receives all. A user of project X never receives an event of project Y, even for a table of the same name.
- **AC-10**: The `account` channel takes no filter and is open only to an end user (`realtime.channel_forbidden` for a guest, a key or an agent). It delivers, for the connection's user only, `user.updated`, `user.email_verified`, `user.password_changed`, `user.identity_linked`, `user.identity_removed`, `user_session.created` and `user_session.ended`, with the event's own payload under `event.data`, except that the two session events never carry another session's ID: their `data` drops `session_id` and adds `current` (true when the event is about the connection's own session), because no `client` endpoint shows a user their other sessions' IDs.
- **AC-11**: The connection stops for good, with an `error` message and a close, at the place in the log of the event that ends it (no event after that place is sent): `user_session.ended` for its session, `user.deleted` for its user, `user.updated` with `blocked` true, `signing_key.revoked` for the key that signed its token (close `4001`, codes `realtime.session_ended` or `realtime.credential_revoked`); `api_key.revoked` for its key and `agent_token.revoked` for its agent token (`4001`, `realtime.credential_revoked`); `project.deleted` for its project (`4004`, `realtime.project_gone`). An `account` subscription receives the `user_session.ended` event before its connection closes.
- **AC-12**: Credentials expire on the socket too: at `expires_at` (for an access token the earliest of its `exp`, its signing key's `retires_at`, its session's `expires_at` and the session's idle limit, `last_refreshed_at` plus `Auth:UserSessions:IdleTimeout`; for a key or agent token its `expires_at`) the connection closes with `4001` `realtime.token_expired`, unless the client sent a new `auth` before it. A new `auth` with a valid credential of the same caller (same user, or same key, or same agent token, same project; a user's new token may name a new session) answers `ready` with the new `expires_at` and keeps every subscription; any other credential, a guest sending a token, or a signed in caller sending `auth` without one answers `realtime.identity_changed` and closes with `4003`. `api_key.rolled` moves the old key's connections' `expires_at` to the event's `expires_at`, and `signing_key.superseded` moves the `expires_at` of connections whose token that key signed to its `retires_at` when that is earlier. Every `Realtime:RecheckInterval` (default 15 minutes, jittered) each signed in connection runs its credential check again: a refusal closes it like AC-11, and a pass may only move `expires_at` earlier (labels keep following the log, AC-13).
- **AC-13**: Labels and rules take effect in log order. With read `label:pro`, user A without `pro` receives no event; after `user.updated` adds `pro`, A receives the events after that place in the log; after it removes `pro`, none again, without reconnecting. After `migration.applied` changes a table's rules, every event after it is checked with rules at least as new as that change (never older; possibly newer by the dispatcher's lag, *Permission check*); a subscription whose table was dropped or renamed away, or became closed to a caller under rules, gets `unsubscribed` with `reason` `realtime.channel_gone`.
- **AC-14**: `storage.{bucket}` (the bucket name of spec 0041) needs, for a key or an agent, `storage.read` too. It delivers `storage.file.created`, `storage.file.updated` and `storage.file.deleted` of that bucket to a subscriber exactly when the subscriber may read the file under the bucket's effective read rules from the Storage module (*Storage channel*): in feature 42 that is bypass callers only, so a bucket answers `realtime.channel_not_found` to a caller under rules, public or private, as the REST API does. Created sends `{file}` and updated `{file, content_replaced}` (never the event's `old_owner_id`); deleted sends only `file_id`, `bucket` and `bucket_id`. `bucket.deleted` ends its subscriptions with `realtime.channel_gone`, and `bucket.updated` takes effect at its place in the log.
- **AC-15**: Fair use: per connection at most `Realtime:MaxSubscriptions` (default 100, `realtime.subscription_limit`), inbound frames of at most `Realtime:MaxMessageBytes` (default 16 KiB; larger closes `1009`), text frames only (binary closes `1003`), at most `Realtime:MaxMessagesPerWindow` (default 100) messages per 10 seconds (more closes `4029` `realtime.rate_limited`). A malformed message answers `realtime.message_invalid` and keeps the connection. `{"type":"ping"}` answers `pong`. Connections count against `Realtime:MaxConnections` (instance, default 10,000) and `MaxConnectionsPerAddress` (default 50, counted on `ITenantContext.ClientIp`, which the `/v1` pipeline takes from `X-Forwarded-For` only through `Api:TrustedProxies`, so behind the shipped Caddy it is the real client) from the upgrade on; a connection that has not finished `auth` also counts against `MaxPendingConnections` (instance, default 1,000), and only a ready one counts against `MaxConnectionsPerProject` (default 5,000), so sockets that never sign in cannot fill a project; signed in connections also against `MaxConnectionsPerCredential` (default 20 per user, key or agent token, `realtime.connection_limit` then close `4029`). WebSocket pings run every `Realtime:KeepAliveInterval` (default 25 seconds) and a peer silent for `KeepAliveTimeout` (default 20 seconds) more is dropped.
- **AC-16**: Backpressure: the dispatcher never waits for a client. Each connection has a send queue of at most `Realtime:SendQueueMessages` (default 1,000) and `SendQueueBytes` (default 4 MiB); a connection whose queue is full closes with `4008` `realtime.too_slow`, and no other connection is delayed. A test with one client that never reads and one that does shows the reader receiving every event while the other is closed.
- **AC-17**: One dispatcher per process follows the log from the head at startup, in position order, through `IEventLog`, and wakes on the `Events` signal or `Events:PollInterval`. It holds no bookmark, so it never holds back `events.trim` and adds no `core.event_cursors` row. A connection receives only events after its join position (the log head read before its credential check, *Connection lifecycle*). When the log has been trimmed past the dispatcher's position, the head is below its position (a restored database), or a read fails for longer than `Realtime:MaxDispatchOutage` (default 30 seconds), it closes every connection with `4011` `realtime.restarting` and starts again at the head. While no connection is open it only follows the head and reads no event. Two processes on one database each deliver to their own connections, with no other shared state.
- **AC-18**: On a clean stop every connection closes with `1001` before the host ends. Nothing realtime does writes a table, an outbox event or an audit row, and no log line or metric holds a token, a filter value, a row value or an event payload. (Amended by [spec 0044](../0044-presence-broadcast/index.md): the module gains its first table, `realtime.room_rules`, written only by the room rule endpoints with their events, and the `realtime_projects` consumer that removes a deleted project's rules; presence and broadcast still write nothing.)
- **AC-19**: `contract/openapi.json` has `realtime.connect` with its query parameter, its `101`, `400`, `404`, `426` and `429` answers, and `x-orvano-websocket: true`; the SDK generator skips operations with that mark (no method), and `generate --check` passes. A new generated file `contract/realtime.yaml` lists the protocol: every client and server message with its JSON Schema, the channels and their grammar, the filter value rules, the protocol error codes and the close codes; `contract export --check` covers it, and a drift test fails when the code and the file disagree. `contract/errors.yaml` gains the `realtime.*` codes.
- **AC-20**: The docs site gains `/docs/realtime/` (connect, `auth` and renewing it, channels, filters, what each event carries, permissions, the close codes, limits, and what is not promised yet: no resume until feature 51, no events for cascaded changes) with a compiled TypeScript sample `realtime-subscribe.ts` that opens the socket with the global `WebSocket`, signs in, subscribes to `db.messages` with a filter and prints events. The meter `Orvano.Realtime` reports the instruments in *Observability*.

## Decision

**Chosen option**: Option 1: one dispatcher per process reading the ordered log, per subscriber checks in memory with the proven evaluator, credentials sent as the first message and checked by each owning module.

A client opens an anonymous WebSocket for one project and signs in with an `auth` message; one dispatcher per process reads `core.events` in order and, for each event, applies credential, label and rule changes to its connections and checks every row or file event per subscriber with `PermissionRules` against the row's `owner_id`, with no SQL per delivery.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`)

Calls made here, each with its runner up:

- **Credentials go in the first message, never in the URL or a header.** Browsers cannot set `Authorization` on a WebSocket; a token in the query string lands in proxy and access logs, and one in `Sec-WebSocket-Protocol` lands in Caddy's JSON access log (which logs request headers and redacts only `Authorization` and cookies). The message path is also the renew path, so one check serves both. Runner up: the bearer in a subprotocol entry, moved into `Authorization` by a stage so the pipeline identifies it, which keeps one identify path but needs a log filter in every proxy.
- **The upgrade route is `.AllowAnonymous()` with the project in the query.** The pipeline then counts and routes it like any anonymous request and never reads a cookie or a token, so cross site WebSocket hijacking has no ambient credential to ride on and no `Origin` check is needed. Runner up: `.AllowsGuests()`, which needs the project as a header a browser cannot send.
- **One credential check per credential kind, shared with its identify stage.** Auth (access tokens), Projects (server keys) and Ai (agent tokens) each move their stage's checks into one method that both the stage and a new `ICredentialCheck` implementation call, so the socket and the REST API cannot disagree. Runner up: send an in process `/v1` request per check, which would spend the caller's rate limit on renewals and rechecks.
- **Checks run in memory with `PermissionRules`, never SQL per delivery.** Row events carry the full row (spec 0032), the rules come from the schema document, and the evaluator is proven equal to the policies by spec 0030's 2,000 case test, so a check costs a few comparisons. Runner up: read each row back under each subscriber's claims, one query per event per subscriber, which does not scale past a few dozen subscribers.
- **Credential, label and rule changes are applied by the dispatcher in log order.** The log already holds `user_session.ended`, `user.updated` (with the labels after), `api_key.revoked`, `agent_token.revoked`, `signing_key.revoked`, `project.deleted` and `migration.applied`; applying them on the same thread that delivers rows means no row after an ending is sent, and labels and rules match the event's place in the log. Runner up: a separate poll of sessions and keys, which leaves a window where a revoked key still receives rows.
- **A join barrier with a buffer**: the handshake reads the log head `H` and puts the connection in the registry as `checking` before it runs the credential check (which reads labels fresh). While a check is in flight the dispatcher appends every control event of the project after `H` to the connection's buffer; when the check ends, the connection applies the buffer over the checked caller in order (replacing labels and ending are both safe to repeat), then publishes its credential keys and goes `ready`. A renew does the same with its own head read. So a change committed before the check is in its answer, and one committed after it reaches the connection either from the buffer or through the index, never neither. Runner up: register after the check, which loses an ending or label change dispatched between the check and the registration.
- **No bookmark.** Realtime is a live view: a consumer with a bookmark would hold back the 24 hour trim for a process with no clients and replay old events at startup. Resume (51) reads the log by position on demand. Runner up: `AddEventConsumer`, which also forces database work into the handler's transaction.
- **The log is the fan out between processes.** Every process reads the same ordered log, so two `orvano` instances need no Valkey and no backplane for events. Runner up: Valkey pub/sub (the design spec's plan), which spec 0001 already left out of v1.
- **A deleted row is sent as its `id` only**, after the read check on the old row. The client needs only the ID to drop it from a list, and nothing a subscriber might not have seen by the time the event arrives is sent. Runner up: the whole old row, which webhooks still get.
- **No actor on realtime events.** It would show other users' `usr_` IDs and key and agent IDs to everyone who can read the row; the row's `owner_id` already says who owns it. Runner up: the envelope's actor, as webhooks get it.
- **Filters are a JSON object with typed values, on exact types only.** `decimal`, `datetime` and `json` have canonical forms that a client's value would rarely match byte for byte, so they are refused rather than silently never matching. Runner up: the Rows API's `col.eq.value` text grammar, which needs the column type to read a value and gains nothing for equality only.
- **A slow client is closed, never waited for or silently dropped events from.** Closing is honest (the client knows to fetch again) and keeps memory bounded. Runner up: drop events for that client, which leaves a stale screen that looks live.
- **Tables and buckets that a rules caller can never read answer `realtime.channel_not_found`**, the same as a missing one, like the Rows API's closed table. A table closed by labels the caller lacks is still accepted, because labels change live. Runner up: accept every name, which lets a guest learn which tables exist by subscribing.
- **The protocol lives in its own generated file, `contract/realtime.yaml`**, not in `openapi.json`, whose readers (the SDK generator among them) refuse free unions. Runner up: messages as OpenAPI component schemas with `oneOf`, which the generator cannot read today.
- **Close codes in the `4000` range carry the reason**, with the error code as the close reason text (at most 123 bytes) after an `error` message with the `hint`. Runner up: one close code for everything, which makes SDK reconnect logic read message text.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Realtime | The client signs in with an `auth` message, not a header; events carry no actor; a deleted row is sent as its ID; several API processes need no Valkey for realtime (each reads the shared log); the console count and inspector come with feature 53 |
| Spec 0001, stack table | Realtime needs no pub/sub in v1 even with several processes |
| Spec 0008, *The log reader* | Realtime is the first outside reader of `IEventLog` and holds no bookmark (handed row done); `IEventLog` gains `ReadWindowAsync(after, upTo, types)` (a position window filtered by type, so events no reader wants are never parsed) and `GetTailAsync` (the lowest position still in the log, for the trim check) |
| Spec 0013, handed row 49 and 50 | Done for 49: `api_key.revoked` closes a key's connections, its `expires_at` closes them on time, and a recheck runs every 15 minutes |
| Spec 0016, `UserTokenIdentifyStage` | Its checks move into one method the stage and `ICredentialCheck` share; behaviour unchanged |
| Spec 0013, `ApiKeyIdentifyStage`; spec 0033, `AgentTokenIdentifyStage` | The same move |
| Spec 0030, handed row "Realtime, functions" | Done for realtime: `PermissionRules.CanRead` with the connection's `PermissionCaller`; the bypass decision moves into one shared `PermissionCaller.For(...)` that `CallerDatabase` and realtime both call |
| Spec 0032, handed row 49 and 50 | Done for 49: `db.row.*` checked with `CanRead` on `row.owner_id`, `old_owner_id` for `db.row.left` |
| Spec 0035, `ISchemaOverview` | `TableSummary` gains `Fields`, one `ColumnSummary(Name, Type, Required, Values)` per column aligned with `Columns`, system columns included with their types (`id`, `owner_id`, `created_at`, `updated_at`); `Values` holds an `enum` column's values, otherwise empty |
| Spec 0041, handed row 49 | Done: `storage.{bucket}` through `IBucketReadRules` |
| Spec 0006, conventions | A second kind of `/v1` route with no JSON answer: `realtime.connect`, marked `x-orvano-websocket` |
| Spec 0015, the SDK generator | Skips an operation marked `x-orvano-websocket` |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Realtime/` | New module: `RealtimeModule.cs` (`AddRealtimeModule`, `MapRealtimeEndpoints`), `RealtimeOptions.cs`, `RealtimeErrors.cs`, `RealtimeMetrics.cs`; `Connect/` (`ConnectEndpoint`, the handshake and limits), `Connections/` (`RealtimeConnection`: its caller, send queue, reader and writer loops, renew, expiry timer; `ConnectionRegistry`), `Protocol/` (message reading and writing, `ProtocolCatalog`), `Channels/` (`ChannelName` parsing, `DbChannel`, `AccountChannel`, `StorageChannel`, `RowFilter`), `Dispatch/` (`RealtimeDispatcher` hosted service, `SubscriptionIndex`, `ControlEvents`, `ProjectRulesCache` for tables and buckets) |
| `server/src/Orvano.Wire/Realtime/` | The message records (client and server), `RealtimeCloseCodes`, `RealtimeChannels` grammar, in `OrvanoJsonContext` |
| `server/src/Orvano.Contracts/ICredentialCheck.cs` | `ICredentialCheck`, `CredentialCheckResult`, `CheckedCredential` |
| `server/src/Orvano.Contracts/IBucketReadRules.cs` | The Storage module's effective read rules per bucket |
| `server/src/Orvano.Contracts/ISchemaOverview.cs` | `TableSummary.Fields`, `ColumnSummary` |
| `server/src/Orvano.Infrastructure/Events/EventLog.cs` | `ReadWindowAsync`, `GetTailAsync` |
| `server/src/Orvano.Infrastructure/Permissions/` | `PermissionCaller.For(...)` (the one bypass decision); `CallerDatabase` uses it |
| `server/src/Orvano.Infrastructure/Api/Contract/` | The `x-orvano-websocket` mark (`.WebSocket()`), the `realtime.yaml` writer and its check in `contract export` |
| `server/src/Modules/Orvano.Modules.Auth/UserSessions/Identify/` | `AccessTokenCheck` (the stage's checks), `UserCredentialCheck : ICredentialCheck` |
| `server/src/Modules/Orvano.Modules.Projects/ApiKeys/Identify/` | `ApiKeyCheck`, `ApiKeyCredentialCheck : ICredentialCheck` |
| `server/src/Modules/Orvano.Modules.Ai/AgentTokens/Identify/` | `AgentTokenCheck`, `AgentCredentialCheck : ICredentialCheck` |
| `server/src/Modules/Orvano.Modules.Database/` | `Fields` in the `ISchemaOverview` answer |
| `server/src/Modules/Orvano.Modules.Storage/` | `IBucketReadRules` implementation (after feature 42 merges) |
| `server/src/Orvano.Host/Program.cs`, `Orvano.Host.csproj`, `Orvano.slnx` | Wires the module; `app.UseWebSockets()` before routing |
| `server/src/Orvano.ServiceDefaults/Extensions.cs` | `Orvano.Realtime` in `OrvanoMeters` |
| `tools/Orvano.SdkGen/` | Accepts and skips `x-orvano-websocket` operations |
| `server/tests/` | `Orvano.UnitTests/Realtime/` (channel names, filters, protocol reading, the per subscriber check), `Orvano.IntegrationTests/Realtime*Tests.cs` with `Support/RealtimeTestSupport.cs` (a socket client, a host with the pipeline and dispatcher on), `CredentialCheckParityTests`, the drift test for `realtime.yaml`, `ContractCases` |
| `contract/`, `sdks/` | Regenerated; `contract/realtime.yaml` is new |
| `website/src/content/docs/docs/realtime/index.mdx`, `website/samples/typescript/realtime-subscribe.ts`, `website/astro.config.mjs`, `website/tests/docs.spec.ts` | The docs page in a new Realtime sidebar group, its sample, the sidebar test |

### Data model

No table, no migration. Everything realtime holds lives in memory of one process and is gone on restart:

| Thing | Holds | Owner |
|---|---|---|
| Connection | a random connection ID (logs only), project, organization, client address, join position, state (`awaiting_auth`, `checking`, `ready`, `closing`), a check in flight flag (set by a renew too) with its buffer of control events (at most 1,000; more closes `4011`), the caller (below), subscriptions, send queue, inbound message window | `ConnectionRegistry` |
| Caller | kind (`user`, `guest`, `api_key`, `agent`), the credential text (for renew and recheck; never logged), `UserId`, `UserSessionId`, signing key ID, `ApiKeyId` or `AgentTokenId`, scopes, `admin`, labels, `expires_at`, and its `PermissionCaller` | the connection |
| Subscription | `id`, channel kind and target (table, row ID, bucket), parsed filter | the connection |
| Project entry | the project's connections, the subscription index (channel key `db:<table>`, `db:<table>:<row id>`, `storage:<bucket>`, `account:<user id>` to subscriptions), the credential index (session, user, key, agent token, signing key to connections), the connections with a check in flight, and the epoch (a counter the dispatcher raises on every `migration.applied` and `bucket.*` event of the project); one lock per project entry, indexes swapped whole on change (copy on write), so the dispatcher reads a snapshot | `ConnectionRegistry`, one structure keyed by project |
| Rules cache | per project: the epoch it was read at, schema version, each table's parsed `PermissionRules` and `Fields`, and each bucket's parsed read rules, all read at that one epoch; dropped on `project.deleted` and when the project's last connection closes | `ProjectRulesCache` (in code, `ProjectRules` on the project entry) |

### Protocol

JSON text frames, UTF-8, one message per frame, each an object with `type`. Unknown fields are ignored; unknown `type` values answer `realtime.message_invalid`. Times are UTC RFC 3339 like the REST API. Field names are `snake_case`.

**Client messages**

| `type` | Fields | Answer |
|---|---|---|
| `auth` | `token` (string, optional) | `ready`, or `error` and a close |
| `subscribe` | `id`, `channel`, `filter` (object, optional) | `subscribed` or `error` with `id` |
| `unsubscribe` | `id` | `unsubscribed` (`reason` `requested`) or `error` with `id` |
| `ping` | none | `pong` |

**Server messages**

| `type` | Fields |
|---|---|
| `ready` | `caller` (`type`, `user_id` or `null`), `expires_at` (or `null`), `limits` (`max_subscriptions`, `max_message_bytes`, `max_messages_per_window`, `window_seconds`; [spec 0044](../0044-presence-broadcast/index.md) adds `max_presence_state_bytes`, `max_broadcast_bytes`, `max_room_sends_per_window`) |
| `subscribed` | `id`, `channel` |
| `unsubscribed` | `id`, `reason` (`requested`, `realtime.channel_gone`; [spec 0044](../0044-presence-broadcast/index.md) adds `realtime.channel_forbidden`) |
| `event` | `subscriptions` (array of `id`), `event` (`id`, `type`, `topic`, `occurred_at`, `data`, `truncated` only when true) |
| `error` | `code`, `message`, `hint` (or `null`), `id` (the subscription or `null`), `field` (or `null`) |
| `pong` | none |

Reserved for later features, answered `realtime.message_invalid` now: client `presence`, `broadcast`, `resume`; server `presence`, `broadcast`.

**Channels**

| Channel | Grammar | Who | Filter |
|---|---|---|---|
| `db.{table}` | table `^[a-z][a-z0-9_]{0,62}$` | anyone; keys and agents with `database.read` | optional |
| `db.{table}.{row_id}` | row ID a lowercase UUID | the same | none |
| `storage.{bucket}` | spec 0041's bucket grammar `^[a-z0-9][a-z0-9_-]{0,62}$` | anyone; keys and agents with `storage.read` | none |
| `account` | literal | end users only | none |
| `presence.{room}`, `broadcast.{room}` | reserved | feature 50 | |

**Protocol error codes** (sent in `error` messages; registered as `ErrorDefinition`s so `errors.yaml` lists them, with the HTTP status the nearest REST answer would have):

| Code | When |
|---|---|
| `realtime.auth_required` | Anything but `auth` first, or no `auth` within `AuthTimeout` (then close `4001`) |
| `realtime.message_invalid` | Not JSON, not an object, unknown `type`, a field of the wrong kind, a reserved message |
| `realtime.channel_invalid` | A channel that breaks the grammar or names no known kind |
| `realtime.channel_unsupported` | `presence.*` or `broadcast.*` before feature 50 (retired by [spec 0044](../0044-presence-broadcast/index.md)) |
| `realtime.channel_not_found` | A missing or closed table, a missing bucket or one closed to the caller |
| `realtime.channel_forbidden` | `account` for a non user; a key or agent without the channel's scope |
| `realtime.filter_invalid` | AC-5 |
| `realtime.subscription_exists`, `realtime.subscription_not_found`, `realtime.subscription_limit` | AC-3, AC-15 |
| `realtime.identity_changed` | AC-12 (then close `4003`) |
| `realtime.session_ended`, `realtime.credential_revoked`, `realtime.token_expired` | AC-11, AC-12 (then close `4001`) |
| `realtime.project_gone` | AC-11 (then close `4004`) |
| `realtime.too_slow` | AC-16 (close `4008`, no message: the queue is full) |
| `realtime.rate_limited` | AC-15 (then close `4029`) |
| `realtime.restarting` | AC-17 (then close `4011`) |
| HTTP only: `realtime.upgrade_required` (426), `realtime.protocol_unsupported` (400), `realtime.connection_limit` (429) | AC-1 |

A refused `auth` sends the owning module's code (`auth.token_invalid`, `auth.token_expired`, `auth.session_ended`, `auth.api_key_revoked`, `auth.agent_token_revoked`, `auth.scope_required`, `project.mismatch` and so on), so a client reads one set of credential codes for REST and the socket.

**Close codes**

| Code | Meaning | Client should |
|---|---|---|
| `1001` | Server stopping | reconnect with backoff |
| `1003`, `1009` | Binary frame, frame too big | fix the client |
| `4001` | Credential refused, expired, revoked or session ended | sign in or refresh, then reconnect |
| `4003` | Identity changed on renew | reconnect with the new credential |
| `4004` | Project gone | stop |
| `4008` | Too slow | reconnect, then resume with the last cursor (spec 0046); fetch again only when the resume is refused |
| `4011` | Server restarted its stream | as `4008` |
| `4029` | Rate or connection limit | reconnect after a backoff |

### Connection lifecycle

1. **Upgrade** (`ConnectEndpoint`): not a WebSocket request: `426`. No `orvano.v1` offered: `400`. Parse `project` (a missing value `request.validation_failed` entry `required` on `project`, a bad one `id.invalid` or `id.wrong_type`), `IProjectDirectory.FindAsync` (`404` `project.not_found`). Reserve a slot against the instance, pending and address caps (`429` with `Retry-After: 5`). Accept with subprotocol `orvano.v1`, `KeepAliveInterval` and `KeepAliveTimeout`. The handler keeps running for the socket's life, after the `101` no `/v1` stage writes to the response, and the connection owns no scoped service except what it resolves per check.
2. **Await auth**: a timer of `AuthTimeout`. The first frame must be `auth`.
3. **Join barrier** on `auth`: under the project entry's lock, add the connection to the project's connections as `checking` with its check in flight flag set, then read the log head `H` (`IEventLog.GetHeadAsync`) as its join position (joining first is stricter than reading first: no control event after `H` can slip past the buffer; from here the dispatcher buffers its project's control events after `H`, *Dispatcher*). With a token, pick the `ICredentialCheck` whose `Owns(token)` is true (none: `auth.token_invalid`) and call `CheckAsync(token, project, clientIp)`; a refusal sends its code and closes `4001`. Check the caller kind may connect (a key or agent needs `realtime.read`: `auth.scope_required`). Reserve the per credential and per project slots. Then, under the lock: set the caller, apply the buffer in order (an ending closes it as AC-11, `user.updated` replaces labels, `api_key.rolled` and `signing_key.superseded` move `expires_at`), publish its credential keys, clear the flag, set `ready`. Arm the expiry timer at `expires_at`. Send `ready`.
4. **Ready**: the reader loop handles `subscribe`, `unsubscribe`, `auth` (renew), `ping`; the writer loop drains the send queue. A subscribe reads the project entry's epoch `E`, then validates the channel and filter against a fresh read of the project's tables (`ISchemaOverview`) or buckets (`IBucketReadRules`); then, under the lock, it joins the index only if the epoch is still `E`, otherwise it reads again (at most three times, then `realtime.restarting` on that subscription's `error`). Its first events are those the dispatcher handles after the swap. When the project's rules cache is empty, the subscribe's read seeds it under the same epoch rule.
5. **Renew** (`auth` while ready): read the head `H2`, set the check in flight flag (the dispatcher now applies control events to the current caller as usual and also buffers those after `H2`), check the new token as in step 3. Same caller (AC-12): under the lock, replace the credential text, session, signing key and `expires_at`, apply the buffer to the new credential (so the new session's ending is never missed), swap its credential keys, clear the flag, rearm the timer, send `ready`. Otherwise `realtime.identity_changed`, close `4003`. A refused renew closes `4001` with its code.
6. **Recheck**: every `RecheckInterval` with up to 20% random jitter, the connection runs its check again off the dispatcher; a refusal closes as AC-11. A pass only moves `expires_at` earlier; it never replaces labels, which follow the log. For an agent token the check reads its issuer's membership, so an issuer demoted below `viewer` or removed is caught here even before the Ai module's revoke job writes `agent_token.revoked` (spec 0033 ends an issuer's tokens through a consumer and a job, seconds after the cause).
7. **Close**: any close removes the connection from the project entry, frees its slots, cancels its timers, drops its queue and records the close code metric; the last connection of a project drops its rules caches.

### Credential checks

`ICredentialCheck` (Contracts), one implementation per credential kind, each registered by its module:

```csharp
public interface ICredentialCheck
{
    bool Owns(string credential);    // ork_ Projects, ora_ Ai, a three part JWT Auth; orl_ none
    Task<CredentialCheckResult> CheckAsync(string credential, ProjectId projectId, IPAddress? clientIp, CancellationToken cancellationToken);
}

public sealed record CredentialCheckResult(CheckedCredential? Credential, string? RefusalCode, string? RefusalDetail, TimeSpan? RetryAfter);

public sealed record CheckedCredential(
    Actor Actor, OrganizationId OrganizationId, ProjectId ProjectId,
    UserId? UserId, UserSessionId? SessionId, string? SigningKeyId,
    IReadOnlyList<string> Labels, IReadOnlyList<string> Scopes, bool Admin,
    DateTimeOffset? ExpiresAt);
```

- Each module moves the checks its identify stage runs today into one internal method (`AccessTokenCheck`, `ApiKeyCheck`, `AgentTokenCheck`) that returns the caller or a refusal, and both the stage and its `ICredentialCheck` call it, with the same rejection limiter (`RejectionLimiter.UserTokens`, `ApiKeys`, `AgentTokens`) keyed on the client address. The stage keeps its own outputs (`RejectedCredential`, `TenantContextHolder`, `CallerScopes`, `EndUserClaims`); nothing it answers changes.
- A credential of another project is refused with `project.mismatch` (keys, agents) or `auth.token_invalid` (an access token, whose project is in its claims). An agent token's issuer must still hold at least `viewer`; a dry run only agent may connect (realtime changes nothing).
- `ExpiresAt` is: for an access token the earliest of its `exp`, the signing key's `retires_at` when set, the session's `expires_at` and `last_refreshed_at` plus `Auth:UserSessions:IdleTimeout` (the same values `UserSession.IsExpired` reads), because a session that runs out writes no event; for a key and an agent token their `expires_at`.
- `Scopes` is the credential's full scope list; `PermissionCaller.For` reads `admin` from it, as `CallerDatabase` does.
- `CredentialCheckParityTests` runs each refusal case (malformed, bad signature, expired, unknown or retired signing key, ended session, blocked user, deleted user, revoked or expired key, revoked or expired agent token, another project) through a `/v1` request and through `ICredentialCheck`, and both refuse with the same code. An `orl_` token is the one exception: no check owns it, so the socket answers `auth.token_invalid`, while REST accepts the token and refuses the `client` route with `auth.forbidden`; the handshake tests pin the socket's answer.

### Permission check

For a connection, `PermissionCaller.For(actorType, userId, labels, scopes)` in `Orvano.Infrastructure/Permissions/` gives the caller, the same call `CallerDatabase` makes: a user `(User, uid, labels, false)`, a guest `(Guest, null, [], false)`, an agent without `admin` `(Agent, null, [], false)`, an agent with `admin` and a key `bypass`. The dispatcher keeps it current: `user.updated` replaces the labels with the event's `labels`.

For one row event and one subscription (`DbChannel.Accepts`):
1. The event's project (the envelope's `project_id`, for every event kind) is the connection's, its position is above the join position, its `resource` is the subscription's table, and for a row channel `row.id` is the row ID.
2. Rules: bypass passes; otherwise the project's cached `PermissionRules` for the table (no entry or no table: refuse) and `CanRead(caller, owner)` where `owner` is the row's `owner_id` parsed as a `UserId` (JSON `null` or missing: `null`; anything that does not parse: refuse, never throw). Created and updated use the new row, deleted the old.
3. Filter: every key equals (AC-5), on the same row as step 2.
4. Updated and refused at step 2: when `old_owner_id` differs from the new owner and `CanRead(caller, old owner)` passes, send `db.row.left` (filter not applied). Only a rule that names `owner` can tell the two owners apart, so a subscriber reading through labels, `users` or `any` gets the plain `db.row.updated`.

A table's `Read` list from `ISchemaOverview` is parsed with `PermissionRules`; a list that fails to parse makes the table closed to rules callers (fail closed), and the failure is logged at `Error` once per load.

`ProjectRulesCache` holds one entry per project with open connections: the epoch it was read at, the schema version, each table's parsed rules and `Fields`, and each bucket's parsed read rules (*Storage channel*). A subscribe's fresh read seeds an empty entry when the epoch has not moved since the read began. The dispatcher drops the entry on that project's `migration.applied` or any `bucket.*` event and loads it again on the dispatcher before the next event of that project that needs it, with `Realtime:RulesLoadTimeout` (default 2 seconds); a failed or timed out load closes that project's connections with `4011` `realtime.restarting` (fail closed: no event is ever checked against missing rules), and a load that finds the project gone treats it as `project.deleted`. Loads happen at most once per project per migration, so one project's migration delays the other projects by at most that timeout. From 2027-01-01 a table, row or storage subscribe, and each such entry of a resume (spec 0046), waits at most `Realtime:RulesLoadTimeout` for its own read too, then answers `realtime.restarting` for that `id`, and the connection goes on.

**Rules freshness, accepted**: a reloaded entry holds the rules committed when it is read, which are at least as new as the `migration.applied` that dropped the old entry and at most the dispatcher's lag newer. So rules are never older than an event's place in the log, but an event inside that lag can be checked with a later change: if rules are loosened and then tightened again within the lag (normally under a second), a row event from before the loosening can reach a subscriber the loosened rules allowed. That subscriber could have read the same row over REST in that window. Making rules exact per position would need the schema document per version, which this spec does not take on; feature 51's replay inherits the same rule. Labels read at the first `auth` share this window: the credential check reads them after `H`, so a label change whose `user.updated` the dispatcher has not reached yet already applies to the events between `H` and that change. A renew keeps the labels the log gave the connection, never the check's.

### Dispatcher

`RealtimeDispatcher` (`BackgroundService`, registered by the module and left out of test hosts unless asked, like `PipelineHost`) waits for `DatabaseReadiness`, sets its position to the head, then loops:

1. Read the head `H` (`GetHeadAsync`). `H` below the position: reset (AC-17). No connection open: set the position to `H`, wait, loop. Otherwise `ReadWindowAsync(position, min(H, position + Realtime:DispatchBatchSize), types)` (default 500) with only the types below, so no other payload is parsed; every few rounds and after a quiet spell, `GetTailAsync` above `position + 1` means the log was trimmed past it: reset. Nothing new: `WaitForNewAsync(Events:PollInterval)`. A read failure: log `Warning`, wait the poll interval, and reset when failures last longer than `MaxDispatchOutage`. After the window the position is its upper end, whatever the window held.
2. For each event in order, with the project entry's snapshot read once per event:
   - **Control events** (by type, for connections of the event's project with join position below the event's, found through the credential index, plus every connection of the project with a check in flight, whose buffer gets the event under the project lock): `user_session.ended` (session), `user.deleted`, `user.updated` (labels, or `blocked`), `signing_key.revoked`, `signing_key.superseded` (earlier `expires_at` for tokens it signed), `api_key.revoked`, `api_key.rolled` (old key's `expires_at`), `agent_token.revoked`, `project.deleted` (close, then drop the project's caches), `migration.applied` (raise the epoch, drop the rules entry, load it again, then end gone subscriptions), `bucket.created`, `bucket.updated`, `bucket.deleted` (raise the epoch, drop the bucket entry; `bucket.deleted` ends its subscriptions). An `account` subscriber of the ended session's user gets its event first.
   - **Row and file events** (`db.row.*`, `storage.file.*`): find the candidate subscriptions in the index by channel key (at most the project's connections times their subscriptions on that key), check each (*Permission check*), group the accepted ones by connection, serialize the event body once (and the short form once, when needed), and `TryWrite` one frame per connection to its queue. A full queue closes that connection (AC-16) after the event loop.
   - **Account events**: the `account:<user id>` key, for the allowed types (AC-10).
3. `DispatchOnceAsync` runs one round, for tests.

The dispatcher never awaits a socket. It awaits the database only for the log reads and the bounded rules loads above. Control events keep their log order with row events: processing an ending before an earlier row event would only drop an event, but processing a label grant early would leak one, so nothing is reordered. The cost per row event is bounded by the candidate count (`MaxConnectionsPerProject` times the subscriptions on one channel key) at a few comparisons each; `orvano.realtime.dispatch.duration` shows it, and dispatching per project on several threads is left to a later scale feature.

### Storage channel

The Storage module (spec 0041) implements `IBucketReadRules` (Contracts): `GetAsync(ProjectId, CancellationToken)` answers each bucket's name, ID and its effective read principals as strings. In feature 42 every bucket answers `[]` (only bypass callers read files); feature 43 folds bucket rules and `public` into the same answer. Bucket rules share the `ProjectRulesCache` entry with the table rules: a subscribe reads both at one epoch, and any `bucket.*` event of that project (and the rules event 43 adds) raises the epoch, drops the entry and loads both again on the dispatcher with the same timeout and the same fail closed rule. `bucket.deleted` first ends the subscriptions to that bucket name whose join position is below it, so a bucket made again under the same name needs a new subscribe. The `bucket.*` payloads are those of spec 0041 as merged; step 7 checks them against the merged code before wiring. A file event is accepted for a subscription when: same project, join position below, `resource` is the bucket, and bypass or `PermissionRules.Of(read).CanRead(caller, owner_id)`. Subscribing to a bucket a rules caller cannot read answers `realtime.channel_not_found`, the same answer as a missing bucket.

### API surface

| Name | Method and path | Surface and marks | Inputs | Answers |
|---|---|---|---|---|
| `realtime.connect` | `GET /v1/realtime` | `client`, `.AllowAnonymous()`, `.WebSocket()` | query `project` (a `prj_` ID, required); headers `Upgrade`, `Sec-WebSocket-Protocol: orvano.v1` | `101`; `400` (`realtime.protocol_unsupported`, `request.validation_failed`, `id.invalid`), `404` `project.not_found`, `426` `realtime.upgrade_required`, `429` (`realtime.connection_limit`, `rate_limit.exceeded`) |

The rest of the surface is the protocol above, exported to `contract/realtime.yaml`:

```yaml
protocol: orvano.v1
endpoint: realtime.connect
client_messages: { auth: {schema}, subscribe: {...}, unsubscribe: {...}, ping: {...} }
server_messages: { ready: {...}, subscribed: {...}, unsubscribed: {...}, event: {...}, error: {...}, pong: {...} }
channels: [ { pattern: "db.{table}", ... }, ... ]
filter_types: { text: string, enum: string, integer: integer, boolean: boolean, relation: uuid, file: uuid, id: uuid, owner_id: user_id }
errors: [ realtime.auth_required, ... ]
close_codes: { 4001: ..., ... }
```

Schemas come from the Wire records through the same JSON Schema export `events.yaml` uses. The exact layout is `/develop`'s call, as long as every message, channel, filter type, error code and close code above is in it and the drift test holds.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Upgrade | Project | The `project` query parameter, resolved by `IProjectDirectory.FindAsync` |
| Upgrade | Address for the per address cap | `ITenantContext.ClientIp`: the peer address, or `X-Forwarded-For` when the peer is in `Api:TrustedProxies` (spec 0006; Caddy sets it) |
| Auth | Caller kind, user, session, signing key, scopes, `admin`, labels, `expires_at` | `ICredentialCheck.CheckAsync` of the module that `Owns` the token; `expires_at` as *Credential checks* says |
| Auth | Join position | `IEventLog.GetHeadAsync`, read before the check |
| Auth | Bypass or rules | `PermissionCaller.For` (the same rule `CallerDatabase` uses) |
| Subscribe | Table exists, closed, column types, `required`, enum values | `ISchemaOverview.GetAsync` (`Read` parsed with `PermissionRules`, and `Fields`) |
| Subscribe | Whether a rules change passed during the read | The project entry's epoch, before and after |
| Subscribe | Bucket exists, closed | `IBucketReadRules.GetAsync` |
| Deliver | Event fields | The log row (`RecordedEvent`): `id`, `type`, `resource`, `project_id` (the project of every event, control events included; `migration.applied` has none in its payload), `occurred_at`, `payload` |
| Deliver | `current` on account session events | The event's `session_id` equal to the connection's session |
| Deliver | `topic` | `EventTopic.Of(type, resource)` |
| Deliver | Row owner | `payload.row.owner_id` (`usr_` or `null`); old owner `payload.old_owner_id` |
| Deliver | Table rules | `ProjectRulesCache`, loaded from `ISchemaOverview` |
| Deliver | File owner, bucket | `payload.owner_id`, the event's `resource` |
| Deliver | Bucket rules | `ProjectRulesCache`, loaded from `IBucketReadRules` with the tables |
| Deliver | Labels after a change | `user.updated` payload `labels` |
| Expiry | New `expires_at` after a roll | `api_key.rolled` payload `expires_at`; `signing_key.superseded` payload `retires_at` |
| Limits | Every cap and interval | `RealtimeOptions` (*Configuration*) |

### Key invariants

- No event reaches a connection unless its project is the connection's and the check of that event against that subscription passed at dispatch time.
- No event at or after the place in the log of an event that ends a connection is ever sent on it.
- A subscription's filter never adds an event the permission check refused.
- Labels used for an event are exactly those at that event's place in the log; rules are never older than it (*Rules freshness, accepted*).
- Every control event after a connection's join position reaches it, through the credential index or its buffer, whatever the timing of its check.
- Nothing is delivered against rules that failed to load or parse.
- Realtime runs no tenant SQL, writes no row, event or audit row, and holds no credential outside process memory.
- One credential check per credential kind serves both the REST pipeline and the socket.

### Security model

- **Who may connect**: anyone for a project they name (as a guest), end users, server keys and agent tokens with `realtime.read`. Console sessions and CLI tokens cannot (they act on `management` endpoints only).
- **Who sees what**: bypass callers (keys, agents with `admin`) see every row and file event of channels they may subscribe to; end users see rows the table's read rule allows them; guests and agents without `admin` see what `any` and `guests` allow. Files follow `IBucketReadRules` (bypass only until feature 43).
- **No ambient credential**: the upgrade reads no cookie and no header credential, so a hostile page can only open a guest connection, which any page can do. Hence no `Origin` check.
- **Existence**: a missing table or bucket and one whose read rules are empty for a rules caller answer alike; a table readable only through a label the caller lacks is accepted (as the Rows API answers it with an empty list); a row ID is never checked.
- **Revocation**: ends, revocations, blocks, deletions and signing key revocations act at their place in the log (about a second after commit on one process, at most `Events:PollInterval` later on another); expiries, session timeouts included, act on a timer; the bound while the log cannot be read is `MaxDispatchOutage`, after which every connection closes; the 15 minute recheck is a backstop for causes with no event (an agent issuer's demotion before its revoke job runs), not the main bound.
- **Before `auth`**: a socket that has not signed in counts against the instance pending cap and its address, not its project, sees nothing, and lives at most `AuthTimeout`; one refused `auth` closes it.
- **Data minimization**: no actor, no `old_owner_id`, no deleted row values; payloads are only rows and file metadata the subscriber may read.
- **Known limits, documented**: cascaded deletes and nulls write no events (spec 0032), so subscribers miss them; a reconnect may miss events until feature 51; a label or rule change does not retract events already sent; an `id` filter on a table a user can read reveals nothing beyond the Rows API.

### Configuration required

`Realtime:` (`RealtimeOptions`, `ValidateOnStart`, ranges in brackets): `AuthTimeout` (10 s, [1 s, 60 s]), `MaxConnections` (10,000, [1, 1,000,000]), `MaxPendingConnections` (1,000, [1, MaxConnections]), `MaxConnectionsPerProject` (5,000, [1, MaxConnections]), `MaxConnectionsPerAddress` (50, [1, 100,000]), `MaxConnectionsPerCredential` (20, [1, 10,000]), `MaxSubscriptions` (100, [1, 1,000]), `MaxMessageBytes` (16 KiB, [1 KiB, 1 MiB]), `MaxMessagesPerWindow` (100 per 10 s, [10, 10,000]), `MaxEventBytes` (64 KiB, [4 KiB, 1 MiB]), `SendQueueMessages` (1,000, [10, 100,000]), `SendQueueBytes` (4 MiB, [64 KiB, 256 MiB]), `KeepAliveInterval` (25 s, [5 s, 5 min]), `KeepAliveTimeout` (20 s, [5 s, 5 min]), `RecheckInterval` (15 min, [1 min, 24 h]), `DispatchBatchSize` (500, [1, 5,000]), `RulesLoadTimeout` (2 s, [0.5 s, 30 s]), `MaxDispatchOutage` (30 s, [5 s, 10 min]). No secrets, no Compose variable. Caddy needs no change (it proxies WebSocket upgrades as is).

### Observability

Meter `Orvano.Realtime`: `orvano.realtime.connections` (up down counter, tag `caller`), `orvano.realtime.subscriptions` (up down counter, tag `channel`: `db`, `db_row`, `storage`, `account`), `orvano.realtime.events.delivered` (counter of frames, tag `channel`), `orvano.realtime.events.refused` (counter, tag `reason`: `rules`, `filter`), `orvano.realtime.closes` (counter, tag `code`), `orvano.realtime.dispatch.lag` (observable gauge: last read head minus position), `orvano.realtime.dispatch.duration` (histogram per round). Logs: connection opened and closed at `Debug` with the connection ID, project, caller kind and close code; a dispatcher reset at `Error`; a failed read at `Warning`. Never a token, filter value, row value or payload.

### Docs site

`/docs/realtime/` in a new Realtime sidebar group after Database: connect URL and subprotocol, the `auth` message and renewing it before `expires_at`, each channel with an example, filters and their types, what each event carries (and that deleted rows carry only `id`, `db.row.left`, `truncated`), permissions (the same rules as the REST API, bypass callers, labels and rules taking effect live), errors and close codes with what a client should do, limits, and the gaps (no resume until 51, cascades, no SDK helper until 52). Sample `website/samples/typescript/realtime-subscribe.ts`, compiled in CI: opens `new WebSocket(url, "orvano.v1")`, sends `auth` with a token from the environment, subscribes to `db.messages` with `{ room_id: 42 }`, logs each `event`, and answers `error`.

### Critical test scenarios

- Thread: a user connects, subscribes to `db.notes`, creates a row over REST, receives `db.row.created` with the row, updates and deletes it, receives both (deleted as `id` only), verifies **AC-1**, **AC-2**, **AC-3**, **AC-6**, **AC-7**
- Handshake: not an upgrade (`426`), no subprotocol (`400`), bad and unknown project, caps (`429`, pending sockets never count against the project cap), no `auth` in time, a message before `auth`, each refused credential kind, `orl_` token, a key without `realtime.read`, verifies **AC-1**, **AC-2**, **AC-15**
- Protocol: every message and error code, subscription ID rules, reserved channels and messages, ping, malformed JSON keeps the socket, binary and oversized frames close, rate limit closes, verifies **AC-3**, **AC-15**
- Isolation (adversarial): AC-9's list, plus B subscribing with filters naming A's rows and A's ID, a row channel on A's row, a guest, a key, two projects with a table of the same name, verifies **AC-4**, **AC-9**
- Filters: each allowed type matching and not, `null` against a null and a missing value, an integer above 2^53, `1.0` refused, a `usr_` ID in another case, an enum value not in the list refused, each refused type and shape, a filter cannot widen (B with `owner_id` A), verifies **AC-5**
- Owner move: a key moves A's row to B; A gets `db.row.left`, B gets `db.row.updated`, C (reads nothing) gets neither, and a subscriber reading through `label:pro` gets a plain `db.row.updated`, verifies **AC-8**
- Account: A's channel gets A's events and none of B's; session events carry `current` and never another session's ID; a guest and a key are refused, verifies **AC-10**
- Endings: sign out, sign out everywhere, a session evicted by the per user cap, block, delete user, revoke signing key, revoke key, revoke agent token, remove the agent token's issuer from the organization, delete project; each closes with its code, and a row written after the ending's commit is never received, verifies **AC-11**
- Expiry and renew: a 1 minute access token closes on time; a session whose idle limit or lifetime ends first closes then; renew with a fresh token (and a new session) keeps subscriptions, and ending the new session closes it; another user's token, and a user's `auth` with no token, close `4003`; a key roll and a signing key rotation move the close time; recheck closes a session ended without an event (test only), verifies **AC-12**
- Labels and rules live: `label:pro` added then removed between writes on one socket; `set_rules` from `owner` to `any` and back; dropping and renaming a subscribed table; a migration that lands between a subscribe's read and its join still ends the subscription; a rules load that fails closes the project's connections `4011` and delivers nothing, verifies **AC-13**
- Storage (after feature 42): a key subscribed to `storage.avatars` gets created, updated and deleted (deleted short form); a user and a guest get `realtime.channel_not_found` for public and private buckets alike; `bucket.deleted` ends subscriptions, verifies **AC-14**
- Backpressure: a never reading client is closed `4008` while a reading one gets every event, verifies **AC-16**
- Dispatcher: no `core.event_cursors` row; the trim is not held back; a trimmed past position resets with `4011`; two hosts on one database each deliver to their own sockets; join barrier (driven with a check that waits on a test gate): a label change, a session end and a key revocation each committed while the check is in flight are applied from the buffer, and the same during a renew; the dispatcher reads no event while no connection is open; a head below the position resets, verifies **AC-17**
- Stop and silence: clean stop closes `1001`; a captured log holds no token, filter value or row value; no table changes in `core` or any module schema, verifies **AC-18**
- Credential parity: `CredentialCheckParityTests`; an agent with `admin` but without `database.read` is refused `db.*`, verifies **AC-2**, **AC-4**, **AC-12**
- Contract: `realtime.connect` shape and mark, the SDK generator skips it, `realtime.yaml` drift test, `errors.yaml` codes, docs build and sample compile, metrics present, verifies **AC-19**, **AC-20**

### Handed to later specs

| Feature | What it takes from here |
|---|---|
| 50. Presence and broadcast | The reserved `presence.{room}` and `broadcast.{room}` channels and messages; a new channel kind beside `DbChannel`; `realtime.write` for sending; room rules evaluated with `PermissionRules` on the connection's `PermissionCaller`; the per connection inbound limit already counts their messages |
| 51. Resume after reconnect | Every event carries `id` (`evt_`); the dispatcher's join position and `IEventLog.FindPositionAsync` give a starting place; the reserved `resume` message; a resumed connection must replay through the same per subscriber check and the same control events, with labels and rules as of each event |
| 52. Realtime in the SDKs | `contract/realtime.yaml` is the protocol; renew `auth` before `expires_at`; reconnect on `1001`, `4008`, `4011`, `4029` with backoff and on `4001` after a refresh; stop on `4004`; the generator already skips `realtime.connect` |
| 53. Realtime console | Read `ConnectionRegistry` counts per project and tap the dispatcher's accepted events for an inspector, behind a `management` endpoint with a role mark; this spec builds neither |
| 43. Storage permissions | Fill `IBucketReadRules` with bucket rules and `public`; `storage.file.updated` already carries `old_owner_id` (spec 0041 as merged), so when a file's owner can matter under rules realtime adds `storage.file.left` from it, as for `db.row.left`; and raise an event when bucket rules change so the `ProjectRulesCache` entry drops |

## Build plan

1. The thread: `IEventLog.ReadWindowAsync` and `GetTailAsync`, the module skeleton and options, `realtime.connect` with the upgrade, project and subprotocol checks, guest `auth`, `ready`, `subscribe` to `db.{table}`, the dispatcher reading the log, `CanRead` for guests, the created event, one integration test with a socket client and the pipeline on, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-6**, **AC-17**
2. Credential checks: `ICredentialCheck` and the three shared check methods with their stages moved onto them, the join barrier, user, key and agent sign in, `PermissionCaller.For`, the parity tests, satisfies **AC-2**, **AC-12**
3. Rows in full: updated, deleted (short form), `db.row.left`, `truncated`, row channels, filters with column types (`ISchemaOverview` `Fields`), closed and missing tables, the isolation suite, satisfies **AC-4**, **AC-5**, **AC-6**, **AC-7**, **AC-8**, **AC-9**
4. Control events: endings, labels, rules, gone subscriptions, expiry timers, renew, recheck, the account channel, satisfies **AC-10**, **AC-11**, **AC-12**, **AC-13**
5. Limits and resilience: caps, inbound limits, keep alive, send queues and `too_slow`, dispatcher resets, clean stop, metrics and log silence, satisfies **AC-15**, **AC-16**, **AC-17**, **AC-18**
6. Contract and docs: `x-orvano-websocket` and the SDK generator skip, `realtime.yaml` with its drift test, contract cases, SDK regeneration, the docs page and sample with the sidebar test, satisfies **AC-19**, **AC-20**
7. Storage, once feature 42 is on main: `IBucketReadRules` in the Storage module, `storage.{bucket}`, bucket rules in `ProjectRulesCache`, bucket events, its tests, satisfies **AC-14**

## Consequences

**Positive**:
- Live updates are exactly as safe as the REST API: the same evaluator, proven equal to the policies, on the same rows.
- An ended session, revoked key or changed rule acts at its place in the stream, with no polling of auth tables.
- No new infrastructure: no table, no broker, and several processes work through the log they already share.
- One credential check per kind now serves both REST and the socket, so the next long lived connection (functions, MCP sessions) reuses it.

**Negative / tradeoffs**:
- Every process with open connections reads the log's realtime event types (row, file and control events), whatever its clients subscribe to; with none it only follows the head. Busy cost grows with total write volume, not with subscribers.
- Rules after a migration are at least as new as the change but may be up to the dispatcher's lag newer (*Rules freshness, accepted*).
- One dispatcher thread serves every project of a process; a project's rules load can delay the others by up to `RulesLoadTimeout`.
- A slow client is cut off and must fetch again; until feature 51 any reconnect can miss events.
- Filters are equality on a few types only; `decimal`, `datetime` and `json` columns cannot be filtered.
- The first message path means a socket exists briefly before it is signed in; the per address cap and the auth timeout bound it.
- Moving three identify stages onto shared check methods touches security critical code in Auth, Projects and Ai; the parity tests guard it.
- Cascaded changes stay invisible to subscribers, as to webhooks.

**Neutral**:
- `contract/` gains a third file, `realtime.yaml`, and `openapi.json` gains one operation no SDK method wraps.
- Connection counts are per process; feature 53 shows them per process until a later scale out feature sums them.

## Follow-up

- [x] Amend `docs/design/spec.md` (Realtime) and specs 0001, 0008, 0013, 0016, 0030, 0032, 0033, 0035, 0041 as *Where this spec changes earlier documents* says (in `/develop`'s close)
- [x] Wire `storage.{bucket}` after feature 42 merges; keep the PR a draft until then
- [x] `/sync`: the realtime module and its rules (no bookmark, `ICredentialCheck`, `PermissionCaller.For`) in `server/AGENTS.md`; the realtime rule in root `AGENTS.md`
