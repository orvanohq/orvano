# 0044. Presence and broadcast: rooms held in the memory of one process, room rules owned by the Realtime module and changed through audited, outboxed endpoints

**Date**: 2026-12-10
**Status**: Accepted

> Amended 2026-12-10 by [spec 0046](../0046-realtime-resume/index.md): handed row 51 is done as written. Rooms are never resumed: a `resume` entry for a `presence.{room}` or `broadcast.{room}` channel answers `realtime.message_invalid` with `field` `channel`, and a client subscribes its rooms again after `resumed`.

> Amended 2026-12-10 by [spec 0048](../0048-realtime-sdks/index.md): handed row 52 is done. Both SDKs open `presence.{room}` and `broadcast.{room}`, track the presence state again after every reconnect, and group members by user (`byUser`). The optional echo and ack are declined: a sender shows its own change locally, and `send` answers whether the frame was sent.

## Summary

This spec opens the two channels spec 0042 kept back: `presence.{room}` (who is in a room right now, each with a small state object) and `broadcast.{room}` (short messages to everyone in a room, never stored). Who may join a room and who may send to it comes from room rules, one rule per room prefix (the start of a room name, such as `chat` for `chat.42`), using the same principals as table rules; with no rule, only signed in users may join and send. Rules live in a new `realtime.room_rules` table owned by the Realtime module and change only through management endpoints that write an event and an audit row, so the dispatcher applies a rule change at its place in the log. Rooms live in the memory of the process that holds the socket and are gone when it stops; one Orvano process (the shipped Compose setup) sees every room whole, and several processes need the proxy to send a project's sockets to one process.

## Requirements

**User stories**:
- As an app developer, I want to show who is viewing a document or online in a chat, with a small state per person (`{"typing": true}`), so that my app feels live without a presence table I have to clean up.
- As an app developer, I want to send cursor moves and "typing" signals to everyone in a room without writing them to my database, so that I get low latency signals that cost no storage.
- As a project developer, I want to say per room prefix who may join and who may send (signed in users by default, guests in a lobby, one label in a staff room, only the named users in a direct message room), so that rooms are as safe as my tables.
- As an app user, I want my presence to vanish when I close the app, sign out or get blocked, so that nobody sees me in a room I left.
- As an operator, I want presence and broadcast bounded in size and rate, so that one client cannot flood a room or the server.

**Acceptance criteria**:
- **AC-1**: `presence.{room}` and `broadcast.{room}` are channels. A room is 1 to 8 segments joined by `.`, each segment matching `^[A-Za-z0-9_-]{1,64}$`, at most 128 characters in all, compared case sensitively; anything else answers `realtime.channel_invalid`. Neither channel takes a filter (`realtime.filter_invalid`). A connection holds at most one subscription per room channel: after the existing checks for a repeated `id` and `MaxSubscriptions` (spec 0042), a second `subscribe` to the same `presence.{room}` (or the same `broadcast.{room}`) answers `realtime.subscription_exists` with the existing subscription's `id` in the `hint`. `realtime.channel_unsupported` is no longer sent and leaves the catalog, and `presence` and `broadcast` leave the reserved message list.
- **AC-2**: A subscribe to either channel checks the caller's `join` right for the room (*Room rules*): a bypass caller (a server key, an agent with `admin`) always passes; any other caller passes when a principal of the `join` list of the room's rule matches it. Refused answers `realtime.channel_forbidden` (the `hint` says the room rules refuse this caller, never which rule or what it holds). A room channel already holding `Realtime:MaxRoomSubscribers` subscriptions on this process (default 500, counted per channel, so presence and broadcast each) answers `realtime.room_full`.
- **AC-3**: `ready.limits` gains `max_presence_state_bytes`, `max_broadcast_bytes` and `max_room_sends_per_window`. Right after `subscribed` for `presence.{room}`, the subscriber gets one `presence` frame with `event` `sync` listing every member now tracked in that room on this process (possibly none; one frame, at most `MaxPresenceMembers` entries). A client message `{"type":"presence","id":"<presence sub id>","state":{...}}` tracks the connection in that room with `state` (a JSON object whose received text is at most `Realtime:MaxPresenceStateBytes`, default 1 KiB): the first one sends a `join` frame to every presence subscriber of that room, the sender's own included, and later ones send `update`; `{"type":"presence","id":"...","state":null}` (or no `state`) untracks and sends `leave`; untracking a connection that is not tracked does nothing, and untracking needs no right and is never rate limited. The frames are: `sync` lists every member; `join` and `update` carry exactly the one member with its new state; `leave` carries the removed member with its last state. A member is `{key, caller: {type, user_id}, state, self}`, `self` present and true only in a frame to the member's own connection; `key` is an opaque string (16 random bytes, base64url), new on each join and stable through updates. Tracking needs the `send` right (*Room rules*) and, for a key or an agent, the scope `realtime.write` (`realtime.send_forbidden`); a room already holding `Realtime:MaxPresenceMembers` members (default 100) answers `realtime.room_full` on a new join. A state that is not an object answers `realtime.message_invalid` (`field` `state`), one too large `realtime.payload_too_large`.
- **AC-4**: A tracked member leaves (its entry is removed and `leave` is sent to the room's other presence subscribers) when its connection untracks, unsubscribes from that presence channel, loses the room or the `send` right (AC-10), or closes for any reason: a client close, a keep alive timeout, `4008`, `4029`, `4011`, `1001`, and every ending of spec 0042 AC-11 and AC-12 (session ended, user deleted, user blocked, signing key revoked, key revoked, agent token revoked, project deleted, credential expired), which the dispatcher applies at that ending's place in the log. From the moment a connection is marked closing it gets no presence or broadcast frame, can no longer be added to a room, and is left out of every `sync`; its room cleanup runs right after the close, outside every connection lock, so its `leave` may trail the close by milliseconds. A same caller renew (spec 0042 AC-12) keeps every room subscription and member. No presence entry outlives its connection, and none is ever written anywhere.
- **AC-5**: A client message `{"type":"broadcast","id":"<broadcast sub id>","event":"<name>","payload":<any JSON>}` sends to every other subscription to that `broadcast.{room}` of the same project on this process, never back to the sender. `event` matches `^[A-Za-z0-9_.:-]{1,64}$` (`realtime.message_invalid`, `field` `event`); `payload` is any JSON value or left out (sent on as `null`); its received text is at most `Realtime:MaxBroadcastBytes` (default 8 KiB, `realtime.payload_too_large`) and is relayed as received, never parsed again. Sending needs the `send` right and, for a key or an agent, `realtime.write` (`realtime.send_forbidden`). A recipient gets `{"type":"broadcast","id":"<its sub id>","room":"...","event":"...","payload":...,"from":{"type":"...","user_id":...}}`. One sender's broadcasts reach each recipient in the order sent; nothing is promised across senders. A good send gets no answer; a refused one gets an `error` with the subscription `id` that never repeats the payload or state.
- **AC-6**: Limits and the order of checks. A `presence` or `broadcast` message is checked in this order, the first failure answering: spec 0042's inbound window (`MaxMessagesPerWindow`, closes `4029`); `id` names a subscription of this connection (`realtime.subscription_not_found`) of the right channel kind (`realtime.message_invalid`, `field` `id`); shape (`state`, `event`); size; the `send` right and scope; for a new join, `MaxPresenceMembers`; then the room limits, which a refused or invalid message and an untrack never charge: per connection at most `Realtime:MaxRoomSendsPerWindow` (default 50) presence and broadcast messages per 10 seconds, and per project on one process at most `Realtime:MaxRoomFramesPerSecond` (default 20,000) presence and broadcast frames queued to recipients, charged per recipient before the fan out (a send whose recipients do not fit is refused whole). A message over either is dropped and answers `realtime.room_rate_limited` with its `id`, and the connection stays open. A presence or broadcast frame that does not fit a recipient's send queue closes that recipient `4008` (spec 0042 AC-16) and never delays the sender or anyone else.
- **AC-7**: Rooms belong to one project: two projects with a room of the same name share nothing. Over real sockets, a user of project Y subscribed to `presence.chat` and `broadcast.chat` never receives a member, a presence event or a broadcast of project X's `chat`, and X's sync never lists Y's members.
- **AC-8**: Room rules have five `management` endpoints in the project of `Orvano-Project` (*API surface*): `room_rule.list` (`GET /v1/realtime/room_rules`, viewer, paged by prefix), `room_rule.get` (`GET /v1/realtime/room_rules/{prefix}`, viewer), `room_rule.create` (`POST /v1/realtime/room_rules`, developer), `room_rule.update` (`PATCH /v1/realtime/room_rules/{prefix}`, developer) and `room_rule.delete` (`DELETE /v1/realtime/room_rules/{prefix}`, developer). A prefix is `*` or 1 to 8 room segments (AC-1's grammar), else `400` `request.validation_failed` on `prefix`. `join` and `send` are each a list of at most 50 principals of spec 0030's grammar (`any`, `guests`, `users`, `owner`, `user:usr_…`, `label:<label>`), stored normalized (sorted, no repeats); a bad entry answers `request.validation_failed` naming `join[i]` or `send[i]`. `create` takes `prefix`, `join` and `send`; a list left out is `["users"]`; it answers `201` with `Location`, or `409` `realtime.room_rule_exists`. `update` takes `join` and `send`, a list left out keeps its value, `null` is refused (`required`), an empty list allows nobody; it answers `200`, and an update that changes nothing answers `200` and writes no event. A project holds at most 100 rules (`409` `realtime.room_rule_limit`). `get`, `update` and `delete` of a missing prefix answer `404` `realtime.room_rule_not_found`; `delete` answers `204`. Each change writes `room_rule.created`, `room_rule.updated` or `room_rule.deleted` and its audit row in the same transaction; `Orvano-Dry-Run` runs every check (validation, the 100 cap, an existing prefix, the no change case) and answers the status and body a real call would, writing nothing; `Idempotency-Key` works as on every mutating endpoint.
- **AC-9**: Agents: `room_rule.list` and `room_rule.get` take an agent token with `realtime.read`; `room_rule.create`, `room_rule.update` and `room_rule.delete` take one with `realtime.write`, and an agent token without `admin` gets `403` `agent.approval_required` (a person changes room rules, as with table rules). `/mcp` gains `list_room_rules`, `create_room_rule`, `update_room_rule` and `delete_room_rule`.
- **AC-10**: Rule and label changes take effect in log order without reconnecting. When the dispatcher reaches `room_rule.*` of a project, it loads that project's room rules again (its own slot, not the table and bucket rules, *Room rules*) and checks every room subscription and member of that project again; when it reaches `user.updated` with new labels, it does the same for that user's connections. A subscription that can no longer join gets `unsubscribed` with `reason` `realtime.channel_forbidden`, and its presence entry leaves (AC-4). A member that can still join but can no longer send leaves the room (AC-4) and gets an `error` `realtime.send_forbidden` with its subscription `id`; the subscription stays. Every presence and broadcast message checked after that uses the new rule. A caller a change newly allows must subscribe again.
- **AC-11**: With no matching rule, `join` and `send` are `["users"]`. Over real sockets: a guest is refused `presence.lobby` and `broadcast.lobby` (`realtime.channel_forbidden`); a signed in user joins, tracks and sends; a server key with `realtime.write` joins and sends whatever the rules say; a key with only `realtime.read` joins but gets `realtime.send_forbidden` on `presence` and `broadcast`; an agent token without `admin` is refused like a guest (it acts as no user, so `users` does not match it), and one with `admin` and `realtime.write` joins and sends; after `room_rule.create` of `lobby` with `join ["any"]`, a new guest subscription is accepted but its sends are refused (send still `["users"]`); a rule naming `owner` lets user A into `inbox.usr_A…` (A's own ID as a segment) and refuses user B.
- **AC-12**: Rooms live in the memory of the process that holds the socket. A presence entry or a broadcast reaches only connections on the same process; with one `orvano` process (the shipped Compose stack) every room is whole. The docs say plainly that several processes need the proxy to route `/v1/realtime` by the `project` query parameter (Caddy `lb_policy query project`), and that row, file and account events need no such routing.
- **AC-13**: Nothing presence or broadcast does writes a table, an outbox event, a log event or an audit row (only the room rule endpoints write, AC-8). No log line or metric holds a token, a room name, a presence state, a broadcast event name or a payload. The meter `Orvano.Realtime` gains the instruments in *Observability*.
- **AC-14**: `contract/realtime.yaml` lists the new client messages (`presence`, `broadcast`), server messages (`presence`, `broadcast`), the room grammar, the `unsubscribed` reason `realtime.channel_forbidden` and the new codes; `contract/openapi.json` gains the five `room_rule.*` operations; `contract/errors.yaml` gains the new codes and drops `realtime.channel_unsupported`; `contract/events.yaml` gains the three `room_rule.*` events. `contract export --check` and `generate --check` pass after regenerating the SDKs.
- **AC-15**: The CLI gains `orvano realtime rules list`, `orvano realtime rules create <prefix> [--join <p,…>] [--send <p,…>]`, `orvano realtime rules update <prefix> [--join <p,…>] [--send <p,…>]` and `orvano realtime rules delete <prefix>`, with `--json` and `--dry-run` like the other commands (spec 0031). An empty `--join ''` sends an empty list (allows nobody).
- **AC-16**: The console's Realtime page (a placeholder today) shows a Room rules section: every rule with its prefix, join and send lists, a line saying what applies when no rule matches (`users` for both), and for a developer or above a form to add or edit a rule and a confirmed delete; a viewer sees it read only. It meets WCAG AA (an axe test) and has a Playwright test. The live inspector stays with feature 53.
- **AC-17**: The docs site's `/docs/realtime/` gains a Presence and broadcast page (rooms, the messages, members and `self`, what leaves a room and when, limits and their codes, the one process rule) and a Room rules page (prefixes and matching, principals, `owner` in a room, the default, the API, CLI and console), with a compiled TypeScript sample `realtime-presence.ts` that signs in, joins `presence.doc.<id>` with a state, prints presence events, and sends and prints `broadcast` messages.

## Decision

**Chosen option**: rooms in process memory, beside the dispatcher and not through the log; room rules in the Realtime module's own table, changed through audited, outboxed management endpoints and applied by the dispatcher at their place in the log.

Presence and broadcast messages go from a sender's reader loop straight into the send queues of the room's other connections on the same process, checked against room rules from the project's rules cache; the only thing written anywhere is a room rule change, whose event the dispatcher reads to reload the rules and drop subscriptions that lost the room.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `playwright-best-practices` (`.claude/skills/playwright-best-practices/`) for the console test

Calls made here, each with its runner up:

- **Room rules live in the Realtime module, in `realtime.room_rules`, not in the database schema document.** A room is the Realtime context's word, it has no Postgres object to protect, and the migration planner is built around tables, columns and policies. Its own endpoints give the same safety the parent asked for (an event and an audit row per change, a role mark, agents need `admin`). Runner up: a `set_room_rules` migration operation, which would reuse plan and apply but put realtime's language into the Database module and its planner, console pages and typed models.
- **One rule per prefix, matched by whole segments, most segments wins, then `*`, then the built in default `users`.** Segment matching means `chat` covers `chat` and `chat.42` but never `chatter`. Runner up: glob patterns, which make "which rule wins" hard to read and to test.
- **Two actions, `join` and `send`.** `join` covers subscribing to either channel (seeing presence and receiving broadcasts); `send` covers tracking presence and broadcasting, so a lobby can let guests watch who is online without appearing in it. Runner up: four actions (watch, track, receive, send), more than any app asked for.
- **Room rules reuse `Principal` and its `Matches`, with `owner` meaning "the caller's `usr_` ID is one of the room's segments".** That gives private rooms (`inbox.usr_…`, `dm.usr_a.usr_b`) with no new principal kind and the same parser, limits and error messages as table rules. Runner up: no `owner`, which leaves direct message rooms open to every signed in user.
- **Room access is checked when subscribing and again when a rule or the caller's labels change, not on every delivery.** The dispatcher already applies those changes in log order, and a subscription that lost the room is ended visibly. Sends are checked on every message against the current rules. Runner up: check every recipient on every broadcast, which costs little but leaves a subscription that silently receives nothing.
- **v1 rooms are per process.** Broadcasts may not be stored, so they cannot ride the event log; the other carriers (Postgres `NOTIFY`, a broker) either load the shared database's single notify queue with every cursor move or add the Valkey that spec 0001 left out. One process is what the shipped stack runs, and the socket URL already names the project, so a proxy can keep a project's sockets on one process. Runner up: a `NOTIFY` backplane with process heartbeats, recorded as the path for a later scale feature.
- **Presence is one entry per connection per room, keyed by an opaque `key`, with the caller's type and `user_id` attached by the server.** The server vouches for who a member is; the client only controls `state`. A user with two tabs shows twice, which apps can group by `user_id`. Runner up: one entry per user merging tabs, which needs a merge rule for two states.
- **The sender never gets its own broadcast, and a good send gets no answer.** That is what cursor and typing signals want; an app that needs an echo shows its own change locally. Runner up: an `ack` option, left for feature 52 if the SDKs need it.
- **A room rate or size refusal drops one message and keeps the socket**, because a burst of cursor moves is normal; spec 0042's inbound window still closes a socket that floods everything. Runner up: close `4029`, which punishes a busy but honest client.
- **Rooms live in the project entry, under its gate, with one lock order: project entry gate, then a connection's gate; never two connections' gates at once.** Every room change (subscribe, unsubscribe, track, untrack, a lost right) and every fan out (presence and broadcast) runs under the project entry's gate, which spec 0042 already uses for the subscription index, so every subscriber sees one order of presence changes, a `sync` is never followed by a change it already holds, and no broadcast reaches a subscription after its `unsubscribed`. Queueing is a non blocking `TryEnqueue`, so the gate is never held across a socket write. `Close` only marks the connection closing; room cleanup runs after it, outside the connection's gate. Runner up: a lock per room, which spreads contention but adds a third lock to the order for a gain no measurement asks for yet.
- **Room rules get their own slot and epoch on the project entry**, loaded from the Realtime module's own table, apart from the table and bucket rules. A room rule change then reloads only room rules, a table subscribe in flight is not disturbed, and a project that only uses rooms never loads its schema. Runner up: one `ProjectRules` entry for everything, which couples a rooms change to the schema and bucket reads of two other modules.
- **Fan out is budgeted per project in frames, not sends.** The cost of a send is its recipients, so the per project bucket charges each queued frame; the per connection window keeps one client fair inside the project. Runner up: a per project count of sends, which lets 500 sends a second fan out to 250,000 frames.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Realtime | Presence and broadcast run inside the process that holds the socket; several processes need the proxy to keep a project's sockets on one process (no Valkey in v1); room rules have `join` and `send` and live in the Realtime module |
| Spec 0042, AC-3, *Protocol*, *Channels*, error codes | `presence.{room}` and `broadcast.{room}` open; the reserved `presence` and `broadcast` messages are defined (`ChannelKind.Reserved` and the two reserved message names go); `realtime.channel_unsupported` is retired; `unsubscribed` gains the reason `realtime.channel_forbidden`; `ready.limits` gains three fields |
| Spec 0042, AC-18 and *Data model* | The Realtime module gains its first table, `realtime.room_rules`, and a `project.deleted` consumer; presence and broadcast still write nothing; the project entry gains rooms, a `RoomRules` slot with its own epoch, and a frame budget |
| Spec 0013, scope table | `realtime.write` is used: tracking presence and broadcasting for keys and agents, and changing room rules for agents |
| Spec 0033, agent rules | Room rule changes join set_rules: an agent applies them only with `admin` |
| Spec 0001, stack table | Presence and broadcast are per process in v1; the scale path is a backplane, not part of v1 |
| `AGENTS.md`, the outbox rule | No new exception: presence and broadcast write nothing at all, and every room rule change writes its event |

### As built

The build kept every acceptance criterion and changed these details; this section wins over the tables below where they differ.

- **Room rule records stay in the module.** `RoomRule`, `CreateRoomRuleRequest` and `UpdateRoomRuleRequest` live in `RoomRules/RoomRuleEndpoints.cs`, not `Orvano.Wire`: the room rule errors are module errors (`RoomRuleErrors`, docs path `/docs/realtime/room-rules/`), and the CLI keeps its own small DTOs in `CliJsonContext`, as it does for agent tokens. The CLI commands are `list`, `create`, `update` and `delete` (AC-15), not `set`.
- **Rooms live on the connection and the project entry.** There is no separate `Rooms` or `FrameBudget` class: `Rooms/RoomState.cs` holds a room's members and the project's frame bucket, `Connections/RealtimeConnection.Rooms.cs` holds subscribe, track, broadcast, the per connection window and the one removal path, and `Rooms/RoomRuleLoader.cs` reads the rules. The parsed rule is `ParsedRoomRule` and the stored row `StoredRoomRule`.
- **A member's own `leave`.** Untracking, unsubscribing and losing a right send the `leave` frame to the member's own connection too (with `self: true`) while it still holds the presence subscription, so a client sees its own state go the same way it saw it arrive. A closing connection gets nothing (AC-4).
- **The contract and any JSON.** A client message field typed as any JSON (`broadcast.payload`, `presence.state`) exports as the schema `true` and is never listed as required; `ContractBuilder` treats a field whose schema is not an object as optional.
- **Two host test.** `RealtimeRoomLimitsTests` starts a second host on the same database with the same master key: a broadcast on the first never reaches the second, whose own sockets still talk to each other and whose sync is empty.

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Realtime/Rooms/` | `RoomName` (grammar, segments), `RoomRuleSet` (matching, `CanJoin`, `CanSend`, loading), `Rooms` (the per project room state on the project entry: members, `Remove`, fan out), `PresenceMember`, `FrameBudget` (per project token bucket) |
| `server/src/Modules/Orvano.Modules.Realtime/RoomRules/` | `RoomRuleEndpoints` (list, set, delete, MCP tools), requests and answers, `RoomRuleRecord`, the events, `RealtimeProjectsConsumer` (removes a deleted project's rules) |
| `server/src/Modules/Orvano.Modules.Realtime/Persistence/` | `RealtimeDbContext` (schema `realtime`), `InitialRealtime` migration |
| `server/src/Modules/Orvano.Modules.Realtime/Connections/`, `Channels/`, `Dispatch/`, `Protocol/` | Room subscribe and unsubscribe, the `presence` and `broadcast` client messages, cleanup on close, room re-checks on `room_rule.*` and `user.updated`, room rules in `ProjectRules` |
| `server/src/Orvano.Wire/Realtime/` | New message records, `RoomRule` wire records, `RealtimeProtocol` catalog entries, events in `OrvanoJsonContext` |
| `server/src/Orvano.Host/`, `Directory`/Docker/CI files | `realtime` schema registration and grants, the migration runner, the Dockerfile restore layer and `ci-changes.sh` if a new project is added (none planned) |
| `cli/Orvano.Cli/Commands/Realtime/` | `orvano realtime rules list|set|delete` |
| `console/src/app/(console)/project/realtime/` | Room rules section on the Realtime page, its feature folder, tests |
| `contract/`, `sdks/` | Regenerated |
| `website/src/content/docs/docs/realtime/`, `website/samples/typescript/realtime-presence.ts` | Two pages, the sample, the sidebar |
| `server/tests/` | Unit tests (room grammar, rule matching, limiter), integration tests over sockets (`RealtimeRoomsTests`, `RealtimeRoomRulesTests`, `RoomRuleEndpointTests`), contract cases, and the pinned lists that move: `ApiStartupTests` codes, `ContractCatalogTests` count, the SdkGen `ReaderTests` operation counts, `DatabaseStartupTests` grants and schemas, `ProjectWallTests`, `RealtimeProtocolTests` (the reserved channel case), the `core.event_cursors` assertion of spec 0042's dispatcher test |

### Data model

One new table, the Realtime module's first (schema `realtime`, `RealtimeDbContext` registered with `AddOrvanoDbContext`, baseline migration `InitialRealtime`):

| Column | Type | Rules |
|---|---|---|
| `project_id` | `uuid` | required, part of the key, the project wall (`EnableProjectWall`) and its index |
| `prefix` | `text` | required, part of the key; `*` or AC-1's segments, at most 128 characters; case sensitive |
| `join` | `text[]` | required, normalized principals (parsed with `Principal.TryParse`, repeats dropped, sorted as `PermissionRules` stores them), at most 50 |
| `send` | `text[]` | required, the same |
| `created_at` | `timestamptz` | required |
| `updated_at` | `timestamptz` | required; unchanged by an update that changes nothing |

Primary key `(project_id, prefix)`. Reads and writes run in a transaction on the module's context with the project set for the wall, exactly as `StorageDbContext` does. A create takes `pg_advisory_xact_lock` on the project's room rules (a fixed namespace plus the project ID) before it counts, so two creates cannot pass 100, and a concurrent create of the same prefix answers `409` `realtime.room_rule_exists` from the unique key. The `realtime` schema grants nothing to any project login (`prj_<s>`, `prj_<s>_sql`); the app login reads and writes it like every module schema. A deleted project's rows are removed by `RealtimeProjectsConsumer` on `project.deleted` (it queues `realtime.forget_project`, which deletes the rows in one statement and writes no event, the rule every module follows). This consumer is the module's only bookmark; the dispatcher still holds none.

In memory only (gone on restart, never written):

| Thing | Holds | Owner |
|---|---|---|
| Room subscription | sub id, channel kind (`presence` or `broadcast`), room; in the connection's subscription list and in the project entry's index under `presence:<room>` or `broadcast:<room>` | the connection and the project entry |
| Presence member | room, connection, `key`, caller type, `user_id`, state (the received text as UTF-8 bytes) | the project entry, by room then connection, under its gate |
| Room rules | the project's rules by prefix, parsed, and the room epoch they were read at | the project entry's `RoomRules` slot |
| Send window | per connection: the room messages charged in the last 10 seconds | the connection |
| Frame budget | per project: a token bucket of `MaxRoomFramesPerSecond` | the project entry |

### Room rules

- **Matching**: for room `r` with segments `s1…sn`, the rule is the one whose prefix has the most segments `p1…pk` with `k <= n` and `pi = si` for every `i` (ordinal, case sensitive); none: the `*` rule; none: the built in `{join: ["users"], send: ["users"]}`.
- **Evaluating**: `CanJoin(caller, room)` is `caller.Bypass` or any principal of the rule's `join` list `Matches(caller, owner)`, where `owner` is the caller's `UserId` when its canonical text (`usr_` and 26 lowercase characters) equals one of the room's segments, else `null`. So `owner` means "my own ID is a segment of this room", not mutual consent: A may join `dm.usr_A.usr_B` before B does, and B sees A only after B joins. An app that needs a room only two given users may enter uses `user:` rules or sends with a server key; the docs say so. `CanSend` is the same on `send`. A stored list that does not parse refuses every caller under rules (fail closed) and is logged at `Error` once per load with the prefix only.
- **Scopes**: for a key or an agent, `send` also needs `realtime.write` (a key bypasses rules but not scopes). Connecting already needs `realtime.read`.
- **Agents without `admin`**: `PermissionCaller` kind `Agent` with no user, so they match what `any` and `guests` allow, as with tables, and the default `users` refuses them.
- **Loading**: the project entry has a `RoomRules` slot and a `RoomEpoch`. A subscribe, track or broadcast that finds the slot empty reads the project's rules from `realtime.room_rules` (at most `RulesLoadTimeout`), installs them only if the room epoch has not moved since the read began (else reads again, at most three times), then checks. A read that fails answers that message `realtime.restarting` with its `id` and keeps the socket. The dispatcher, on `room_rule.*` of a project with connections, raises the room epoch, drops the slot, reads again and runs the AC-10 checks; a failed or timed out read there closes the project's connections `4011` (fail closed, as spec 0042 does for tables).

### Protocol additions

**Client messages**

| `type` | Fields | Answer |
|---|---|---|
| `presence` | `id` (a `presence.*` subscription of this connection), `state` (object, or `null` or left out to untrack) | none; the room's `presence` frames, the sender's own included; or `error` with `id` |
| `broadcast` | `id` (a `broadcast.*` subscription of this connection), `event` (string), `payload` (any JSON, optional) | none; or `error` with `id` |

An `id` that names no subscription answers `realtime.subscription_not_found`; one that names a subscription of another channel kind answers `realtime.message_invalid` with `field` `id`.

**Server messages**

| `type` | Fields |
|---|---|
| `presence` | `id` (the subscription), `room`, `event` (`sync`, `join`, `update`, `leave`), `members` (array of `{key, caller: {type, user_id}, state, self}`; `self` only when true; `leave` carries the member as it was) |
| `broadcast` | `id` (the recipient's subscription), `room`, `event`, `payload`, `from` (`{type, user_id}`) |

`caller.type` uses `ready`'s values (`user`, `guest`, `api_key`, `agent`); `user_id` is a `usr_` ID or `null`. No key ID, agent token ID or session ID is ever sent.

**Channels** (added to spec 0042's table)

| Channel | Grammar | Who | Filter |
|---|---|---|---|
| `presence.{room}` | room: 1 to 8 segments `^[A-Za-z0-9_-]{1,64}$` joined by `.`, at most 128 characters | the room's `join` rule; tracking also `send` (and `realtime.write` for keys and agents) | none |
| `broadcast.{room}` | the same | `join`; sending also `send` (and `realtime.write`) | none |

**New codes** (registered as `ErrorDefinition`s with the nearest HTTP status)

| Code | When | Status |
|---|---|---|
| `realtime.send_forbidden` | Tracking or broadcasting without the `send` right or `realtime.write` | 403 |
| `realtime.payload_too_large` | A presence state or broadcast payload over its limit | 413 |
| `realtime.room_rate_limited` | AC-6, message dropped, socket kept | 429 |
| `realtime.room_full` | AC-2 | 409 |
| `realtime.room_rule_not_found` | A get, update or delete of a prefix with no rule | 404 |
| `realtime.room_rule_exists` | A create of a prefix that already has a rule | 409 |
| `realtime.room_rule_limit` | A 101st rule | 409 |

`realtime.channel_forbidden` gains the room refusal; `unsubscribed.reason` gains `realtime.channel_forbidden`. No new close code.

### Flows

Lock order everywhere: the project entry's gate, then one connection's gate. `TryEnqueue` on a recipient takes only that recipient's gate. Nothing holds a connection's gate while taking the entry's.

1. **Subscribe** to `presence.{room}` or `broadcast.{room}`: parse the room (AC-1); refuse a filter; the repeated `id` and `MaxSubscriptions` checks (spec 0042); ensure the room rules are loaded; `CanJoin` or `realtime.channel_forbidden`; then under the entry's gate: refuse a second subscription to the same room channel, refuse when the channel holds `MaxRoomSubscribers`, and under the connection's gate refuse if it is closing; add the subscription to the connection and the index, queue `subscribed`, and for presence queue `sync` with the members of connections that are not closing.
2. **Track** (`presence` with a state), checks in AC-6's order; then under the entry's gate: a closing connection is refused silently; set or replace this connection's member (a new `key` on join), and queue `join` or `update` to every presence subscription of the room whose connection is not closing (`self: true` to this connection). Recipients whose queue overflowed (they are now closing) are collected and cleaned up after the gate is released.
3. **Remove** (`Rooms.Remove(connection, subscription?, reason)`, the one function for untrack, unsubscribe, a lost right and a close): under the entry's gate remove the member if present and queue `leave` to the remaining presence subscribers; remove the subscription(s) from the connection and the index; queue `unsubscribed` when the reason calls for it. Idempotent. A close calls it for every room subscription after `Close` has marked the connection closing and returned, from the code that closed it (the dispatcher after its event, a handler after its message, the fan out after its loop) and, as a backstop, from the connection's teardown.
4. **Broadcast**, checks in AC-6's order; then under the entry's gate: take the room's broadcast subscriptions from the index, skip the sender's connection and closing ones, charge the project's frame budget for the rest (refuse whole if it does not fit), build the frame from the shared part once plus each recipient's `id`, and `TryEnqueue` to each. Overflowed recipients are cleaned up after the gate is released.
5. **Dispatcher**: the window's type filter gains `room_rule.created`, `room_rule.updated`, `room_rule.deleted`. On one: the *Room rules* reload, then under the entry's gate check every room subscription of the project with `CanJoin` (lost: Remove with `unsubscribed` `realtime.channel_forbidden`) and every member with `CanSend` (lost: Remove the member only, then `error` `realtime.send_forbidden` with the subscription `id`). On `user.updated` with labels, after `OnControlEvent` replaced that user's labels (existing), the same checks for that user's connections. Endings close the connection (existing), then flow 3.

### API surface

All five: `management`, `.RequiresProject()`, problem+json errors, path base `/v1/realtime/room_rules`.

| Name | Method and path | Marks | Inputs | Answers |
|---|---|---|---|---|
| `room_rule.list` | `GET /v1/realtime/room_rules` | `.RequiresRole(ApiRole.Viewer)`, `.AllowsAgents(ApiScopes.RealtimeRead)`, `.McpTool("list_room_rules", …)` | `PageRequest` (`limit`, `cursor`) | `200` `Page<RoomRule>` ordered by prefix (ordinal, so `*` sorts first): `{prefix, join, send, created_at, updated_at}` |
| `room_rule.get` | `GET /v1/realtime/room_rules/{prefix}` | `.RequiresRole(ApiRole.Viewer)`, `.AllowsAgents(ApiScopes.RealtimeRead)` | path `prefix` | `200` `RoomRule`; `400`; `404` `realtime.room_rule_not_found` |
| `room_rule.create` | `POST /v1/realtime/room_rules` | `.RequiresRole(ApiRole.Developer)`, `.AllowsAgents(ApiScopes.RealtimeWrite)`, `.McpTool("create_room_rule", …, destructive: true)` | body `prefix` (string, required), `join`, `send` (string lists, optional, default `["users"]`) | `201` `RoomRule` with `Location: /v1/realtime/room_rules/{prefix}`; `400` `request.validation_failed`; `403` `agent.approval_required`; `409` `realtime.room_rule_exists`, `realtime.room_rule_limit` |
| `room_rule.update` | `PATCH /v1/realtime/room_rules/{prefix}` | `.RequiresRole(ApiRole.Developer)`, `.AllowsAgents(ApiScopes.RealtimeWrite)`, `.McpTool("update_room_rule", …, destructive: true)` | path `prefix`; body `join`, `send` (`Optional<IReadOnlyList<string>?>`, left out keeps, `null` refused) | `200` `RoomRule`; `400`; `403` `agent.approval_required`; `404` `realtime.room_rule_not_found` |
| `room_rule.delete` | `DELETE /v1/realtime/room_rules/{prefix}` | `.RequiresRole(ApiRole.Developer)`, `.AllowsAgents(ApiScopes.RealtimeWrite)`, `.McpTool("delete_room_rule", …, destructive: true)` | path `prefix` | `204`; `400`; `403` `agent.approval_required`; `404` `realtime.room_rule_not_found` |

The wire records (`RoomRule`, `CreateRoomRuleRequest`, `UpdateRoomRuleRequest`) live in `Orvano.Wire` so the CLI can use them. All three write tools are marked destructive because a rule change can open a room. `.AllowsAgents(ApiScopes.RealtimeWrite)` beside the role mark and `.RequiresProject()` is a placement `AgentCoverage` already accepts; the `admin` check is the handler's, as `migration.apply` does it for `set_rules`, and runs in the handler before any read: an agent caller whose `CallerScopes` lack `admin` gets `AccessErrors.AgentApprovalRequired` with a message that a person changes room rules. Writes follow `BucketEndpoints`: one transaction on the module's context, `IProjectDirectory.HoldAsync`, an advisory lock on the project's rules for the count, the change, `IOutboxWriter` and `IAuditWriter` with one `now`, and `IdempotencyClaim.MarkCommittedAsync` for an update that changes nothing.

`*` is sent in the path as is (`/v1/realtime/room_rules/*`, also accepted percent encoded as `%2A`).

**Events** (each with its audit row, `AuditDiff`, `resource` the prefix):

| Type | Payload |
|---|---|
| `room_rule.created` | `{prefix, join, send}` |
| `room_rule.updated` | `{prefix, join, send}` (after); the audit diff holds before and after |
| `room_rule.deleted` | `{prefix, join, send}` (as it was) |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Subscribe, track, broadcast | Project | The connection's project (spec 0042) |
| Join and send checks | The rule for a room | `ProjectRules` entry, room rules read from `realtime.room_rules` at the entry's epoch |
| Join and send checks | Caller, bypass, labels | The connection's `PermissionCaller` (spec 0042), labels kept current by the dispatcher |
| Join and send checks | `owner` for a room | The caller's `UserId` text compared to the room's segments |
| Track, broadcast | Scope `realtime.write` | The connection's checked credential `Scopes` |
| Member | `key` | 16 random bytes, base64url, made at join |
| Member, `from` | `caller.type`, `user_id` | The connection's caller kind and `UserId` |
| Member | `state` | The client's last `presence` message, kept as serialized bytes |
| Presence and broadcast frames | `id` | The recipient's own subscription to that room channel |
| Limits | Every cap | `RealtimeOptions` (*Configuration*) |
| Room rule create | The 100 cap, an existing prefix | The table, counted in the create's transaction after the project's advisory lock |
| Room rule create | Lists left out | `["users"]` |
| Room rule update | Lists left out | The stored row, read `FOR UPDATE` |
| Room rule events | `occurred_at`, actor | The outbox and audit writer, as every module |
| Dispatcher | When rules changed | `room_rule.*` events in the log, with the event's `project_id` |
| Console | Who may edit | The member's role from the existing console session (developer and above) |

### Key invariants

- No presence frame or broadcast reaches a connection of another project, or a connection whose subscription to that room channel did not pass `CanJoin` at subscribe time and at every later rule or label change it received.
- No presence entry exists for a connection that is closing or closed, and every removal sends `leave` to the remaining subscribers of that room.
- Every subscriber of a room sees that room's presence changes in the same order, and a `sync` is never followed by a change it already included.
- A sender never waits for a recipient, and a recipient's full queue closes only that recipient.
- Presence state and broadcast payloads exist only in process memory and in the frames sent; nothing about them is written, logged or measured beyond counts.
- Room rules change only through `room_rule.create`, `room_rule.update` and `room_rule.delete`, each with its event and audit row in one transaction.

### Security model

- **Who may join**: the room's `join` rule; default signed in users. Bypass callers always. A key or agent also needs `realtime.read` to connect at all.
- **Who may send**: the room's `send` rule and, for keys and agents, `realtime.write`; default signed in users.
- **What members learn**: everyone who may join sees each member's caller type, `usr_` ID (users only) and state, and each broadcast's sender type and `usr_` ID. Docs say so: a room rule that lets guests join shows them the signed in members' IDs.
- **Spoofing**: identity on presence and broadcast comes from the server, never from the client's state or payload.
- **Revocation and tightening**: a session end, block, deletion or key revocation closes the socket at its place in the log (spec 0042), which removes its presence. A room rule or label change acts at its place in the log too. Between a change's commit and the dispatcher reaching it (about a second on one process), the caller may still send, and a subscriber who just lost `join` may still receive broadcasts; after it, nothing.
- **Rule changes**: developer role or an agent with `admin` and `realtime.write`; every change audited.
- **Abuse**: the per connection room window, the per project frame budget, payload and state sizes, room and member caps, the existing per connection inbound window and send queues. A refused message is never echoed back.
- **No storage**: broadcast payloads and state never reach the database, so there is no retention or deletion duty for them.

### Configuration required

`Realtime:` additions (`RealtimeOptions`, `ValidateOnStart`): `MaxRoomSubscribers` (500 per room channel, [1, 100,000]), `MaxPresenceMembers` (100 per room, [1, `MaxRoomSubscribers`]), `MaxPresenceStateBytes` (1 KiB, [64 B, 16 KiB]), `MaxBroadcastBytes` (8 KiB, [256 B, `MaxMessageBytes`]), `MaxRoomSendsPerWindow` (50 per 10 s, [1, `MaxMessagesPerWindow`]), `MaxRoomFramesPerSecond` (20,000 per project per process, [100, 10,000,000]). The number of rooms is bounded by connections times `MaxSubscriptions`; no separate cap. A `sync` is at most `MaxPresenceMembers` times about `MaxPresenceStateBytes` plus 200 bytes (about 120 KiB at the defaults), well inside `SendQueueBytes`. No secret, no Compose variable, no Caddy change for one process.

### Observability

Meter `Orvano.Realtime`: `orvano.realtime.subscriptions` gains channel tags `presence` and `broadcast`; new `orvano.realtime.presence.members` and `orvano.realtime.rooms` (observable gauges read from the project entries: members, and rooms with a subscriber, on this process), `orvano.realtime.room_messages` (counter of inbound presence and broadcast messages, tags `kind` `presence` or `broadcast` and `result` `sent`, `invalid`, `forbidden`, `too_large`, `rate_limited`, `full`), `orvano.realtime.room_frames` (counter of frames queued to recipients, tag `kind`). Logs: a room rule list that does not parse, and a failed room rules load, at `Error` with the project and prefix only; nothing per message. Never a room name, state, event name or payload.

### Docs site

`/docs/realtime/presence-broadcast/` and `/docs/realtime/room-rules/` in the Realtime sidebar group, linked from `/docs/realtime/`, plus the sample `website/samples/typescript/realtime-presence.ts` compiled in CI (global `WebSocket`, `orvano.v1`, `auth` with a token from the environment, subscribe to `presence.doc.<id>` and `broadcast.doc.<id>`, track `{ name, color }`, print presence events, send a `cursor` broadcast every second, print received broadcasts, answer `error`). The pages state the limits, codes, the one process rule and the Caddy line for several processes, and that `user_id`s are visible to room members.

### Critical test scenarios

- Races: a socket closed while its track is in flight never leaves a member behind; a recipient whose queue overflows mid fan out is closed and removed, and the others get every frame, verifies **AC-4**, **AC-6**
- Thread: two users subscribe to `broadcast.doc.1`; A sends `cursor`; B receives it with `from` A, A does not, verifies **AC-1**, **AC-5**
- Presence: A and B subscribe to `presence.doc.1`; each gets `sync`; A and B track, both get both `join`s (each its own with `self`); A updates, both get `update`; B closes its socket, A gets B's `leave`; a third subscriber's `sync` lists only A, verifies **AC-3**, **AC-4**
- Cleanup on endings: a tracked user's session is signed out, the user blocked, the user deleted, a tracked key revoked, an agent token revoked, the project deleted, the token expires; each time the others get `leave` and the closed socket's member never appears again, verifies **AC-4**
- Refusals (adversarial): a guest on default rules cannot subscribe to either channel and so sees no presence and no broadcast; a user without `label:staff` cannot join `staff.*`; B cannot join `inbox.usr_A`; a `realtime.read` key cannot track or send; a filter, a second subscription, a bad room, a `presence` on a broadcast subscription, each refused with its code, verifies **AC-1**, **AC-2**, **AC-3**, **AC-5**, **AC-11**
- Default and rules: AC-11's list end to end, including `*` and a longer prefix beating a shorter one, verifies **AC-2**, **AC-11**
- Live changes: a rule tightened while A and B are tracked ends B's subscriptions (`unsubscribed` `realtime.channel_forbidden`) and A gets B's `leave`; a label removed does the same; a `send` rule tightened makes B leave the room with `send_forbidden` while B keeps receiving; a rule loosened lets a new subscribe in; a renew keeps B's member; verifies **AC-10**
- Limits: a state of 1 KiB plus one byte, a payload over 8 KiB, the 51st send in 10 s (dropped, socket open, a send after the window passes works), an untrack past the window still works, the per project frame budget (a small budget in a test host), the 501st subscriber, the 101st member, the order of checks (a too large payload from a caller without `send` answers `payload_too_large`), a recipient that never reads is closed `4008` while others keep receiving, verifies **AC-6**
- Isolation: two projects with `chat`, AC-7's assertions, verifies **AC-7**
- Room rule API: list, create (`201` with `Location`), a second create (`409`), update (`200`), no change (`200`, no event), `null` list refused, get, list paging, delete (`204`), `404`, `*` in the path both ways, bad prefix and principal entries, 101st rule, dry run writes nothing, idempotency replay, role marks (viewer reads, cannot set), each change's event and audit row, `project.deleted` removes the rows, verifies **AC-8**
- Agents: an agent without `admin` is refused create, update and delete with `agent.approval_required`, one with `admin` creates, an agent with `realtime.read` lists and gets; the four MCP tools through `/mcp`, verifies **AC-9**
- Silence: a captured log holds no room name, state or payload; no row in `core.events`, `core.outbox` or `core.audit_events` after presence and broadcast traffic, verifies **AC-13**
- One process: two hosts on one database: a broadcast on host 1 does not reach a subscriber on host 2 (pins the documented limit), verifies **AC-12**
- Contract and surfaces: `realtime.yaml` drift test, the new operations' contract cases, `generate --check`, CLI commands against a test server, the console Playwright and axe tests, docs build and sample compile, verifies **AC-14**, **AC-15**, **AC-16**, **AC-17**

### Handed to later specs

| Feature | What it takes from here |
|---|---|
| 51. Resume after reconnect | Presence and broadcast are not resumed: a reconnecting client subscribes again, gets a fresh `sync`, and missed broadcasts are gone by design |
| 52. Realtime in the SDKs | `presence` and `broadcast` messages; a presence helper that groups members by `user_id`; optional echo and ack if apps need them |
| 53. Realtime console | Room counts from the project entries' `Rooms` beside connection counts; the inspector may show room activity counts but never payloads or states |
| A later scale feature | A backplane (Postgres `NOTIFY` with process heartbeats, or Valkey) for rooms across processes; the room rule cache needs nothing new, since every process reads the log |

## Build plan

1. The thread: `RoomName`, room channels in `ChannelName`, the built in default rule, `broadcast.{room}` subscribe and the `broadcast` message on one process, the wire records, one socket test with two users, satisfies **AC-1**, **AC-5**, **AC-11**
2. Presence: `Rooms` on the project entry under its gate, `sync`, track, update, untrack, cleanup on unsubscribe and on every close path including spec 0042's endings, satisfies **AC-3**, **AC-4**
3. Room rules: `RealtimeDbContext`, `InitialRealtime`, schema registration and grants, the five endpoints with marks, validation, events, audit, dry run, the agent `admin` check, the project cleanup consumer, room rules in `ProjectRules`, `CanJoin` and `CanSend` with `owner`, satisfies **AC-2**, **AC-8**, **AC-9**, **AC-11**
4. Live changes: `room_rule.*` in the dispatcher, room re-checks on rules and labels, `unsubscribed` `realtime.channel_forbidden`, satisfies **AC-10**
5. Limits, isolation and silence: the send limiter, sizes, room capacity, queue overflow, the isolation suite, the two host test, log and table silence, metrics, satisfies **AC-6**, **AC-7**, **AC-12**, **AC-13**
6. Contract and SDKs: `realtime.yaml`, `errors.yaml`, `events.yaml`, `openapi.json`, contract cases and pinned lists, `generate`, satisfies **AC-14**
7. CLI and MCP: `orvano realtime rules`, the MCP tools' tests, satisfies **AC-9**, **AC-15**
8. Console: the Room rules section, its tests, satisfies **AC-16**
9. Docs: the two pages, the sample, the sidebar test, satisfies **AC-12**, **AC-17**

## Consequences

**Positive**:
- Presence and broadcast cost no storage and no database round trip per message; latency is one hop through process memory.
- Room rules read like table rules (the same principals, parser and errors), and every change is audited and takes effect in log order like a table rule.
- The Realtime context owns its own language and table; no other module learns about rooms.
- A direct message or private room needs no extra feature: `owner` on the room's segments.

**Negative / tradeoffs**:
- Rooms are per process: several `orvano` processes need sticky routing by project, or rooms split silently. The docs and the two host test pin this.
- A process restart drops every room; clients reconnect and track again.
- Members see each other's `usr_` IDs; an app that wants anonymous presence must put display data in `state` and a rule that keeps guests out, or accept it.
- Between a revocation's commit and the dispatcher reaching it, a caller can still send for about a second.
- A user with several tabs appears several times.
- The Realtime module gains a table, a migration and a project cleanup consumer, so it is no longer "no table" (spec 0042).

**Neutral**:
- The console Realtime page stops being a placeholder but holds only room rules until feature 53.
- `realtime.channel_unsupported` leaves the error catalog, a pre 1.0 contract change the SDKs regenerate.

## Follow-up

- [x] Amend `docs/design/spec.md` (Realtime) and specs 0001, 0013, 0033 and 0042 as *Where this spec changes earlier documents* says (in `/develop`'s close)
- [x] `/sync`: the room rules table, the per process rule and the room rule endpoints in `server/AGENTS.md`; the realtime rule in root `AGENTS.md` gains rooms
