# Verify: Realtime connection and events · spec 0042 · updated 2026-12-10

_Steps derived from spec 0042 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): run the AppHost (or `orvano` with Postgres and `Logging__LogLevel__Orvano.Modules.Realtime=Debug`), claim the instance, create a project, and through **Database** make a table `messages` with `room_id` integer, `body` text and `status` enum `open`, `closed`, then set its rules to read `owner`, create `users`, update and delete `owner`. Create an API key with `database.read`, `database.write`, `auth.read`, `auth.write` and `realtime.read`, and a second key without `realtime.read`. Create two end users A and B (`POST /v1/users`, then `POST /v1/users/{id}/sessions`) and keep each access and refresh token. Use any WebSocket client that can send a subprotocol, such as `websocat --protocol orvano.v1 'ws://localhost:<port>/v1/realtime?project=<prj_…>'`, or the docs sample `website/samples/typescript/realtime-subscribe.ts` run with Node 22. Each JSON line below is one text frame.

## Connect and sign in

- [x] `curl -i 'http://localhost:<port>/v1/realtime?project=<prj>'` → `426` `realtime.upgrade_required` with `Upgrade: websocket`; the same upgrade without `orvano.v1` → `400` `realtime.protocol_unsupported`; with `project=prj_nope` → `400` `id.invalid`; with an unknown `prj_` ID → `404` `project.not_found` → AC-1
- [x] Open a socket and send nothing → after 10 seconds an `error` `realtime.auth_required`, close `4001`; send `{"type":"ping"}` first → the same → AC-2
- [x] `{"type":"auth"}` → `ready` with `caller.type` `guest`, `user_id` null, `expires_at` null and the four `limits` → AC-2
- [x] `{"type":"auth","token":"<A's access token>"}` → `ready` with `caller.type` `user`, A's `user_id`, `expires_at` 15 minutes ahead → AC-2, AC-12
- [x] With the full key → `caller.type` `api_key`, `expires_at` null; with the key lacking `realtime.read` → `error` `auth.scope_required`, close `4001`; with a revoked key → `api_key.revoked`; with `a.b.c` → `auth.token_invalid`; with an `orl_` CLI token → `auth.token_invalid`; with a key of another project → `project.mismatch` → AC-2
- [x] Each refusal above answers the same `code` as `GET /v1/db/messages` with the same `Authorization: Bearer` (`CredentialCheckParityTests`), except the `orl_` token, which REST accepts and refuses on the `client` route with `auth.forbidden`, and the key without `realtime.read`, which REST lets read rows → AC-2

## Subscribe and protocol

- [x] `{"type":"subscribe","id":"m","channel":"db.messages"}` → `subscribed`; the same `id` again → `realtime.subscription_exists` with `id` `m` → AC-3
- [x] `db.Messages` and `db.messages.42` → `realtime.channel_invalid`; `db.nothing` → `realtime.channel_not_found`; `presence.lobby` → `realtime.channel_unsupported`; `account` with a `filter` → `realtime.filter_invalid` → AC-3, AC-4
- [x] As a guest, a closed table (read `[]`) → `realtime.channel_not_found`, the same answer and hint as `db.nothing` → AC-4
- [x] As the key without `database.read` (make one with only `realtime.read`) → `db.messages` answers `realtime.channel_forbidden` whose `hint` names `database.read` → AC-4
- [x] Filters: `{"room_id": 42}` → `subscribed`; `{"room_id": "42"}`, `{"room_id": 1.5}`, `{"status": "pending"}`, `{"nothing": 1}`, `{"body": null}` on a required column → `realtime.filter_invalid` with `field` → AC-5
- [x] `{"type":"unsubscribe","id":"m"}` → `unsubscribed` with `reason` `requested`; again → `realtime.subscription_not_found` → AC-3
- [x] `{not json` and `{"type":"presence"}` → `realtime.message_invalid`, the socket stays open; `{"type":"ping"}` → `pong` → AC-15

## Events and isolation

- [x] A and B each subscribe to `db.messages`; A inserts a row through `POST /v1/db/messages` → only A's socket gets `event` with `type` `db.row.created`, `topic` `db.messages.created`, an `evt_` ID, the row, and no `actor` → AC-6, AC-9
- [x] A updates it → `db.row.updated` with `changed`; A deletes it → `db.row.deleted` whose `data` is `{"table":"messages","row":{"id":"…"}}` → AC-7
- [x] B subscribes with `{"owner_id":"<A's usr_>"}`, `{"id":"<row uuid>"}` and to `db.messages.<row uuid>` → B gets none of A's events on any of them → AC-8, AC-9
- [x] The full key's socket gets every event; a guest's gets none while read is `owner` → AC-6, AC-9
- [x] With the key, move A's row to B (`PATCH … {"owner_id":"<B>"}`) → A gets `db.row.left` with only the `id` (whatever its filter), B gets `db.row.updated` → AC-7
- [x] Insert a row with a 70 KiB `body` → `event` with `truncated` true and only the row's `id` → AC-7
- [x] A second project's key subscribed to its own `messages` never receives the first project's events → AC-9

## Account, endings and expiry

- [x] A subscribes to `account`; change A's labels with `PATCH /v1/users/{A}` → `user.updated`; start and end a second session for A → `user_session.created` and `user_session.ended` with `current` false and no `session_id`; B's `account` socket gets nothing → AC-10
- [x] The key and a guest subscribing to `account` → `realtime.channel_forbidden` → AC-10
- [x] Sign A out (`DELETE /v1/auth/session` with A's token) → A's socket gets the session event with `current` true, then `error` `realtime.session_ended` and close `4001`; a row inserted right after never reaches it → AC-11
- [x] Block a user, delete a user, revoke the key, revoke an agent token, rotate then revoke the signing key → each socket closes `4001` with `realtime.session_ended` or `realtime.credential_revoked`; delete the project → `realtime.project_gone`, close `4004` → AC-11
- [x] Keep A's socket open past `expires_at` → `realtime.token_expired`, close `4001`; refresh before it and send a new `auth` → a new `ready` with a later `expires_at`, the subscriptions still deliver; `auth` with B's token → `realtime.identity_changed`, close `4003` → AC-12
- [x] Roll the key with `grace_period_seconds` 60 → its socket closes `realtime.token_expired` about a minute later → AC-12

## Labels and rules live

- [x] Set `messages` read to `label:pro`; A without `pro` subscribes; insert, add `pro` to A, insert, remove it, insert → A receives only the middle row, without reconnecting → AC-13
- [x] Set read to `users` with A subscribed → A starts getting B's rows; set it to `[]` → A's subscription ends with `unsubscribed` `realtime.channel_gone`; drop a subscribed table → the same → AC-13

## Storage (after feature 42 is on main)

- [x] The key subscribes to `storage.avatars` and gets `storage.file.created`, `storage.file.updated` (the file and `content_replaced`, never `old_owner_id`) and `storage.file.deleted` (only `file_id`, `bucket` and `bucket_id`); a user and a guest get `realtime.channel_not_found` for a public, a private and a missing bucket alike; deleting the bucket ends the subscription with `unsubscribed` `realtime.channel_gone` (`RealtimeStorageTests`) → AC-14

## Limits, backpressure and stop

- [x] Send 101 pings within 10 seconds → `realtime.rate_limited`, close `4029`; a binary frame → close `1003`; a 17 KiB frame → close `1009`; a 101st subscription → `realtime.subscription_limit` → AC-15
- [x] Open 51 sockets from one address → the 51st upgrade answers `429` `realtime.connection_limit` with `Retry-After` → AC-15
- [x] A client that stops reading while a few hundred 50 KiB rows are inserted (or 50 rows with `Realtime__SendQueueMessages=10`) is cut: a client that reads nothing can never receive the `4008` close frame, so it sees the connection reset; another socket gets every event (`RealtimeResilienceTests`) → AC-16
- [x] `SELECT count(*) FROM core.event_cursors` is the same before and after realtime runs; as a superuser, set `core.event_log_state.last_position` one below the head (put it back after), or delete `core.events` rows past the dispatcher → every socket closes `realtime.restarting`, `4011` → AC-17
- [x] Stop the host with Ctrl+C (or `SIGTERM`) → every socket closes `1001` first; the host's log holds no token, key, filter value or row value → AC-18
- [x] With `Logging__LogLevel__Orvano.Modules.Realtime=Debug`, the log has open and close lines with IDs and codes → AC-18

## Contract and docs

- [x] `contract/openapi.json` has `realtime.connect` with `x-orvano-websocket: true` and its `101`, `400`, `404`, `426` and `429`; `contract/realtime.yaml` lists every message, channel, filter type, error code and close code; `contract export --check` and `dotnet run --project tools/Orvano.SdkGen -- generate --check` pass; no SDK has a `realtime` method → AC-19
- [x] `/docs/realtime/` builds, sits in the Realtime sidebar group after Database, and shows `realtime-subscribe.ts` → AC-20
- [x] The meter `Orvano.Realtime` reports `orvano.realtime.connections` and the other instruments: `RealtimeObservabilityTests` listens with a `MeterListener`; live, `dotnet-counters monitor -n Orvano.Host --counters Orvano.Realtime` shows the same → AC-20
